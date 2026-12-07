using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Devolutions.Pinget.Core;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.PackageClasses;
using InstallOptions = UniGetUI.PackageEngine.Serializable.InstallOptions;

namespace UniGetUI.PackageEngine.Managers.WingetManager;

internal interface IPingetPackageDetailsProvider
{
    bool LoadPackageDetails(IPackageDetails details, INativeTaskLogger logger);
}

internal readonly record struct InstallerPreference(string? Scope, string? Architecture);

internal sealed class PingetCliPackageDetailsProvider(string cliExecutablePath)
    : IPingetPackageDetailsProvider
{
    public bool LoadPackageDetails(IPackageDetails details, INativeTaskLogger logger)
    {
        try
        {
            PackageQuery query = PingetPackageDetailsProvider.CreateQuery(details.Package);
            InstallerPreference preference =
                PingetPackageDetailsProvider.GetConfiguredInstallerPreference(details.Package);
            logger.Log("Loading WinGet installer metadata with bundled Pinget CLI");
            logger.Log($" Query: {PingetPackageDetailsProvider.FormatQueryForLog(query)}");
            logger.Log(
                $" Installer preference applied to the returned manifest: Scope={preference.Scope}, "
                    + $"Architecture={preference.Architecture}"
            );

            string output = RunShow(query, logger);
            ApplyManifestJson(details, output, preference);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                "Could not load WinGet installer metadata with bundled Pinget CLI for package "
                    + $"{details.Package.Id}: {ex.Message}"
            );
            logger.Error(ex);
            return false;
        }
    }

    private string RunShow(PackageQuery query, INativeTaskLogger logger)
    {
        List<string?> sources = [query.Source];
        if (string.IsNullOrWhiteSpace(query.Source))
        {
            sources.AddRange(GetSourceNames(logger));
        }

        Exception? lastException = null;
        foreach (string? source in sources.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                logger.Log(
                    string.IsNullOrWhiteSpace(source)
                        ? " Running source-less Pinget CLI show query"
                        : $" Running Pinget CLI show query with source {source}"
                );
                return RunPinget(BuildShowArguments(query, source), logger);
            }
            catch (Exception ex)
            {
                lastException = ex;
                logger.Log(
                    string.IsNullOrWhiteSpace(source)
                        ? " Source-less Pinget CLI show query failed: " + ex.Message
                        : $" Pinget CLI show query failed for source {source}: {ex.Message}"
                );

                if (!string.IsNullOrWhiteSpace(query.Source))
                {
                    break;
                }
            }
        }

        throw lastException ?? new InvalidOperationException("Pinget CLI did not return package details.");
    }

    private IReadOnlyList<string> GetSourceNames(INativeTaskLogger logger)
    {
        try
        {
            string output = RunPinget(["source", "export", "--output", "json"], logger);
            using JsonDocument document = JsonDocument.Parse(output);
            if (
                !document.RootElement.TryGetProperty("Sources", out JsonElement sources)
                || sources.ValueKind != JsonValueKind.Array
            )
            {
                return [];
            }

            return sources
                .EnumerateArray()
                .Select(source =>
                    source.TryGetProperty("Name", out JsonElement name)
                        ? name.GetString()
                        : null
                )
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToArray()!;
        }
        catch (Exception ex)
        {
            logger.Log(" Could not list bundled Pinget CLI sources for retry: " + ex.Message);
            return [];
        }
    }

    private static IReadOnlyList<string> BuildShowArguments(PackageQuery query, string? source)
    {
        List<string> arguments = ["show"];
        if (!string.IsNullOrWhiteSpace(query.Id))
        {
            arguments.Add("--id");
            arguments.Add(query.Id);
        }
        else if (!string.IsNullOrWhiteSpace(query.Name))
        {
            arguments.Add("--name");
            arguments.Add(query.Name);
        }

        if (query.Exact)
        {
            arguments.Add("--exact");
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            arguments.Add("--source");
            arguments.Add(source);
        }

        if (!string.IsNullOrWhiteSpace(query.Version))
        {
            arguments.Add("--version");
            arguments.Add(query.Version);
        }

        arguments.Add("--output");
        arguments.Add("json");
        return arguments;
    }

    // Pinget writes UTF-8. Without explicit encodings, the redirected streams are decoded
    // with the console code page, which turns UTF-8 bytes into characters like "Ã¤".
    internal static ProcessStartInfo CreatePingetStartInfo(
        string executablePath,
        IReadOnlyList<string> arguments
    )
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private string RunPinget(IReadOnlyList<string> arguments, INativeTaskLogger logger)
    {
        using var _cliLock = WinGet.AcquireCliLock();
        using Process process = new() { StartInfo = CreatePingetStartInfo(cliExecutablePath, arguments) };

        if (CoreTools.IsAdministrator())
        {
            string winGetTemp = AppPaths.RedirectTempToElevatedDirectory(process.StartInfo);
            logger.Log(
                $"[WARN] Redirecting %TEMP% folder to {winGetTemp}, since UniGetUI was run as admin"
            );
        }

        process.Start();
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            string detail = string.Join(
                Environment.NewLine,
                new[] { error, output }.Where(text => !string.IsNullOrWhiteSpace(text))
            );
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"Pinget exited with code {process.ExitCode}."
                    : detail.Trim()
            );
        }

        return output;
    }

    internal static void ApplyManifestJson(
        IPackageDetails details,
        string output,
        InstallerPreference preference = default,
        Func<Uri, long>? installerSizeResolver = null
    )
    {
        installerSizeResolver ??= CoreTools.GetFileSizeAsLong;
        using JsonDocument document = JsonDocument.Parse(output);
        JsonElement manifest = document.RootElement;
        JsonElement installer = default;
        bool hasInstaller =
            manifest.TryGetProperty("Installers", out JsonElement installers)
            && installers.ValueKind == JsonValueKind.Array
            && installers.GetArrayLength() > 0
            && (installer = SelectInstaller(manifest, installers, preference)).ValueKind
                == JsonValueKind.Object;

        SetIfMissing(value => details.Author = value, details.Author, GetString(manifest, "Author"));
        SetIfMissing(
            value => details.Description = value,
            details.Description,
            GetString(manifest, "Description") ?? GetString(manifest, "ShortDescription")
        );
        SetIfMissing(value => details.License = value, details.License, GetString(manifest, "License"));
        SetIfMissing(
            value => details.Publisher = value,
            details.Publisher,
            GetString(manifest, "Publisher")
        );
        SetIfMissing(
            value => details.ReleaseNotes = value,
            details.ReleaseNotes,
            GetString(manifest, "ReleaseNotes")
        );

        SetUriIfMissing(uri => details.HomepageUrl = uri, details.HomepageUrl, GetString(manifest, "PackageUrl"));
        SetUriIfMissing(uri => details.LicenseUrl = uri, details.LicenseUrl, GetString(manifest, "LicenseUrl"));
        SetUriIfMissing(
            uri => details.ReleaseNotesUrl = uri,
            details.ReleaseNotesUrl,
            GetString(manifest, "ReleaseNotesUrl")
        );

        if (
            details.Tags.Length == 0
            && manifest.TryGetProperty("Tags", out JsonElement tags)
            && tags.ValueKind == JsonValueKind.Array
        )
        {
            details.Tags = tags
                .EnumerateArray()
                .Select(tag => tag.GetString())
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .ToArray()!;
        }

        // ReleaseDate is set at the manifest root by default, with an optional per-installer override
        SetIfPresent(value => details.UpdateDate = value,
            (hasInstaller ? GetString(installer, "ReleaseDate") : null) ?? GetString(manifest, "ReleaseDate"));

        if (hasInstaller)
        {
            SetIfPresent(value => details.InstallerHash = value, GetString(installer, "InstallerSha256"));
            SetIfPresent(value => details.InstallerType = value, GetString(installer, "InstallerType"));

            if (TryCreateUri(GetString(installer, "InstallerUrl"), out Uri? installerUri))
            {
                details.InstallerUrl = installerUri;
                details.InstallerSize = installerSizeResolver(installerUri);
            }
        }
    }

    private static JsonElement SelectInstaller(
        JsonElement manifest,
        JsonElement installers,
        InstallerPreference preference
    )
    {
        return SelectInstaller(manifest, installers, preference.Scope, preference.Architecture)
            ?? SelectInstaller(manifest, installers, null, null)
            ?? installers[0];
    }

    private static JsonElement? SelectInstaller(
        JsonElement manifest,
        JsonElement installers,
        string? scope,
        string? architecture
    )
    {
        string? rootScope = GetString(manifest, "Scope");
        string? rootMinimumOsVersion = GetString(manifest, "MinimumOSVersion");
        IReadOnlyList<string>? rootPlatforms = GetStringArray(manifest, "Platform");
        string systemArchitecture = PingetPackageDetailsProvider.CurrentArchitecture();
        string[] preferredArchitectures = PingetPackageDetailsProvider.PreferredArchitectures(
            systemArchitecture
        );

        JsonElement? selected = null;
        int selectedRank = int.MinValue;
        foreach (JsonElement candidate in installers.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.Object)
                continue;

            if (
                !PingetPackageDetailsProvider.MatchesCurrentPlatform(
                    GetStringArray(candidate, "Platform") ?? rootPlatforms
                )
                || !PingetPackageDetailsProvider.MatchesCurrentOsVersion(
                    GetString(candidate, "MinimumOSVersion") ?? rootMinimumOsVersion
                )
            )
                continue;

            string? candidateScope = GetString(candidate, "Scope") ?? rootScope;
            if (
                scope is not null
                && candidateScope is not null
                && !candidateScope.Equals(scope, StringComparison.OrdinalIgnoreCase)
            )
                continue;

            string? candidateArchitecture = GetString(candidate, "Architecture");
            if (
                candidateArchitecture is not null
                && !(
                    architecture is not null
                        ? candidateArchitecture.Equals(architecture, StringComparison.OrdinalIgnoreCase)
                        : preferredArchitectures.Contains(
                            candidateArchitecture,
                            StringComparer.OrdinalIgnoreCase
                        )
                )
            )
                continue;

            int rank = PingetPackageDetailsProvider.ArchitectureRank(
                candidateArchitecture,
                architecture ?? systemArchitecture,
                preferredArchitectures
            );
            if (rank > selectedRank)
            {
                selected = candidate;
                selectedRank = rank;
            }
        }

        return selected;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string>? GetStringArray(JsonElement element, string propertyName)
    {
        if (
            !element.TryGetProperty(propertyName, out JsonElement value)
            || value.ValueKind != JsonValueKind.Array
        )
            return null;

        return value
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToArray();
    }

    private static void SetIfMissing(
        Action<string> setValue,
        string? currentValue,
        string? newValue
    )
    {
        if (string.IsNullOrWhiteSpace(currentValue) && !string.IsNullOrWhiteSpace(newValue))
        {
            setValue(newValue);
        }
    }

    private static void SetIfPresent(Action<string> setValue, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            setValue(value);
        }
    }

    private static void SetUriIfMissing(
        Action<Uri> setValue,
        Uri? currentValue,
        string? newValue
    )
    {
        if (currentValue is null && TryCreateUri(newValue, out Uri? uri) && uri is not null)
        {
            setValue(uri);
        }
    }

    private static bool TryCreateUri([NotNullWhen(true)] string? value, out Uri? uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri);
    }
}

internal sealed class PingetPackageDetailsProvider : IPingetPackageDetailsProvider
{
    private readonly Func<PackageQuery, ShowResult> _showPackage;
    private readonly Func<Uri, long> _installerSizeResolver;
    private readonly Func<IPackage, InstallerPreference> _installerPreferenceResolver;

    public PingetPackageDetailsProvider()
        : this(ShowWithRepository) { }

    internal PingetPackageDetailsProvider(
        Func<PackageQuery, ShowResult> showPackage,
        Func<Uri, long>? installerSizeResolver = null,
        Func<IPackage, InstallerPreference>? installerPreferenceResolver = null
    )
    {
        _showPackage = showPackage;
        _installerSizeResolver = installerSizeResolver ?? CoreTools.GetFileSizeAsLong;
        _installerPreferenceResolver =
            installerPreferenceResolver ?? GetConfiguredInstallerPreference;
    }

    public bool LoadPackageDetails(IPackageDetails details, INativeTaskLogger logger)
    {
        try
        {
            InstallerPreference preference = _installerPreferenceResolver(details.Package);
            PackageQuery query = CreateQuery(details.Package) with
            {
                InstallScope = preference.Scope,
                InstallerArchitecture = preference.Architecture,
            };
            logger.Log("Loading WinGet installer metadata with Pinget");
            logger.Log($" Query: {FormatQueryForLog(query)}");
            Logger.Info($"Loading WinGet installer metadata with Pinget. Query: {FormatQueryForLog(query)}");

            ShowResult result = _showPackage(query);
            if (
                result.SelectedInstaller is null
                && PreferenceExcludesAnInstaller(result.Manifest.Installers, preference)
            )
            {
                logger.Log(
                    " No installer matches the configured scope/architecture, retrying without them"
                );
                result = _showPackage(
                    query with
                    {
                        InstallScope = null,
                        InstallerArchitecture = null,
                    }
                );
            }

            foreach (string warning in result.Warnings)
            {
                logger.Log(" Pinget warning: " + warning);
            }

            ApplyShowResult(details, result, _installerSizeResolver);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                "Could not load WinGet installer metadata with Pinget for package "
                    + $"{details.Package.Id}: {ex.Message}"
            );
            logger.Error(ex);
            return false;
        }
    }

    internal static PackageQuery CreateQuery(IPackage package, string? version = null)
    {
        string id = package.Id.TrimEnd('…');
        string name = package.Name.TrimEnd('…');

        PackageQuery query;
        if (!string.IsNullOrWhiteSpace(id))
        {
            query = new PackageQuery
            {
                Id = id,
                Exact = !package.Id.EndsWith('…'),
            };
        }
        else
        {
            query = new PackageQuery
            {
                Name = name,
                Exact = !package.Name.EndsWith('…'),
            };
        }

        if (
            !package.Source.IsVirtualManager
            && !string.IsNullOrWhiteSpace(package.Source.Name)
            && !IsEllipsized(package.Source.Name)
        )
        {
            query = query with { Source = package.Source.Name };
        }

        if (!string.IsNullOrWhiteSpace(version))
        {
            query = query with { Version = version };
        }

        return query;
    }

    internal static InstallerPreference GetConfiguredInstallerPreference(IPackage package)
    {
        InstallOptions options = InstallOptionsFactory.LoadForPackage(package);
        if (!options.OverridesNextLevelOpts)
            options = InstallOptionsFactory.LoadForManager(package.Manager);

        return new InstallerPreference(
            WinGetPkgOperationHelper.GetEffectiveScope(package, options),
            WinGetPkgOperationHelper.GetEffectiveArchitecture(
                package,
                options,
                forUpdate: package.IsUpgradable
            )
        );
    }

    private static bool PreferenceExcludesAnInstaller(
        IEnumerable<Installer> installers,
        InstallerPreference preference
    ) =>
        installers.Any(installer =>
            (
                preference.Scope is not null
                && installer.Scope is not null
                && !installer.Scope.Equals(preference.Scope, StringComparison.OrdinalIgnoreCase)
            )
            || (
                preference.Architecture is not null
                && installer.Architecture is not null
                && !installer.Architecture.Equals(
                    preference.Architecture,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        );

    internal static bool MatchesCurrentPlatform(IReadOnlyList<string>? platforms) =>
        platforms is null
        || platforms.Count == 0
        || !OperatingSystem.IsWindows()
        || platforms.Contains("Windows.Desktop", StringComparer.OrdinalIgnoreCase);

    internal static bool MatchesCurrentOsVersion(
        string? minimumOsVersion,
        string? currentOsVersion = null
    )
    {
        if (string.IsNullOrWhiteSpace(minimumOsVersion))
            return true;

        currentOsVersion ??= OperatingSystem.IsWindows()
            ? Environment.OSVersion.Version.ToString()
            : null;
        if (string.IsNullOrWhiteSpace(currentOsVersion))
            return true;

        if (
            TryParseOsVersion(minimumOsVersion, out Version? minimum)
            && TryParseOsVersion(currentOsVersion, out Version? current)
        )
            return current >= minimum;

        return minimumOsVersion.Equals(currentOsVersion, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseOsVersion(string value, [NotNullWhen(true)] out Version? version) =>
        Version.TryParse(
            string.Join('.', value.Split('.', StringSplitOptions.RemoveEmptyEntries).Take(4)),
            out version
        );

    internal static string CurrentArchitecture() =>
        RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => "neutral",
        };

    internal static string[] PreferredArchitectures(string systemArchitecture) =>
        systemArchitecture switch
        {
            "arm64" => ["arm64", "neutral", "x64", "x86"],
            "x64" => ["x64", "neutral", "x86"],
            "x86" => ["x86", "neutral"],
            _ => ["neutral"],
        };

    internal static int ArchitectureRank(
        string? installerArchitecture,
        string preferredArchitecture,
        string[] preferredArchitectures
    )
    {
        if (installerArchitecture is null)
            return 0;
        if (installerArchitecture.Equals(preferredArchitecture, StringComparison.OrdinalIgnoreCase))
            return preferredArchitectures.Length + 2;
        if (installerArchitecture.Equals("neutral", StringComparison.OrdinalIgnoreCase))
            return preferredArchitectures.Length + 1;

        int index = Array.FindIndex(
            preferredArchitectures,
            candidate => candidate.Equals(installerArchitecture, StringComparison.OrdinalIgnoreCase)
        );
        return index < 0 ? -1 : preferredArchitectures.Length - index;
    }

    internal static void ApplyShowResult(
        IPackageDetails details,
        ShowResult result,
        Func<Uri, long>? installerSizeResolver = null
    )
    {
        installerSizeResolver ??= CoreTools.GetFileSizeAsLong;
        Manifest manifest = result.Manifest;
        Installer? installer = result.SelectedInstaller ?? manifest.Installers.FirstOrDefault();

        SetIfPresent(value => details.Version = value, manifest.Version);
        SetIfMissing(value => details.Author = value, details.Author, manifest.Author);
        SetIfMissing(
            value => details.Description = value,
            details.Description,
            manifest.Description ?? manifest.ShortDescription
        );
        SetIfMissing(value => details.License = value, details.License, manifest.License);
        SetIfMissing(value => details.Publisher = value, details.Publisher, manifest.Publisher);
        SetIfMissing(value => details.ReleaseNotes = value, details.ReleaseNotes, manifest.ReleaseNotes);

        SetUriIfMissing(uri => details.HomepageUrl = uri, details.HomepageUrl, manifest.PackageUrl);
        SetUriIfMissing(uri => details.LicenseUrl = uri, details.LicenseUrl, manifest.LicenseUrl);
        SetUriIfMissing(
            uri => details.ReleaseNotesUrl = uri,
            details.ReleaseNotesUrl,
            manifest.ReleaseNotesUrl
        );

        if (details.Tags.Length == 0 && manifest.Tags.Count > 0)
        {
            details.Tags = manifest.Tags.ToArray();
        }

        if (installer is not null)
        {
            SetIfPresent(value => details.InstallerHash = value, installer.Sha256);
            SetIfPresent(value => details.InstallerType = value, installer.InstallerType);
            SetIfPresent(value => details.UpdateDate = value, installer.ReleaseDate);

            if (TryCreateUri(installer.Url, out Uri? installerUri))
            {
                details.InstallerUrl = installerUri;
                details.InstallerSize = installerSizeResolver(installerUri);
            }
        }

        details.Dependencies.Clear();
        foreach (string dependency in manifest.PackageDependencies.Concat(
                     installer?.PackageDependencies ?? []
                 ).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryCreateDependency(dependency, out IPackageDetails.Dependency parsedDependency))
            {
                details.Dependencies.Add(parsedDependency);
            }
        }
    }

    private static ShowResult ShowWithRepository(PackageQuery query)
    {
        using Repository repository = OpenRepository();
        return repository.ShowFirstMatchAcrossSources(query);
    }

    /// <summary>
    /// Fetches the set of installer URL hosts for a specific version of a package.
    /// Returns null if the manifest can't be loaded, OR a non-empty set otherwise.
    /// Used to detect installer-host changes between installed and upgrade versions (issue #4617).
    /// Returns the SET (not just one) because manifests typically have multiple installers
    /// (per arch / locale / scope) — flagging on a single-installer comparison can produce
    /// false positives when a publisher legitimately uses different CDNs per architecture
    /// or adds/removes architectures across versions.
    /// </summary>
    internal static IReadOnlySet<string>? TryGetInstallerHostsForVersion(
        IPackage package,
        string version,
        Func<PackageQuery, ShowResult>? showPackage = null,
        bool selectedInstallerOnly = false,
        string? scope = null,
        string? architecture = null
    )
    {
        string? trimmedVersion = TrimTrailingZeroSegments(version);
        IReadOnlyList<string>? urls = TryGetInstallerUrlsCore(
            package,
            version,
            requireExactVersion: true,
            showPackage,
            logFailures: trimmedVersion is null,
            selectedInstallerOnly,
            scope,
            architecture
        );

        if (urls is null && trimmedVersion is not null)
        {
            urls = TryGetInstallerUrlsCore(
                package,
                trimmedVersion,
                requireExactVersion: true,
                showPackage,
                selectedInstallerOnly: selectedInstallerOnly,
                scope: scope,
                architecture: architecture
            );
        }

        if (urls is null)
            return null;

        HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string url in urls)
        {
            if (TryCreateUri(url, out Uri? uri) && uri is not null)
                hosts.Add(uri.Host);
        }

        return hosts.Count > 0 ? hosts : null;
    }

    internal static IReadOnlyList<string>? TryGetInstallerUrls(
        IPackage package,
        string? version,
        Func<PackageQuery, ShowResult>? showPackage = null
    )
    {
        IReadOnlyList<string>? urls = TryGetInstallerUrlsCore(
            package,
            version,
            requireExactVersion: false,
            showPackage
        );
        if (urls is not null || string.IsNullOrWhiteSpace(version))
            return urls;

        return TryGetInstallerUrlsCore(package, null, requireExactVersion: false, showPackage);
    }

    internal static string? TrimTrailingZeroSegments(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        string[] segments = version.Split('.');
        if (segments.Length < 2)
            return null;

        foreach (string segment in segments)
        {
            if (segment.Length == 0 || !segment.All(char.IsAsciiDigit))
                return null;
        }

        int last = segments.Length - 1;
        while (last > 0 && segments[last].All(character => character == '0'))
            last--;

        return last == segments.Length - 1 ? null : string.Join('.', segments[..(last + 1)]);
    }

    private static IReadOnlyList<string>? TryGetInstallerUrlsCore(
        IPackage package,
        string? version,
        bool requireExactVersion,
        Func<PackageQuery, ShowResult>? showPackage,
        bool logFailures = true,
        bool selectedInstallerOnly = false,
        string? scope = null,
        string? architecture = null
    )
    {
        try
        {
            PackageQuery query = CreateQuery(package, version) with
            {
                InstallScope = scope,
                InstallerArchitecture = architecture,
            };
            ShowResult result = (showPackage ?? ShowWithRepository)(query);

            // Pinget silently falls back to the latest manifest when the requested version
            // isn't in the index (yanked / expired / never indexed). That fallback would
            // make the host-change check return false-negatives, so reject any result whose
            // manifest version doesn't match what we asked for.
            if (requireExactVersion)
            {
                string returnedVersion = result.Manifest.Version ?? "";
                if (!string.Equals(returnedVersion, version, StringComparison.OrdinalIgnoreCase))
                {
                    if (logFailures)
                    {
                        Logger.Info(
                            $"Pinget returned manifest version '{returnedVersion}' when '{version}' "
                            + $"was requested for {package.Id}; treating as not found"
                        );
                    }
                    return null;
                }
            }

            IEnumerable<Installer> installers = selectedInstallerOnly
                ? result.SelectedInstaller is { } selected ? [selected] : []
                : result.Manifest.Installers;

            List<string> urls = [];
            foreach (Installer installer in installers)
            {
                if (string.IsNullOrWhiteSpace(installer.Url))
                    continue;
                if (urls.Contains(installer.Url, StringComparer.OrdinalIgnoreCase))
                    continue;
                urls.Add(installer.Url);
            }

            return urls.Count > 0 ? urls : null;
        }
        catch (Exception ex)
        {
            if (logFailures)
            {
                Logger.Warn(
                    $"Could not resolve installer URLs for {package.Id} version {version}: {ex.Message}"
                );
            }
            return null;
        }
    }

    private static Repository OpenRepository()
    {
        return Repository.Open(CreateRepositoryOptions());
    }

    internal static RepositoryOptions CreateRepositoryOptions()
    {
        return new RepositoryOptions
        {
            UserAgent = CoreData.UserAgentString,
        };
    }

    internal static string FormatQueryForLog(PackageQuery query)
    {
        return string.Join(
            ", ",
            new[]
            {
                $"Id={query.Id}",
                $"Name={query.Name}",
                $"Source={query.Source}",
                $"Exact={query.Exact}",
                $"Scope={query.InstallScope}",
                $"Architecture={query.InstallerArchitecture}",
            }.Where(part => !part.EndsWith("="))
        );
    }

    private static bool IsEllipsized(string value) => value.Contains('…');

    private static void SetIfMissing(
        Action<string> setValue,
        string? currentValue,
        string? newValue
    )
    {
        if (string.IsNullOrWhiteSpace(currentValue) && !string.IsNullOrWhiteSpace(newValue))
        {
            setValue(newValue);
        }
    }

    private static void SetIfPresent(Action<string> setValue, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            setValue(value);
        }
    }

    private static void SetUriIfMissing(Action<Uri> setValue, Uri? currentValue, string? value)
    {
        if (currentValue is null && TryCreateUri(value, out Uri? uri))
        {
            setValue(uri);
        }
    }

    private static bool TryCreateUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri);
    }

    private static bool TryCreateDependency(
        string value,
        out IPackageDetails.Dependency dependency
    )
    {
        dependency = default;
        string trimmedValue = value.Trim();
        if (trimmedValue == "")
            return false;

        string name = trimmedValue;
        string version = "";
        int versionStart = trimmedValue.IndexOf('[', StringComparison.Ordinal);
        if (versionStart >= 0)
        {
            name = trimmedValue[..versionStart].Trim();
            version = trimmedValue[(versionStart + 1)..].TrimEnd(']').Trim();
        }

        if (name.Contains(' '))
        {
            name = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        }

        if (name == "")
            return false;

        dependency = new IPackageDetails.Dependency
        {
            Name = name,
            Version = version,
            Mandatory = true,
        };
        return true;
    }
}
