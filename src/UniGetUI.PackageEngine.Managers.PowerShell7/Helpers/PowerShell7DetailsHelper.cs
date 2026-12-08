using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.PowerShellManager;

namespace UniGetUI.PackageEngine.Managers.Chocolatey
{
    public class PowerShell7DetailsHelper : BaseNuGetDetailsHelper
    {
        public PowerShell7DetailsHelper(BaseNuGet manager)
            : base(manager) { }

        protected override string? GetInstallLocation_UnSafe(IPackage package) =>
            GetInstallLocation(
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

        internal static string? GetInstallLocation(string? scope, string userPath, string systemPath)
        {
            string[] candidates = scope switch
            {
                PackageScope.User => [userPath],
                PackageScope.Machine => [systemPath],
                _ => [userPath, systemPath],
            };
            return candidates.FirstOrDefault(Directory.Exists);
        }
    }
}
