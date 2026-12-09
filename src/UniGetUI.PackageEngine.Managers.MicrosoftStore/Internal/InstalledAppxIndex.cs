using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;

/// <summary>
/// One MSIX/AppX package registered for the current user, as recorded in the AppModel
/// repository: its full name (<c>Name_Version_Arch_ResourceId_PublisherId</c>), the raw
/// <c>DisplayName</c> value (a literal, an <c>ms-resource:</c> reference or an
/// <c>@{FullName?ms-resource://...}</c> indirect string) and its install folder.
/// </summary>
internal sealed record InstalledAppxPackage(string FullName, string RawDisplayName, string InstallLocation)
{
    private string[] Parts => FullName.Split('_');

    internal string Name => Parts[0];

    internal string Version => Parts.Length >= 5 ? Parts[1] : "";

    internal string ResourceId => Parts.Length >= 5 ? Parts[3] : "";

    internal string PublisherId => Parts.Length >= 5 ? Parts[^1] : "";

    internal string FamilyName => PublisherId.Length > 0 ? $"{Name}_{PublisherId}" : "";

    /// <summary>Resource packs (<c>_split.scale-200_</c>, <c>_split.language-af_</c>) carry no app of their own.</summary>
    internal bool IsResourcePack => ResourceId.StartsWith("split.", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Maps installed Microsoft Store apps, which <c>store installed</c> reports only by display name,
/// to their local MSIX package so their own logo can be shown without spawning <c>store show</c>
/// for every row. Packages are read from the AppModel repository registry key rather than the
/// WinRT <c>PackageManager</c>, which fails to activate in this process once WinGet's COM interop
/// has reconfigured process-wide COM security (see <c>WinGetIconsHelper.BuildMsixIndex</c>).
/// Localized <c>ms-resource:</c> display names are resolved with <c>SHLoadIndirectString</c>, lazily
/// and once per index, only when a literal name does not match.
/// </summary>
internal sealed class InstalledAppxIndex
{
    private const string AppxRepositoryKey =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static readonly TimeSpan IndexLifetime = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private Snapshot? _snapshot;
    private DateTime _builtAt;

    /// <summary>Enumerates the installed packages. Replaceable for tests.</summary>
    internal Func<IReadOnlyList<InstalledAppxPackage>> LoadPackages { get; set; } = ReadRegisteredPackages;

    /// <summary>Resolves an <c>@{...}</c> indirect string, or returns null. Replaceable for tests.</summary>
    internal Func<string, string?> ResolveIndirectString { get; set; } = LoadIndirectString;

    /// <summary>Picks the logo file of an install folder. Replaceable for tests.</summary>
    internal Func<string, string?> FindLogo { get; set; } = AppxLogoPicker.FindBestLogo;

    /// <summary>Clock for cache expiration. Replaceable for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Drops the cached package list so the next lookup re-reads it.</summary>
    internal void Invalidate()
    {
        lock (_lock)
            _snapshot = null;
    }

    /// <summary>
    /// Finds the installed package behind a Store row: by package family name first, then by
    /// display name, preferring the package whose version matches <paramref name="versionHint"/>.
    /// </summary>
    internal InstalledAppxPackage? Find(IEnumerable<string?> familyNames, string? displayName, string? versionHint)
    {
        Snapshot snapshot = GetSnapshot();

        foreach (string? familyName in familyNames)
        {
            if (
                familyName is { Length: > 0 }
                && snapshot.ByFamilyName.TryGetValue(familyName.Trim(), out List<Entry>? byFamily)
            )
            {
                return Choose(byFamily, versionHint).Package;
            }
        }

        string key = NormalizeName(displayName);
        if (key.Length == 0)
            return null;

        lock (snapshot)
        {
            if (!snapshot.ByDisplayName.TryGetValue(key, out List<Entry>? byName))
            {
                ResolvePendingNames(snapshot);
                if (!snapshot.ByDisplayName.TryGetValue(key, out byName))
                    return null;
            }

            return Choose(byName, versionHint).Package;
        }
    }

    /// <summary>Returns the logo file of an installed package (cached per package).</summary>
    internal string? GetLogoPath(InstalledAppxPackage package)
    {
        Snapshot snapshot = GetSnapshot();
        if (!snapshot.ByFullName.TryGetValue(package.FullName, out Entry? entry))
            return FindLogo(package.InstallLocation);

        lock (entry)
        {
            if (!entry.LogoResolved)
            {
                entry.Logo = FindLogo(package.InstallLocation);
                entry.LogoResolved = true;
            }

            return entry.Logo;
        }
    }

    private Snapshot GetSnapshot()
    {
        lock (_lock)
        {
            DateTime now = UtcNow();
            if (_snapshot is null || now - _builtAt > IndexLifetime)
            {
                _snapshot = BuildSnapshot();
                _builtAt = now;
            }

            return _snapshot;
        }
    }

    private Snapshot BuildSnapshot()
    {
        IReadOnlyList<InstalledAppxPackage> packages;
        try
        {
            packages = LoadPackages();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not enumerate installed MSIX packages: {ex.Message}");
            packages = [];
        }

        var snapshot = new Snapshot();
        foreach (InstalledAppxPackage package in packages)
        {
            if (package.IsResourcePack || string.IsNullOrWhiteSpace(package.InstallLocation))
                continue;

            var entry = new Entry(package);
            if (!snapshot.ByFullName.TryAdd(package.FullName, entry))
                continue;

            if (package.FamilyName.Length > 0)
                Add(snapshot.ByFamilyName, package.FamilyName, entry);

            string raw = package.RawDisplayName.Trim();
            if (IsResourceReference(raw))
                snapshot.Pending.Add(entry);
            else
                Add(snapshot.ByDisplayName, NormalizeName(raw), entry);
        }

        return snapshot;
    }

    private void ResolvePendingNames(Snapshot snapshot)
    {
        if (snapshot.Pending.Count == 0)
            return;

        foreach (Entry entry in snapshot.Pending)
        {
            string? resolved = ResolveDisplayName(entry.Package);
            if (resolved is { Length: > 0 })
                Add(snapshot.ByDisplayName, NormalizeName(resolved), entry);
        }

        snapshot.Pending.Clear();
    }

    private string? ResolveDisplayName(InstalledAppxPackage package)
    {
        foreach (string candidate in BuildIndirectStringCandidates(package.FullName, package.RawDisplayName))
        {
            try
            {
                string? value = ResolveIndirectString(candidate);
                if (!string.IsNullOrWhiteSpace(value) && !IsResourceReference(value))
                    return value.Trim();
            }
            catch (Exception ex)
            {
                Logger.Debug($"Could not resolve {candidate}: {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the <c>@{PackageFullName?ms-resource://...}</c> strings to try for a manifest display
    /// name. A bare key (<c>ms-resource:AppStoreName</c>) lives in the package's <c>Resources</c> map,
    /// while a key with a path (<c>ms-resource:Resources/AppStoreName</c>,
    /// <c>ms-resource:LensSDK/Resources/AppStoreName</c>) is relative to the package root; the other
    /// form is tried second because manifests do not always follow that convention.
    /// </summary>
    internal static IReadOnlyList<string> BuildIndirectStringCandidates(string fullName, string rawDisplayName)
    {
        string raw = rawDisplayName.Trim();
        if (raw.StartsWith("@{", StringComparison.Ordinal))
            return [raw];

        const string Scheme = "ms-resource:";
        if (!raw.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) || fullName.Length == 0)
            return [];

        string name = fullName.Split('_')[0];
        string key = raw[Scheme.Length..];

        if (key.StartsWith("//", StringComparison.Ordinal))
            return [$"@{{{fullName}?{raw}}}"];

        if (key.StartsWith('/'))
            return [$"@{{{fullName}?ms-resource://{name}{key}}}"];

        if (key.Length == 0)
            return [];

        string inResources = $"@{{{fullName}?ms-resource://{name}/Resources/{key}}}";
        string fromRoot = $"@{{{fullName}?ms-resource://{name}/{key}}}";
        return key.Contains('/') ? [fromRoot, inResources] : [inResources, fromRoot];
    }

    private static bool IsResourceReference(string value) =>
        value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("@{", StringComparison.Ordinal);

    /// <summary>Lower-cased letters and digits only, so wrapped table cells and punctuation still match.</summary>
    internal static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    private static Entry Choose(List<Entry> entries, string? versionHint)
    {
        if (entries.Count == 1)
            return entries[0];

        if (!string.IsNullOrWhiteSpace(versionHint))
        {
            Entry? exact = entries.FirstOrDefault(e =>
                string.Equals(e.Package.Version, versionHint.Trim(), StringComparison.OrdinalIgnoreCase)
            );
            if (exact is not null)
                return exact;
        }

        // Otherwise the newest registered version, which is what stale repository entries lose to.
        return entries
            .OrderByDescending(e => System.Version.TryParse(e.Package.Version, out Version? v) ? v : new Version())
            .ThenBy(e => e.Package.FullName, StringComparer.Ordinal)
            .First();
    }

    private static void Add(Dictionary<string, List<Entry>> map, string key, Entry entry)
    {
        if (key.Length == 0)
            return;

        if (!map.TryGetValue(key, out List<Entry>? list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(entry);
    }

    private static IReadOnlyList<InstalledAppxPackage> ReadRegisteredPackages()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        List<InstalledAppxPackage> packages = [];
        using RegistryKey? root = Registry.CurrentUser.OpenSubKey(AppxRepositoryKey);
        if (root is null)
            return packages;

        foreach (string fullName in root.GetSubKeyNames())
        {
            try
            {
                using RegistryKey? entry = root.OpenSubKey(fullName);
                if (
                    entry?.GetValue("PackageRootFolder") is not string location
                    || location.Length == 0
                    || !Directory.Exists(location)
                )
                {
                    continue;
                }

                string displayName = entry.GetValue("DisplayName") as string ?? "";
                packages.Add(new InstalledAppxPackage(fullName, displayName, location));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Skip entries this user cannot read.
            }
        }

        return packages;
    }

    private static string? LoadIndirectString(string source)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        return AppxNative.LoadIndirectString(source);
    }

    private sealed class Entry(InstalledAppxPackage package)
    {
        public InstalledAppxPackage Package { get; } = package;
        public string? Logo { get; set; }
        public bool LogoResolved { get; set; }
    }

    private sealed class Snapshot
    {
        public Dictionary<string, Entry> ByFullName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<Entry>> ByFamilyName { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<Entry>> ByDisplayName { get; } = new(StringComparer.Ordinal);
        public List<Entry> Pending { get; } = [];
    }
}

internal static partial class AppxNative
{
    private const int BufferLength = 1024;

    internal static unsafe string? LoadIndirectString(string source)
    {
        char* buffer = stackalloc char[BufferLength];
        int hr = SHLoadIndirectString(source, buffer, BufferLength, 0);
        return hr == 0 ? new string(buffer) : null;
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int SHLoadIndirectString(
        string pszSource,
        char* pszOutBuf,
        uint cchOutBuf,
        nint ppvReserved
    );
}
