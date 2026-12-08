using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.PowerShellManager;

namespace UniGetUI.PackageEngine.Managers.Chocolatey
{
    public class PowerShell7DetailsHelper : BaseNuGetDetailsHelper
    {
        public PowerShell7DetailsHelper(BaseNuGet manager)
            : base(manager) { }

        protected override string? GetOwnedInstallLocation_UnSafe(IPackage package) =>
            GetInstallLocation_UnSafe(package);

        protected override string? GetInstallLocation_UnSafe(IPackage package) =>
            GetScopedInstallLocation(
                package.OverridenOptions.Scope,
                Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "PowerShell",
                    "Modules",
                    package.Id
                ),
                Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "PowerShell",
                    "Modules",
                    package.Id
                )
            );
    }
}
