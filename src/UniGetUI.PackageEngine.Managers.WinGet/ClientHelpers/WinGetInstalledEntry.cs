using System.Security;
using Microsoft.Win32;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.WingetManager;

/// <summary>Reads the installed entry WinGet correlated a package with from its local identifier.</summary>
internal static class WinGetInstalledEntry
{
    /// <summary>
    /// <c>ARP\&lt;Machine|User&gt;\&lt;architecture&gt;\&lt;key&gt;</c> or <c>MSIX\&lt;package full name&gt;</c>;
    /// anything else, such as a catalog identifier, names no entry.
    /// </summary>
    internal static InstalledEntry? FromLocalId(string? localId, IEnumerable<string>? packageFamilyNames = null)
    {
        if (string.IsNullOrWhiteSpace(localId))
            return null;

        string[] parts = localId.Split('\\', 4);
        if (parts.Length == 4 && parts[0].Equals("ARP", StringComparison.OrdinalIgnoreCase))
        {
            ArpHive? hive = parts[1].ToLowerInvariant() switch
            {
                "machine" => ArpHive.Machine,
                "user" => ArpHive.User,
                _ => null,
            };
            // WinGet names the view by the architecture it stands for on this machine. On ARM64,
            // the 32-bit view holds x86 entries, so an Arm entry has no view to name.
            ArpView? view = parts[2].ToLowerInvariant() switch
            {
                "x64" or "arm64" => ArpView.Registry64,
                "x86" => ArpView.Registry32,
                _ => null,
            };
            string key = parts[3];
            return hive is null || view is null || !IPackage.IsValidArpKey(key)
                ? null
                : new ArpInstalledEntry(hive.Value, view.Value, key);
        }

        if (parts.Length == 2 && parts[0].Equals("MSIX", StringComparison.OrdinalIgnoreCase))
        {
            string fullName = parts[1];
            string[] fields = fullName.Split('_');
            if (fields.Length != 5 || fields[0].Length == 0 || fields[4].Length == 0)
                return null;

            string familyName = $"{fields[0]}_{fields[4]}";
            if (!IPackage.IsValidMsixName(fullName) || !IPackage.IsValidMsixName(familyName))
                return null;
            // WinGet also reports the family name; a conflicting one leaves the entry unproven.
            string[] reported = packageFamilyNames?.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray() ?? [];
            return reported.Length == 0 || reported.Contains(familyName, StringComparer.OrdinalIgnoreCase)
                ? new MsixInstalledEntry(familyName, fullName)
                : null;
        }

        return null;
    }

    internal const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>
    /// The <c>InstallLocation</c> of an ARP entry, read from the key itself as WinGet does. Asking the
    /// COM server instead (<c>GetMetadata(InstalledLocation)</c>) crashes it before WinGet 1.11
    /// whenever the key has no such value (microsoft/winget-cli#5349), which ends the rest of the scan.
    /// </summary>
    internal static string? ReadInstallLocation(InstalledEntry? entry, string uninstallKeyPath = UninstallKeyPath)
    {
        if (entry is not ArpInstalledEntry arp || !OperatingSystem.IsWindows())
            return null;

        try
        {
            using var root = RegistryKey.OpenBaseKey(
                arp.Hive == ArpHive.Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                arp.View == ArpView.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32
            );
            using var key = root.OpenSubKey(uninstallKeyPath + @"\" + arp.Key);
            return IPackage.NormalizeInstallLocation(key?.GetValue("InstallLocation") as string);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Logger.Debug($"Could not read the install location of the ARP entry {arp.Key}: {ex.Message}");
            return null;
        }
    }
}
