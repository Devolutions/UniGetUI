using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.PackageClasses
{
    public sealed record BundleInstallScriptPlan(
        IReadOnlyList<string> Names,
        IReadOnlyList<string> Commands,
        IReadOnlyList<string> Unsupported
    );

    public static class BundleInstallScript
    {
        private static readonly string[] ApplicationManagers = ["Winget", "Scoop", "Chocolatey"];

        public const string RefreshPathCommand =
            "$env:Path = (($env:Path -split ';') + ([Environment]::GetEnvironmentVariable('Path', 'Machine') -split ';') + ([Environment]::GetEnvironmentVariable('Path', 'User') -split ';') | Where-Object { $_ } | Select-Object -Unique) -join ';'";

        public static BundleInstallScriptPlan Plan(IEnumerable<IPackage> packages, bool forceKill)
        {
            var names = new List<string>();
            var commands = new List<string>();
            var unsupported = new List<string>();

            foreach (var p in Order(packages))
            {
                if (p is not ImportedPackage pkg)
                {
                    unsupported.Add(Describe(p));
                    continue;
                }

                // Resolved before anything is appended: a package whose command line is refused
                // must contribute nothing at all, or its imported pre-install command would still
                // run from the script even though the install itself was dropped.
                IReadOnlyList<string> param;
                try
                {
                    var exported = pkg.installation_options.Copy();
                    exported.CustomInstallLocation = InstallOptionsFactory.ExpandPackagePlaceholders(
                        exported.CustomInstallLocation,
                        pkg
                    );
                    param = pkg.Manager.OperationHelper.GetStandaloneParameters(
                        pkg,
                        exported,
                        OperationType.Install
                    );
                }
                catch (InvalidOperationException ex)
                {
                    Logger.Warn($"Skipping {pkg.Id} in the exported script: {ex.Message}");
                    unsupported.Add(Describe(pkg));
                    continue;
                }

                names.Add(pkg.Name + " from " + pkg.Manager.DisplayName);

                foreach (var process in pkg.installation_options.KillBeforeOperation)
                {
                    // Refused rather than stripped: dropping a character would silently retarget
                    // the kill at whatever process the shortened name happens to match.
                    if (!CoreTools.IsSafeProcessImageName(process))
                    {
                        Logger.Warn(
                            $"Skipping the process \"{process}\" of {pkg.Id} in the exported script: it is not a usable process name."
                        );
                        continue;
                    }
                    commands.Add($"taskkill /im \"{process}\"" + (forceKill ? " /f" : ""));
                }

                if (pkg.installation_options.PreInstallCommand != "")
                    commands.Add(pkg.installation_options.PreInstallCommand);

                commands.Add($"{pkg.Manager.Properties.ExecutableFriendlyName} {string.Join(' ', param)}");

                if (pkg.installation_options.PostInstallCommand != "")
                    commands.Add(pkg.installation_options.PostInstallCommand);
            }

            return new BundleInstallScriptPlan(names, commands, unsupported);
        }

        public static IEnumerable<IPackage> Order(IEnumerable<IPackage> packages)
        {
            return packages
                .OrderBy(p => ManagerRank(p.Manager))
                .ThenBy(p => p.Manager.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Id, StringComparer.Ordinal);
        }

        private static int ManagerRank(IPackageManager manager)
        {
            int index = Array.IndexOf(ApplicationManagers, manager.Name);
            return index < 0 ? ApplicationManagers.Length : index;
        }

        public static string ManualInstallBlock(BundleInstallScriptPlan plan, bool afterRunning)
        {
            if (plan.Unsupported.Count == 0)
                return "";

            string title = afterRunning
                ? CoreTools.Translate("These packages were not installed by this script and must be installed manually:")
                : CoreTools.Translate("The following packages cannot be installed by this script and must be installed manually:");
            var lines = new List<string>
            {
                $"Write-Host {CoreTools.EscapePowerShellSingleQuoted(title)} -ForegroundColor Yellow",
            };
            lines.AddRange(
                plan.Unsupported.Select(entry =>
                    $"Write-Host {CoreTools.EscapePowerShellSingleQuoted($"  - {entry}")} -ForegroundColor Yellow"
                )
            );
            lines.Add("Write-Host \"\"");
            return string.Join('\n', lines);
        }

        private static string Describe(IPackage package) =>
            CoreTools.Translate(
                "{0} ({1}) from {2}",
                package.Name,
                package.Id,
                package.Source.AsString_DisplayName
            );
    }
}
