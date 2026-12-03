using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager;

/// <summary>The folder of an installed PowerShell module, in the only shape the Agent reads.</summary>
public static class PowerShellModuleLocation
{
    /// <summary>
    /// <paramref name="installedLocation"/> when it is a plain local drive path ending with
    /// <c>Modules\&lt;module&gt;\&lt;version&gt;</c> for this module, else null.
    /// </summary>
    public static string? From(string? installedLocation, string moduleName)
    {
        if (IPackage.NormalizeInstallLocation(installedLocation)?.TrimEnd('\\') is not { } location)
            return null;

        string[] parts = location.Split('\\');
        return parts.Length >= 4
            && parts[^3].Equals("Modules", StringComparison.OrdinalIgnoreCase)
            && parts[^2].Equals(moduleName, StringComparison.OrdinalIgnoreCase)
            && parts[^1].Length != 0
            ? location
            : null;
    }
}
