using System.Diagnostics;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.Chocolatey;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager
{
    public class PowerShell : BaseNuGet
    {
        public override bool CommandLineIsShellInterpreted => true;

        public PowerShell()
        {
            Dependencies = [PowerShellGetDependency.Create(this)];

            Capabilities = new ManagerCapabilities
            {
                CanRunAsAdmin = true,
                CanSkipIntegrityChecks = true,
                SupportsCustomVersions = true,
                SupportsCustomVersionsOnUpdate = false,
                CanDownloadInstaller = true,
                SupportsReleaseNotes = true,
                SupportsCustomScopes = true,
                // Update-Module/Uninstall-Module (PowerShellGet) take no -Scope; only Install-Module does
                SupportsCustomScopesOnUpdate = false,
                SupportsCustomScopesOnUninstall = false,
                CanListDependencies = true,
                SupportsCustomSources = true,
                SupportsPreRelease = true,
                SupportsCustomPackageIcons = true,
                Sources = new SourceCapabilities
                {
                    KnowsPackageCount = false,
                    KnowsUpdateDate = false,
                },
                SupportsProxy = ProxySupport.Partially,
                SupportsProxyAuth = true,
                KnowsPackageReleaseDate = PackageReleaseDateSupport.Yes,
            };

            Properties = new ManagerProperties
            {
                Id = "winps",
                Name = "PowerShell",
                SetupGuide = "PACKAGE_MANAGERS.md#powershell-5x",
                DisplayName = "PowerShell 5.x",
                Description = CoreTools.Translate(
                    "PowerShell's package manager. Find libraries and scripts to expand PowerShell capabilities<br>Contains: <b>Modules, Scripts, Cmdlets</b>"
                ),
                IconId = IconType.PowerShell,
                ColorIconId = "powershell_color",
                ExecutableFriendlyName = "powershell.exe",
                InstallVerb = "Install-Module",
                UninstallVerb = "Uninstall-Module",
                UpdateVerb = "Update-Module",
                KnownSources =
                [
                    new ManagerSource(
                        this,
                        "PSGallery",
                        new Uri("https://www.powershellgallery.com/api/v2")
                    ),
                    new ManagerSource(
                        this,
                        "PoshTestGallery",
                        new Uri("https://www.poshtestgallery.com/api/v2")
                    ),
                ],
                DefaultSource = new ManagerSource(
                    this,
                    "PSGallery",
                    new Uri("https://www.powershellgallery.com/api/v2")
                ),
            };

            DetailsHelper = new PowerShellDetailsHelper(this);
            SourcesHelper = new PowerShellSourceHelper(this);
            OperationHelper = new PowerShellPkgOperationHelper(this);
        }

        protected override IReadOnlyList<Package> _getInstalledPackages_UnSafe()
        {
            using Process p = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments =
                        Status.ExecutableCallArgs
                        + " \"" + InstalledListingCommand + "\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                },
            };

            IProcessTaskLogger logger = TaskLogger.CreateNew(
                LoggableTaskType.ListInstalledPackages,
                p
            );

            PrepareProcessEnvironment(p.StartInfo.Environment);
            p.Start();
            Task<string> stderr = p.StandardError.ReadToEndAsync();
            string? line;
            List<string> outputLines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(line);
                outputLines.Add(line);
            }

            string error = stderr.GetAwaiter().GetResult();
            logger.AddToStdErr(error);
            p.WaitForExit();
            logger.Close(p.ExitCode);
            if (p.ExitCode != 0)
            {
                var failure = new InvalidOperationException(
                    $"{Name} exited with code {p.ExitCode} while listing packages: {error.Trim()}"
                );
                Logger.Warn(failure.Message);
                UniGetUI.PackageEngine.Interfaces.PackageListingScope.ReportIncomplete(failure);
            }

            return ParseInstalledPackages(outputLines, this);
        }

        // Resolve the command before clearing errors so handled PowerShellGet startup errors
        // do not count as package listing failures. Redirected output otherwise uses the OEM code
        // page, which garbles non-ASCII module paths.
        internal const string InstalledListingCommand =
            "try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch {};"
            + " $null = Get-Command Get-InstalledModule -ErrorAction Stop;"
            + " $Error.Clear(); Get-InstalledModule | ForEach-Object { $_.Name + [char]9 + $_.Version + [char]9 + $_.Repository + [char]9 + $_.InstalledLocation };"
            + " if (@($Error | Where-Object { -not ($_.Exception -is [Management.Automation.ArgumentTransformationMetadataException]"
            + " -and $_.InvocationInfo.Line -match '^\\s*\\$(Installed|Updated)Date\\s*=\\s*\\$null\\s*$') }).Count -gt 0) { exit 1 }";

        protected override bool UseSubstringSearch => true;

        public override List<string> FindCandidateExecutableFiles()
        {
            var candidates = CoreTools.WhichMultiple("powershell.exe");
            if (candidates.Count is 0)
                candidates.Add(CoreData.PowerShell5);
            return candidates;
        }

        protected override void _loadManagerExecutableFile(
            out bool found,
            out string path,
            out string callArguments
        )
        {
            var (_found, _path) = GetExecutableFile();
            found = _found;
            path = _path;
            callArguments = CallArguments;
        }

        // -NonInteractive is required because a listing process whose stdin is a redirected pipe
        // can be blocked forever by a confirmation prompt that nobody can answer, which then
        // makes the listing time out and get killed with no output at all (issue #6015).
        internal const string CallArguments = " -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command";

        private const int PackageListingTaskTimeout = 180;

        // Windows PowerShell 5.x can take over a minute to load PowerShellGet before a listing
        // produces any output, and a process killed on timeout cannot write the module analysis
        // cache that would speed up the next launch, so every subsequent listing pays the full
        // cold-start cost again. Give these listings three minutes instead (issue #6015).
        public override TimeSpan ListingTaskTimeout => TimeSpan.FromSeconds(PackageListingTaskTimeout);

        public override void PrepareProcessEnvironment(IDictionary<string, string?> environment)
        {
            WindowsPowerShellModulePath.Apply(environment);

            // PowerShellGet's Add-Type compilation can fail with an inherited Windows temp
            // directory. Use the user's temp directory without replacing custom temp locations.
            string systemTemp = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            string userTemp = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
            foreach (string variable in new[] { "TEMP", "TMP" })
            {
                if (environment.TryGetValue(variable, out string? value)
                    && value is not null
                    && string.Equals(Path.TrimEndingDirectorySeparator(value), systemTemp, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(userTemp);
                    environment[variable] = userTemp;
                }
            }
        }

        protected override IReadOnlyList<string> _getOperationCallArgs(
            string executablePath,
            string callArguments
        )
        {
            // Degrade to the concatenated -Command form when the launcher cannot run: operations
            // keep working exactly as they did before, and the parameter validation in
            // BasePkgOperationHelper still rejects anything a shell could reinterpret.
            string launcher = CoreData.PowerShellOperationLauncher;
            if (!CoreTools.PowerShellLauncherWorks(executablePath, launcher))
            {
                Logger.Warn(
                    $"Not using the PowerShell operation launcher at {launcher}; falling back to -Command"
                );
                return [];
            }

            return ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", launcher, "tls12"];
        }

        protected override void _loadManagerVersion(out string version)
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = Status.ExecutableCallArgs + " \"echo $PSVersionTable\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                },
            };
            PrepareProcessEnvironment(process.StartInfo.Environment);
            process.Start();
            version = process.StandardOutput.ReadToEnd().Trim();
        }

        internal static IReadOnlyList<Package> ParseInstalledPackages(
            IEnumerable<string> outputLines,
            PowerShell manager
        )
        {
            List<Package> packages = [];

            foreach (string line in outputLines)
            {
                string[] elements = line.Split('\t');
                if (elements.Length < 3)
                    continue;

                for (int i = 0; i < elements.Length; i++)
                    elements[i] = elements[i].Trim();

                if (elements[0].Length == 0)
                    continue;

                packages.Add(
                    new Package(
                        CoreTools.FormatAsName(elements[0]),
                        elements[0],
                        elements[1],
                        manager.SourcesHelper.Factory.GetSourceOrDefault(elements[2]),
                        manager
                    )
                    {
                        InstallLocation = elements.Length > 3
                            ? UniGetUI.PackageEngine.Managers.PowerShellManager.PowerShellModuleLocation.From(elements[3], elements[0], elements[1])
                            : null,
                    }
                );
            }

            return packages;
        }
    }
}
