using System.Diagnostics;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.Choco;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.PackageClasses;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.ChocolateyManager
{
    public class Chocolatey : BaseNuGet
    {
        protected override IEnumerable<ManagerMaintenanceAction> GetExtraMaintenanceActions()
        {
            yield return new ManagerMaintenanceAction
            {
                Id = "clear-cache",
                Title = CoreTools.Translate("Clear cache"),
                Description = CoreTools.Translate("Delete the package metadata Chocolatey keeps in its local cache."),
                RunAsync = () => RunMaintenanceCommandAsync(Status.ExecutablePath, WithCallArguments("cache remove -y")),
            };
        }

        // Chocolatey emits its output in the system console code page, not UTF-8.
        public override Encoding OutputEncoding => CoreData.ConsoleEncoding;

        public static readonly string[] FALSE_PACKAGE_IDS =
        [
            "Directory",
            "Output is Id",
            "",
            "Did",
            "Features?",
            "Validation",
            "-",
            "being",
            "It",
            "Error",
            "L'accs",
            "Maximum",
            "This",
            "Output is package name ",
            "operable",
            "Invalid",
        ];
        public static readonly string[] FALSE_PACKAGE_VERSIONS =
        [
            "",
            "Version",
            "of",
            "Did",
            "Features?",
            "Validation",
            "-",
            "being",
            "It",
            "Error",
            "L'accs",
            "Maximum",
            "This",
            "packages",
            "current version",
            "installed version",
            "is",
            "program",
            "validations",
            "argument",
            "no",
        ];
        private const string DefaultSystemChocoPath = @"C:\ProgramData\chocolatey\bin\choco.exe";
        private const string LegacyInstallVariable = "ChocolateyInstall";
        private static int _inheritedProcessValueSanitized;
        private static readonly string[] LegacyBundledChocolateyPaths =
        [
            Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs\\WingetUI\\choco-cli"
            ),
            Path.Join(CoreData.UniGetUIDataDirectory, "Chocolatey"),
            Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UniGetUI\\Chocolatey"
            ),
            Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".wingetui\\Chocolatey"
            ),
        ];

        // AttemptFastRepair is a no-op here, so retrying a timed-out choco listing just spawns another (#4974).
        protected override bool RetryListingTasksOnTimeout => false;

        public Chocolatey()
        {
            Capabilities = new ManagerCapabilities
            {
                CanReinstallOnUpdate = true,
                InstalledPackagesKeepTheirSource = false,
                CanRunAsAdmin = true,
                CanDownloadInstaller = true,
                SupportsReleaseNotes = true,
                CanSkipIntegrityChecks = true,
                CanRunInteractively = true,
                SupportsCustomVersions = true,
                CanListDependencies = true,
                SupportsCustomArchitectures = true,
                SupportedCustomArchitectures = [Architecture.x86],
                SupportsPreRelease = true,
                SupportsCustomSources = true,
                SupportsCustomPackageIcons = true,
                Sources = new SourceCapabilities
                {
                    KnowsPackageCount = false,
                    KnowsUpdateDate = false,
                },
                SupportsProxy = ProxySupport.Yes,
                SupportsProxyAuth = true,
                KnowsPackageReleaseDate = PackageReleaseDateSupport.Yes,
            };

            Properties = new ManagerProperties
            {
                Id = "chocolatey",
                Name = "Chocolatey",
                SetupGuide = "PACKAGE_MANAGERS.md#chocolatey",
                InstallCommands = new(Windows: "winget install --exact --id Chocolatey.Chocolatey"),
                Description = CoreTools.Translate(
                    "The classical package manager for windows. You'll find everything there. <br>Contains: <b>General Software</b>"
                ),
                IconId = IconType.Chocolatey,
                ColorIconId = "choco_color",
                ExecutableFriendlyName = "choco.exe",
                InstallVerb = "install",
                UninstallVerb = "uninstall",
                UpdateVerb = "upgrade",
                KnownSources =
                [
                    new ManagerSource(
                        this,
                        "community",
                        new Uri("https://community.chocolatey.org/api/v2/")
                    ),
                ],
                DefaultSource = new ManagerSource(
                    this,
                    "community",
                    new Uri("https://community.chocolatey.org/api/v2/")
                ),
            };

            SourcesHelper = new ChocolateySourceHelper(this);
            DetailsHelper = new ChocolateyDetailsHelper(this);
            OperationHelper = new ChocolateyPkgOperationHelper(this);
        }

        public static string GetProxyArgument()
        {
            if (!Settings.Get(Settings.K.EnableProxy))
                return "";
            var proxyUri = Settings.GetProxyUrl();
            if (proxyUri is null)
                return "";

            if (Settings.Get(Settings.K.EnableProxyAuth) is false)
                return $"--proxy {proxyUri.ToString()}";

            var creds = Settings.GetProxyCredentials();
            if (creds is null)
                return $"--proxy {proxyUri.ToString()}";

            return $"--proxy={proxyUri.ToString()} --proxy-user={Uri.EscapeDataString(creds.UserName)}"
                + $" --proxy-password={Uri.EscapeDataString(creds.Password)}";
        }

        public static bool HasLegacyBundledInstallation()
        {
            foreach (string path in LegacyBundledChocolateyPaths)
            {
                if (
                    File.Exists(Path.Join(path, "choco.exe"))
                    || File.Exists(Path.Join(path, "bin", "choco.exe"))
                )
                {
                    return true;
                }
            }

            return false;
        }

        protected override void _performPreInitializationSteps()
        {
            RemoveStaleLegacyInstallVariable();
        }

        public static bool IsLegacyBundledChocolateyRoot(string? path)
        {
            string? normalized = NormalizeDirectory(path);
            if (normalized is null)
            {
                return false;
            }

            foreach (string legacyPath in LegacyBundledChocolateyPaths)
            {
                string? legacyRoot = NormalizeDirectory(legacyPath);
                if (legacyRoot is null)
                {
                    continue;
                }

                if (normalized.Equals(legacyRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (
                    normalized.StartsWith(
                        legacyRoot + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    return true;
                }
            }

            return false;
        }

        private static string? NormalizeDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(
                        Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'))
                    )
                );
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal readonly record struct LegacyInstallVariablePlan(
            bool RemoveUserValue,
            bool ReplaceProcessValue,
            string? NewProcessValue
        );

        internal static LegacyInstallVariablePlan PlanStaleLegacyInstallVariableRemoval(
            string? userValue,
            string? machineValue,
            string? processValue
        )
        {
            bool removeUserValue = IsLegacyBundledChocolateyRoot(userValue);
            string? remainingUserValue = removeUserValue ? null : userValue;

            if (!IsLegacyBundledChocolateyRoot(processValue))
            {
                return new LegacyInstallVariablePlan(removeUserValue, false, processValue);
            }

            string? replacement = null;
            if (!string.IsNullOrWhiteSpace(remainingUserValue))
            {
                replacement = remainingUserValue;
            }
            else if (!string.IsNullOrWhiteSpace(machineValue))
            {
                replacement = machineValue;
            }

            if (IsLegacyBundledChocolateyRoot(replacement))
            {
                replacement = null;
            }

            return new LegacyInstallVariablePlan(removeUserValue, true, replacement);
        }

        internal static void TEST_ResetInheritedProcessValueSanitation()
        {
            Interlocked.Exchange(ref _inheritedProcessValueSanitized, 0);
        }

        internal static void RemoveStaleLegacyInstallVariable()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                bool sanitizeInheritedProcessValue =
                    Interlocked.Exchange(ref _inheritedProcessValueSanitized, 1) == 0;

                string? userValue = Environment.GetEnvironmentVariable(
                    LegacyInstallVariable,
                    EnvironmentVariableTarget.User
                );
                string? machineValue = Environment.GetEnvironmentVariable(
                    LegacyInstallVariable,
                    EnvironmentVariableTarget.Machine
                );
                string? processValue = Environment.GetEnvironmentVariable(
                    LegacyInstallVariable,
                    EnvironmentVariableTarget.Process
                );

                LegacyInstallVariablePlan plan = PlanStaleLegacyInstallVariableRemoval(
                    userValue,
                    machineValue,
                    processValue
                );

                if (plan.RemoveUserValue)
                {
                    Logger.ImportantInfo(
                        $"Removing the stale {LegacyInstallVariable} user environment variable, which "
                            + $"pointed at the no longer supported bundled Chocolatey path {userValue}"
                    );

                    Environment.SetEnvironmentVariable(
                        LegacyInstallVariable,
                        null,
                        EnvironmentVariableTarget.User
                    );
                }

                if (sanitizeInheritedProcessValue && plan.ReplaceProcessValue)
                {
                    Logger.ImportantInfo(
                        $"Refreshing the inherited {LegacyInstallVariable} process environment "
                            + $"variable, which pointed at the no longer supported bundled Chocolatey "
                            + $"path {processValue}, to {plan.NewProcessValue ?? "no value"}"
                    );

                    Environment.SetEnvironmentVariable(
                        LegacyInstallVariable,
                        plan.NewProcessValue,
                        EnvironmentVariableTarget.Process
                    );
                }
            }
            catch (Exception ex)
            {
                Logger.Error(
                    $"Could not remove the stale {LegacyInstallVariable} user environment variable"
                );
                Logger.Error(ex);
            }
        }

        // Chocolatey's own lines, such as "Chocolatey v2.4.3" and "Chocolatey has determined 2
        // package(s) are outdated.", start with the word Chocolatey. Package IDs like ChocolateyGUI
        // can start with it too, but never contain a space.
        private static bool IsChocolateyMessage(string line) => line.StartsWith("Chocolatey ");

        internal IReadOnlyList<Package> ParseAvailableUpdates(IEnumerable<string> lines)
        {
            List<Package> packages = [];
            foreach (string line in lines)
            {
                if (IsChocolateyMessage(line))
                {
                    continue;
                }

                string[] elements = line.Split('|');
                for (int i = 0; i < elements.Length; i++)
                {
                    elements[i] = elements[i].Trim();
                }

                if (elements.Length <= 2)
                {
                    if (line.Contains('|'))
                    {
                        var failure = new InvalidDataException("A Chocolatey update row is missing columns.");
                        Logger.Warn(failure.Message);
                        PackageListingScope.ReportIncomplete(failure);
                    }
                    continue;
                }

                if (
                    FALSE_PACKAGE_IDS.Contains(elements[0])
                    || FALSE_PACKAGE_VERSIONS.Contains(elements[1])
                    || elements[1] == elements[2]
                    || (elements.Length > 3 && elements[3].Equals("true", StringComparison.OrdinalIgnoreCase))
                )
                {
                    continue;
                }

                packages.Add(
                    new Package(
                        CoreTools.FormatAsName(elements[0]),
                        elements[0],
                        elements[1],
                        elements[2],
                        DefaultSource,
                        this
                    )
                );
            }

            return packages;
        }

        internal IReadOnlyList<Package> ParseInstalledPackages(IEnumerable<string> lines)
        {
            List<Package> packages = [];
            foreach (string line in lines)
            {
                if (IsChocolateyMessage(line))
                {
                    continue;
                }

                string[] elements = line.Split(' ');
                for (int i = 0; i < elements.Length; i++)
                {
                    elements[i] = elements[i].Trim();
                }

                if (elements.Length <= 1)
                {
                    continue;
                }

                if (
                    FALSE_PACKAGE_IDS.Contains(elements[0])
                    || FALSE_PACKAGE_VERSIONS.Contains(elements[1])
                )
                {
                    continue;
                }

                packages.Add(
                    new Package(
                        CoreTools.FormatAsName(elements[0]),
                        elements[0],
                        elements[1],
                        DefaultSource,
                        this
                    )
                    {
                        InstallLocation = PackageFolder(
                            Status?.ExecutablePath,
                            elements[0],
                            Environment.GetEnvironmentVariable(LegacyInstallVariable)
                        ),
                    }
                );
            }

            return packages;
        }

        /// <summary>
        /// The folder `choco list` read a package from: the lib folder of the Chocolatey root, which
        /// is <c>ChocolateyInstall</c> when set (as Chocolatey resolves it), else the folder holding
        /// the executable (either the root itself or its bin folder).
        /// </summary>
        internal static string? PackageFolder(string? executablePath, string packageId, string? configuredRoot)
        {
            if (
                packageId.Length == 0
                || packageId is "." or ".."
                || packageId.IndexOfAny(['/', '\\', ':', '\0']) >= 0
            )
                return null;

            return RootFolder(executablePath, configuredRoot) is { } root
                ? IPackage.NormalizeInstallLocation($@"{root}\lib\{packageId}")
                : null;
        }

        internal static string? RootFolder(string? executablePath, string? configuredRoot)
        {
            string? root = IPackage.NormalizeInstallLocation(configuredRoot)?.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(configuredRoot))
            {
                if (
                    IPackage.NormalizeInstallLocation(executablePath) is not { } executable
                    || executable.LastIndexOf('\\') is not (>= 2 and var separator)
                )
                    return null;

                // A drive root such as E:\ leaves E:, which still forms E:\lib\<id>.
                root = executable[..separator];
                if (root.EndsWith(@"\bin", StringComparison.OrdinalIgnoreCase) && root.Length >= 6)
                    root = root[..^4];
            }

            return root is { Length: >= 2 } ? root : null;
        }

        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
        {
            using Process p = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = Status.ExecutableCallArgs + " outdated " + GetProxyArgument(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = OutputEncoding,
                    StandardErrorEncoding = OutputEncoding,
                },
            };

            IProcessTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.ListUpdates, p);
            p.Start();
            RegisterListingProcess(p);

            string? line;
            List<string> lines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(line);
                lines.Add(line);
            }

            string error = p.StandardError.ReadToEnd();
            logger.AddToStdErr(error);
            p.WaitForExit();
            logger.Close(p.ExitCode);
            ThrowIfListingFailed(p.ExitCode, error, lines);

            return ParseAvailableUpdates(lines);
        }

        // With enhanced exit codes, `choco outdated` exits 2 when updates exist and `choco list`
        // exits 2 when nothing is installed; both are successful listings.
        private void ThrowIfListingFailed(int exitCode, string error, IReadOnlyList<string> output)
        {
            if (exitCode is 0 or 2)
                return;

            string details = string.IsNullOrWhiteSpace(error)
                ? string.Join(' ', output.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(3))
                : error;
            var failure = new InvalidOperationException(
                $"{Name} exited with code {exitCode} while listing packages: {details.Trim()}"
            );
            Logger.Warn(failure.Message);
            PackageListingScope.ReportIncomplete(failure);
        }

        protected override IReadOnlyList<Package> _getInstalledPackages_UnSafe()
        {
            using Process p = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = Status.ExecutableCallArgs + " list " + GetProxyArgument(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = OutputEncoding,
                    StandardErrorEncoding = OutputEncoding,
                },
            };

            IProcessTaskLogger logger = TaskLogger.CreateNew(
                LoggableTaskType.ListInstalledPackages,
                p
            );
            p.Start();
            RegisterListingProcess(p);

            string? line;
            List<string> lines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(line);
                lines.Add(line);
            }

            string error = p.StandardError.ReadToEnd();
            logger.AddToStdErr(error);
            p.WaitForExit();
            logger.Close(p.ExitCode);
            ThrowIfListingFailed(p.ExitCode, error, lines);

            return ParseInstalledPackages(lines);
        }

        public override IReadOnlyList<string> FindCandidateExecutableFiles()
        {
            List<string> candidates = [];
            if (File.Exists(DefaultSystemChocoPath))
            {
                candidates.Add(DefaultSystemChocoPath);
            }

            foreach (string candidate in CoreTools.WhichMultiple("choco.exe"))
            {
                if (!candidates.Exists(existing => existing.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add(candidate);
                }
            }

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
            callArguments = "";
        }

        protected override void _loadManagerVersion(out string version)
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = "--version " + GetProxyArgument(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = OutputEncoding,
                    StandardErrorEncoding = OutputEncoding,
                },
            };
            process.Start();
            version = process.StandardOutput.ReadToEnd().Trim();
        }

        protected override void _performExtraLoadingSteps()
        {
            // Ensure the selected Chocolatey executable uses a matching installation root.
            var choco_dir =
                Path.GetDirectoryName(Status.ExecutablePath)?.Replace('/', '\\').Trim('\\') ?? "";
            if (choco_dir.EndsWith("bin"))
            {
                choco_dir = choco_dir[..^3].Trim('\\');
            }
            Environment.SetEnvironmentVariable(
                "chocolateyinstall",
                choco_dir,
                EnvironmentVariableTarget.Process
            );
        }
    }
}
