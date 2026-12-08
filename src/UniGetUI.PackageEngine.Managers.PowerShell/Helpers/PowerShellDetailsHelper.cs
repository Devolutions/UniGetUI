using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.PowerShellManager;

namespace UniGetUI.PackageEngine.Managers.Chocolatey
{
    public class PowerShellDetailsHelper : BaseNuGetDetailsHelper
    {
        public PowerShellDetailsHelper(BaseNuGet manager)
            : base(manager) { }

        protected override string? GetOwnedInstallLocation_UnSafe(IPackage package) =>
            GetInstallLocation_UnSafe(package);

        protected override string? GetInstallLocation_UnSafe(IPackage package) =>
            GetScopedInstallLocation(
                package.OverridenOptions.Scope,
                Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "WindowsPowerShell",
                    "Modules",
                    package.Id
                ),
                Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "WindowsPowerShell",
                    "Modules",
                    package.Id
                )
            );
    }
}
