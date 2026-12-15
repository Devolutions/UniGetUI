using System.Diagnostics;
using System.Text.Json.Nodes;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.PackageEngine.Managers.NpmManager
{
    public class Npm : PackageManager
    {
        protected override IEnumerable<ManagerMaintenanceAction> GetExtraMaintenanceActions()
        {
            yield return new ManagerMaintenanceAction
            {
                Id = "clear-cache",
                Title = CoreTools.Translate("Clear cache"),
                Description = CoreTools.Translate("Delete the packages Npm keeps in its cache."),
                RunAsync = () => RunMaintenanceCommandAsync(Status.ExecutablePath, WithCallArguments("cache clean --force")),
            };
        }

        public override bool CommandLineIsShellInterpreted => true;

        public Npm()
        {
            Capabilities = new ManagerCapabilities
            {
                CanReinstallOnUpdate = true,
                ReinstallsOnUpdateOnlyGlobalPackages = true,
                CanRunAsAdmin = true,
                SupportsCustomVersions = true,
                SupportsCustomVersionsOnUpdate = false,
                CanDownloadInstaller = true,
                SupportsCustomScopes = true,
                CanListDependencies = true,
                SupportsPreRelease = true,
                SupportsProxy = ProxySupport.No,
                SupportsProxyAuth = false,
                KnowsPackageReleaseDate = PackageReleaseDateSupport.Yes,
            };

            Properties = new ManagerProperties
            {
                Id = "npm",
                Name = "Npm",
                SetupGuide = "PACKAGE_MANAGERS.md#npm",
                InstallCommands = new(Windows: "winget install --exact --id OpenJS.NodeJS.LTS", MacOS: "brew install node"),
                Description = CoreTools.Translate(
                    "Node JS's package manager. Full of libraries and other utilities that orbit the javascript world<br>Contains: <b>Node javascript libraries and other related utilities</b>"
                ),
                IconId = IconType.Node,
                ColorIconId = "node_color",
                ExecutableFriendlyName = "npm",
                InstallVerb = "install",
                UninstallVerb = "uninstall",
                UpdateVerb = "install",
                DefaultSource = new ManagerSource(this, "npm", new Uri("https://www.npmjs.com/")),
                KnownSources = [new ManagerSource(this, "npm", new Uri("https://www.npmjs.com/"))],
            };

            DetailsHelper = new NpmPkgDetailsHelper(this);
            OperationHelper = new NpmPkgOperationHelper(this);
        }

        protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Status.ExecutablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile
                ),
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };

            if (
                Status.OperationCallArgs.Count is 0
                && !string.IsNullOrWhiteSpace(Status.ExecutableCallArgs)
            )
                startInfo.Arguments = BuildSearchArguments(query);
            else
                Status.ApplyArguments(startInfo, "search", query, "--json");

            using Process p = new() { StartInfo = startInfo };

            IProcessTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.FindPackages, p);
            CoreTools.StartAndCloseStandardInput(p);

            string strContents = p.StandardOutput.ReadToEnd();
            logger.AddToStdOut(strContents);
            logger.AddToStdErr(p.StandardError.ReadToEnd());
            p.WaitForExit();
            logger.Close(p.ExitCode);

            return ParseSearchOutput(strContents, DefaultSource, this);
        }

        // npm's configuration (npm_config_global, an npmrc) can turn global mode on: a local listing
        // says so, or it would list global packages as the local project's, and operations on those
        // rows, which pass --no-global, would act on the local project instead.
        internal static string ListingArguments(string command, string? scope) =>
            $" {command} {(scope == PackageScope.Global ? "--global" : "--no-global")}";

        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
        {
            List<Package> Packages = [];
            foreach (
                var options in new OverridenInstallationOptions[]
                {
                    new(PackageScope.Local),
                    new(PackageScope.Global),
                }
            )
            {
                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = Status.ExecutablePath,
                        Arguments = Status.ExecutableCallArgs + ListingArguments("outdated --json", options.Scope),
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Environment.GetFolderPath(
                            Environment.SpecialFolder.UserProfile
                        ),
                        StandardOutputEncoding = System.Text.Encoding.UTF8,
                    },
                };

                IProcessTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.ListUpdates, p);
                CoreTools.StartAndCloseStandardInput(p);

                string strContents = p.StandardOutput.ReadToEnd();
                logger.AddToStdOut(strContents);
                string error = p.StandardError.ReadToEnd();
                logger.AddToStdErr(error);
                p.WaitForExit();
                logger.Close(p.ExitCode);
                ThrowIfListingFailed(p.ExitCode, strContents, error, options.Scope);

                Packages.AddRange(ParseAvailableUpdatesOutput(strContents, DefaultSource, this, options));
            }
            return Packages;
        }

        private void ThrowIfListingFailed(int exitCode, string output, string error, string? scope)
        {
            if (IsListingFailure(exitCode, output, scope))
            {
                var failure = new InvalidOperationException(
                    $"{Name} exited with code {exitCode} while listing packages: {error.Trim()}"
                );
                Logger.Warn(failure.Message);
                PackageListingScope.ReportIncomplete(failure);
            }
        }

        // `npm outdated` exits 1 when updates exist, and `npm list` exits 1 with an ELSPROBLEMS
        // error (extraneous or invalid packages) while still printing the whole tree. With
        // --global, both exit 1 with an ENOENT error when the global prefix folder does not
        // exist, which only means that nothing is installed globally. Any other nonzero exit,
        // or one without JSON output, is a failed listing, as is an ENOENT error for a path
        // inside node_modules, such as a deleted global package folder.
        internal static bool IsListingFailure(int exitCode, string output, string? scope)
        {
            if (exitCode == 0)
                return false;
            if (string.IsNullOrWhiteSpace(output))
                return true;

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(output);
            }
            catch (System.Text.Json.JsonException)
            {
                return true;
            }

            if (root is not JsonObject contents)
                return true;

            return contents["error"] is JsonObject errorObject
                && (errorObject["code"] is not null || errorObject["summary"] is not null)
                && errorObject["current"] is null
                && errorObject["latest"] is null
                && errorObject["code"]?.ToString() != "ELSPROBLEMS"
                && !(scope == PackageScope.Global && IsMissingGlobalPrefix(errorObject));
        }

        // The error names the missing path in quotes, as in
        // "ENOENT: no such file or directory, lstat 'C:\Users\user\AppData\Roaming\npm'".
        private static bool IsMissingGlobalPrefix(JsonObject errorObject)
        {
            if (errorObject["code"]?.ToString() != "ENOENT")
                return false;

            string summary = errorObject["summary"]?.ToString() ?? "";
            int start = summary.IndexOf('\'');
            int end = start < 0 ? -1 : summary.IndexOf('\'', start + 1);
            if (end < 0)
                return false;

            return !summary[(start + 1)..end]
                .Split('\\', '/')
                .Contains("node_modules", StringComparer.OrdinalIgnoreCase);
        }

        protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
        {
            List<Package> Packages = [];
            foreach (
                var options in new OverridenInstallationOptions[]
                {
                    new(PackageScope.Local),
                    new(PackageScope.Global),
                }
            )
            {
                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = Status.ExecutablePath,
                        Arguments = Status.ExecutableCallArgs + ListingArguments("list --json --long", options.Scope),
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Environment.GetFolderPath(
                            Environment.SpecialFolder.UserProfile
                        ),
                        StandardOutputEncoding = System.Text.Encoding.UTF8,
                    },
                };

                IProcessTaskLogger logger = TaskLogger.CreateNew(
                    LoggableTaskType.ListInstalledPackages,
                    p
                );
                CoreTools.StartAndCloseStandardInput(p);

                string strContents = p.StandardOutput.ReadToEnd();
                logger.AddToStdOut(strContents);
                string error = p.StandardError.ReadToEnd();
                logger.AddToStdErr(error);
                p.WaitForExit();
                logger.Close(p.ExitCode);
                ThrowIfListingFailed(p.ExitCode, strContents, error, options.Scope);

                Packages.AddRange(ParseInstalledPackagesOutput(strContents, DefaultSource, this, options));
            }

            return Packages;
        }

        /// <summary>
        /// When npm is reached through its own npm.ps1 the query travels as a separate argument, so
        /// nothing has to be escaped. The remaining case is a Windows install without npm.ps1, where
        /// the call still goes through powershell -Command and the query has to be quoted.
        /// </summary>
        private string BuildSearchArguments(string query) =>
            Status.ExecutableCallArgs
            + " search "
            + CoreTools.EscapePowerShellSingleQuoted(query)
            + " --json";

        public override IReadOnlyList<string> FindCandidateExecutableFiles()
        {
            if (OperatingSystem.IsWindows())
                return CoreTools.WhichMultiple("npm.cmd")
                    .Concat(CoreTools.WhichMultiple("npm.exe"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            return CoreTools.WhichMultiple("npm")
                .Concat(
                    GetNvmBinDirectories(
                            Environment.GetEnvironmentVariable,
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                        )
                        .Select(directory => Path.Join(directory, "npm"))
                        .Where(IsExecutableFile)
                )
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        internal static IReadOnlyList<string> GetNvmBinDirectories(
            Func<string, string?> readEnvironmentVariable,
            string userProfileDirectory
        )
        {
            string nvmDirectory;
            if (readEnvironmentVariable("NVM_DIR")?.Trim() is { Length: > 0 } configured)
                nvmDirectory = configured;
            else if (userProfileDirectory.Trim() is { Length: > 0 } userProfile)
                nvmDirectory = Path.Join(userProfile, ".nvm");
            else
                return [];

            List<(Version Version, string Directory)> installed = [];
            try
            {
                string versionsDirectory = Path.Join(nvmDirectory, "versions", "node");
                if (!Directory.Exists(versionsDirectory))
                    return [];

                foreach (string directory in Directory.EnumerateDirectories(versionsDirectory))
                {
                    string name = Path.GetFileName(directory);
                    if (name.StartsWith('v') && Version.TryParse(name[1..], out Version? version))
                        installed.Add((version, directory));
                }
            }
            catch (IOException)
            {
                return [];
            }
            catch (UnauthorizedAccessException)
            {
                return [];
            }

            installed.Sort((a, b) => b.Version.CompareTo(a.Version));

            if (ResolveNvmAlias(nvmDirectory, "default") is { } defaultVersion)
            {
                int index = installed.FindIndex(entry => MatchesNvmVersion(entry.Version, defaultVersion));
                if (index > 0)
                {
                    var entry = installed[index];
                    installed.RemoveAt(index);
                    installed.Insert(0, entry);
                }
            }

            return installed.Select(entry => Path.Join(entry.Directory, "bin")).ToArray();
        }

        private static string? ResolveNvmAlias(string nvmDirectory, string alias)
        {
            for (int hop = 0; hop < 8; hop++)
            {
                string value;
                try
                {
                    string aliasFile = Path.Join(nvmDirectory, "alias", alias);
                    if (!File.Exists(aliasFile))
                        return null;
                    value = File.ReadAllText(aliasFile).Trim();
                }
                catch (IOException)
                {
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }

                if (value.Length is 0 || value is "node" or "stable")
                    return null;
                if (IsNvmVersionSpecification(value))
                    return value;
                alias = value;
            }

            return null;
        }

        private static bool IsNvmVersionSpecification(string value)
        {
            string[] parts = (value.StartsWith('v') ? value[1..] : value).Split('.');
            return parts.Length is >= 1 and <= 3
                && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
        }

        private static bool MatchesNvmVersion(Version version, string specification)
        {
            string[] parts = specification.TrimStart('v').Split('.');
            int[] components = [version.Major, version.Minor, version.Build];
            if (parts.Length > components.Length)
                return false;

            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out int value) || value != components[i])
                    return false;
            }

            return true;
        }

        private static bool IsExecutableFile(string path)
        {
            if (!File.Exists(path))
                return false;

            if (OperatingSystem.IsWindows())
                return true;

            const UnixFileMode ExecutableBits =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

            try
            {
                return (File.GetUnixFileMode(path) & ExecutableBits) is not 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        internal static string AppendDirectoryToPath(string? currentPath, string directory)
        {
            if (string.IsNullOrEmpty(currentPath))
                return directory;

            string trimmedDirectory = Path.TrimEndingDirectorySeparator(directory);
            bool alreadyPresent = currentPath
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(entry => Path.TrimEndingDirectorySeparator(entry) == trimmedDirectory);

            return alreadyPresent ? currentPath : currentPath + Path.PathSeparator + directory;
        }

        protected override void _loadManagerExecutableFile(
            out bool found,
            out string path,
            out string callArguments
        )
        {
            var (_found, _executable) = GetExecutableFile();

            found = _found;

            if (OperatingSystem.IsWindows())
            {
                path = CoreData.PowerShell5;
                callArguments =
                    $"-NoProfile -ExecutionPolicy Bypass -Command \"{_executable.Replace(" ", "` ")}\" ";
                return;
            }

            if (found && Path.GetDirectoryName(_executable) is { Length: > 0 } executableDirectory)
            {
                string? currentPath = Environment.GetEnvironmentVariable("PATH");
                string updatedPath = AppendDirectoryToPath(currentPath, executableDirectory);
                if (updatedPath != currentPath)
                {
                    Environment.SetEnvironmentVariable("PATH", updatedPath);
                    Logger.Info($"Added {executableDirectory} to the PATH so npm can reach its node");
                }
            }

            path = _executable;
            callArguments = "";
        }

        protected override IReadOnlyList<string> _getOperationCallArgs(
            string executablePath,
            string callArguments
        )
        {
            if (!OperatingSystem.IsWindows())
                return [];

            var (found, executable) = GetExecutableFile();
            if (!found)
                return [];

            string? script = ResolvePowerShellEntryPoint(executable);
            if (script is null)
                return [];

            // Finding npm.ps1 does not prove this shell may run it, and npm.cmd still works, so
            // the capability is confirmed before giving up the working fallback.
            if (!CoreTools.PowerShellLauncherWorks(executablePath, CoreData.PowerShellOperationLauncher))
            {
                Logger.Warn("Not using -File for npm operations; falling back to -Command");
                return [];
            }

            return ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script];
        }

        /// <summary>
        /// npm ships an npm.ps1 next to the npm.cmd shim. Running that script with -File keeps the
        /// operation parameters as argv instead of handing them to a shell to re-parse.
        /// </summary>
        internal static string? ResolvePowerShellEntryPoint(string executable)
        {
            string? directory = Path.GetDirectoryName(executable);
            if (string.IsNullOrEmpty(directory))
                return null;

            string candidate = Path.Join(
                directory,
                Path.GetFileNameWithoutExtension(executable) + ".ps1"
            );
            return File.Exists(candidate) ? candidate : null;
        }

        public override int? CompareVersions(string versionA, string versionB)
        {
            if (
                SemanticVersion.TryParse(versionA, out SemanticVersion parsedA)
                && SemanticVersion.TryParse(versionB, out SemanticVersion parsedB)
            )
                return parsedA.CompareTo(parsedB);

            return base.CompareVersions(versionA, versionB);
        }

        protected override void _loadManagerVersion(out string version)
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = Status.ExecutableCallArgs + "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile
                    ),
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                },
            };
            CoreTools.StartAndCloseStandardInput(process);
            version = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
        }

        internal static IReadOnlyList<Package> ParseSearchOutput(
            string output,
            IManagerSource source,
            IPackageManager manager
        )
        {
            List<Package> packages = [];

            void TryAdd(JsonNode? node)
            {
                string? id = node?["name"]?.ToString();
                string? version = node?["version"]?.ToString();
                if (id is not null && version is not null)
                    packages.Add(new Package(CoreTools.FormatAsName(id), id, version, source, manager));
            }

            bool parsedAsArray = false;
            int arrayStart = output.IndexOf('[');
            if (arrayStart >= 0)
            {
                try
                {
                    JsonArray? results = JsonNode.Parse(output[arrayStart..]) as JsonArray;
                    foreach (JsonNode? entry in results ?? [])
                        TryAdd(entry);
                    parsedAsArray = true;
                }
                catch (Exception e)
                {
                    Logger.Warn($"npm search JSON array parse failed, falling back to NDJSON: {e.Message}");
                }
            }

            if (!parsedAsArray)
            {
                foreach (string line in output.Split('\n'))
                {
                    string trimmed = line.Trim();
                    if (!trimmed.StartsWith("{"))
                        continue;

                    try
                    {
                        TryAdd(JsonNode.Parse(trimmed));
                    }
                    catch (Exception e)
                    {
                        Logger.Warn($"npm search NDJSON line parse failed: {e.Message}");
                    }
                }
            }

            return packages;
        }

        internal static IReadOnlyList<Package> ParseAvailableUpdatesOutput(
            string output,
            IManagerSource source,
            IPackageManager manager,
            OverridenInstallationOptions options
        )
        {
            List<Package> packages = [];
            if (!output.Any())
                return packages;

            foreach (var (packageId, packageData) in ParseListingEntries(output))
            {
                try
                {
                    string? version = packageData?["current"]?.ToString();
                    string? newVersion = packageData?["latest"]?.ToString();
                    if (version is not null && newVersion is not null)
                    {
                        packages.Add(
                            new Package(
                                CoreTools.FormatAsName(packageId),
                                packageId,
                                version,
                                newVersion,
                                source,
                                manager,
                                options
                            )
                        );
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    ReportListingParseFailure(error);
                }
            }

            return packages;
        }

        internal static IReadOnlyList<Package> ParseInstalledPackagesOutput(
            string output,
            IManagerSource source,
            IPackageManager manager,
            OverridenInstallationOptions options
        )
        {
            List<Package> packages = [];
            if (!output.Any())
                return packages;

            foreach (var (packageId, packageData) in ParseListingEntries(output, installed: true))
            {
                try
                {
                    string? version = packageData?["version"]?.ToString();
                    if (version is not null)
                    {
                        packages.Add(
                            new Package(
                                CoreTools.FormatAsName(packageId),
                                packageId,
                                version,
                                source,
                                manager,
                                options
                            )
                            {
                                // Present when the listing was made with --long.
                                InstallLocation = packageData?["path"] is JsonValue path
                                    && path.TryGetValue(out string? location)
                                    ? IPackage.NormalizeInstallLocation(location)
                                    : null,
                            }
                        );
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    ReportListingParseFailure(error);
                }
            }

            return packages;
        }

        private static IReadOnlyDictionary<string, JsonNode?> ParseListingEntries(string output, bool installed = false)
        {
            try
            {
                if (JsonNode.Parse(output) is not JsonObject contents)
                    throw new System.Text.Json.JsonException("npm listing must be a JSON object.");
                if (!installed)
                    return contents.ToDictionary();

                return contents["dependencies"] switch
                {
                    null => new Dictionary<string, JsonNode?>(),
                    JsonObject dependencies => dependencies.ToDictionary(),
                    _ => throw new System.Text.Json.JsonException("npm dependencies must be a JSON object."),
                };
            }
            catch (Exception error) when (error is System.Text.Json.JsonException or ArgumentException)
            {
                ReportListingParseFailure(error);
                return new Dictionary<string, JsonNode?>();
            }
        }

        private static void ReportListingParseFailure(Exception error)
        {
            Logger.Warn($"Could not parse an npm package listing: {error.Message}");
            PackageListingScope.ReportIncomplete(error);
        }
    }
}
