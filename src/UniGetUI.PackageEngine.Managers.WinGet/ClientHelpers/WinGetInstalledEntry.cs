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
            // WinGet names the view by the architecture it stands for on this machine.
            ArpView? view = parts[2].ToLowerInvariant() switch
            {
                "x64" or "arm64" => ArpView.Registry64,
                "x86" or "arm" => ArpView.Registry32,
                _ => null,
            };
            string key = parts[3];
            return hive is null || view is null || key.Length == 0 || key.Contains('\\')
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
            // WinGet also reports the family name; a conflicting one leaves the entry unproven.
            string[] reported = packageFamilyNames?.Where(name => !string.IsNullOrWhiteSpace(name)).ToArray() ?? [];
            return reported.Length == 0 || reported.Contains(familyName, StringComparer.OrdinalIgnoreCase)
                ? new MsixInstalledEntry(familyName, fullName)
                : null;
        }

        return null;
    }
}
