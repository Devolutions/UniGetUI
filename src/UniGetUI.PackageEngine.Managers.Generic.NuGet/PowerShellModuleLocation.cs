using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager;

/// <summary>The folder of an installed PowerShell module, in the only shape the Agent reads.</summary>
public static class PowerShellModuleLocation
{
    /// <summary>
    /// The module's <c>Modules\&lt;module&gt;\&lt;version&gt;</c> folder from its reported
    /// <paramref name="installedLocation"/>, or null when that is not a plain local drive path of
    /// that shape. Some PSResourceGet versions report the shared <c>Modules</c> root instead, which
    /// is completed with the module's name and version.
    /// </summary>
    public static string? From(string? installedLocation, string moduleName, string version)
    {
        if (IPackage.NormalizeInstallLocation(installedLocation)?.TrimEnd('\\') is not { } location)
            return null;

        if (location.EndsWith(@"\Modules", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsSegment(moduleName) || !IsSegment(version))
                return null;
            location = $@"{location}\{moduleName}\{version}";
        }

        string[] parts = location.Split('\\');
        return parts.Length >= 4
            && parts[^3].Equals("Modules", StringComparison.OrdinalIgnoreCase)
            && parts[^2].Equals(moduleName, StringComparison.OrdinalIgnoreCase)
            && parts[^1].Length != 0
            ? IPackage.NormalizeInstallLocation(location)
            : null;
    }

    private static bool IsSegment(string value) =>
        value.Length != 0 && value is not ("." or "..") && value.IndexOfAny(['\\', '/', ':', '\0']) < 0;
}
