using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.Generic.PyPI;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.PipManager
{
    public partial class Pip : PackageManager
    {
        protected override IEnumerable<ManagerMaintenanceAction> GetExtraMaintenanceActions()
        {
            yield return new ManagerMaintenanceAction
            {
                Id = "clear-cache",
                Title = CoreTools.Translate("Clear cache"),
                Description = CoreTools.Translate("Delete the wheels and downloads Pip keeps in its cache."),
                RunAsync = () => RunMaintenanceCommandAsync(Status.ExecutablePath, WithCallArguments("cache purge")),
            };
        }

        public static string[] FALSE_PACKAGE_IDS =
        [
            "",
            "WARNING:",
            "[notice]",
            "Package",
            "DEPRECATION:",
        ];
        public static string[] FALSE_PACKAGE_VERSIONS = ["", "Ignoring", "invalid"];

        public Pip()
        {
            Dependencies = [];
            /*Dependencies = [
                // parse_pip_search is required for pip package finding to work
                new ManagerDependency(
                    "parse-pip-search",
                    CoreData.PowerShell5,
                    "-ExecutionPolicy Bypass -NoLogo -NoProfile -Command \"& {python.exe "
                        + "-m pip install parse_pip_search; if($error.count -ne 0){pause}}\"",
                    "python -m pip install parse_pip_search",
                    async () =>
                    {
                        bool found = (await CoreTools.WhichAsync("parse_pip_search.exe")).Item1;
                        if (found) return true;
                        else if (Status.ExecutablePath.Contains("WindowsApps\\python.exe"))
                        {
                            Logger.Warn("parse_pip_search could was not found but the user will not be prompted to install it.");
                            Logger.Warn("NOTE: Microsoft Store python is not fully supported on UniGetUI");
                            return true;
                        }
                        else return false;
                    }
                )
            ];*/

            Capabilities = new ManagerCapabilities
            {
                CanReinstallOnUpdate = true,
                CanRunAsAdmin = true,
                SupportsCustomVersions = true,
                SupportsCustomScopes = true,
                // Installed and update rows are all labelled machine; pip list does not say where a package lives
                ReportsReliableInstalledScope = false,
                CanDownloadInstaller = true,
                SupportsPreRelease = true,
                SerializesOperations = true,
                CanListDependencies = true,
                SupportsProxy = ProxySupport.Yes,
                SupportsProxyAuth = true,
                KnowsPackageReleaseDate = PackageReleaseDateSupport.Yes,
            };

            Properties = new ManagerProperties
            {
                Id = "pip",
                Name = "Pip",
                SetupGuide = "PACKAGE_MANAGERS.md#pip",
                InstallCommands = new(Windows: "winget install --exact --id Python.Python.3.14", MacOS: "brew install python"),
                Description = CoreTools.Translate(
                    "Python's library manager. Full of python libraries and other python-related utilities<br>Contains: <b>Python libraries and related utilities</b>"
                ),
                IconId = IconType.Python,
                ColorIconId = "pip_color",
                ExecutableFriendlyName = "pip",
                InstallVerb = "install",
                UninstallVerb = "uninstall",
                UpdateVerb = "install --upgrade",
                DefaultSource = new ManagerSource(this, "pip", new Uri("https://pypi.org/")),
                KnownSources = [new ManagerSource(this, "pip", new Uri("https://pypi.org/"))],
            };

            DetailsHelper = new PipPkgDetailsHelper(this);
            OperationHelper = new PipPkgOperationHelper(this);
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

            return $"--proxy {proxyUri.Scheme}://{Uri.EscapeDataString(creds.UserName)}:{Uri.EscapeDataString(creds.Password)}"
                + $"@{proxyUri.AbsoluteUri.Replace($"{proxyUri.Scheme}://", "")}";
        }

        private static readonly ConcurrentDictionary<
            (string Interpreter, string PackageId),
            CachedResolution
        > _latestVersionCache = new();

        private readonly record struct CachedResolution(string ETag, string? Version);

        internal readonly record struct VersionResolution(
            string? Version,
            bool Failed,
            string? Error = null
        );

        internal static string DescribeFailure(Exception e)
        {
            List<string> parts = [];
            for (Exception? current = e; current is not null; current = current.InnerException)
                parts.Add($"{current.GetType().Name}: {current.Message}");

            return string.Join(" ---> ", parts);
        }

        internal string? GetPythonExecutablePath() =>
            Status.Found
            && !string.IsNullOrWhiteSpace(Status.ExecutablePath)
            && Status.ExecutableCallArgs.Contains("-m pip", StringComparison.Ordinal)
                ? Status.ExecutablePath
                : null;

        protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
        {
            INativeTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.FindPackages);
            try
            {
                string[] names = PyPIIndexClient.GetProjectNames(
                    logger,
                    GetConfiguredIndexUrl(),
                    out string servedIndexUrl,
                    GetPythonExecutablePath()
                );
                string[] matches = PyPIIndexClient.SelectSearchMatches(query, names);

                logger.Log($"Matched {matches.Length} packages for query '{query}'");

                RecordSearchResultIndex(matches, servedIndexUrl);

                Dictionary<string, string?> latestVersions =
                    servedIndexUrl == PyPIIndexClient.DefaultIndexUrl
                        ? PyPIProjectClient.FetchLatestVersions(matches)
                        : [];

                List<Package> packages = [];
                for (int i = 0; i < matches.Length; i++)
                {
                    string version = latestVersions.GetValueOrDefault(matches[i]) ?? "latest";
                    packages.Add(new Package(
                        CoreTools.FormatAsName(matches[i]),
                        matches[i],
                        version,
                        DefaultSource,
                        this,
                        new(PackageScope.Global)
                    ));
                }

                logger.Close(0);
                return packages;
            }
            catch (Exception e)
            {
                logger.Error(e);
                logger.Close(1);
                throw;
            }
        }
        private readonly ConcurrentDictionary<string, byte> _customIndexSearchResults = new(
            StringComparer.OrdinalIgnoreCase
        );

        internal void RecordSearchResultIndex(IEnumerable<string> packageIds, string servedIndexUrl)
        {
            bool custom = servedIndexUrl != PyPIIndexClient.DefaultIndexUrl;
            foreach (string id in packageIds)
            {
                if (custom)
                    _customIndexSearchResults[id] = 0;
                else
                    _customIndexSearchResults.TryRemove(id, out _);
            }
        }

        internal bool CameFromCustomIndex(string packageId) =>
            _customIndexSearchResults.ContainsKey(packageId);

        private readonly object _indexUpdateCheckLock = new();
        private bool _indexUpdateCheckProbed;
        private bool _indexUpdateCheckSupported;
        private PythonVersion _interpreterVersion;

        [GeneratedRegex(
            @"\(python (?<version>[0-9]+(?:\.[0-9]+)*)\)",
            RegexOptions.CultureInvariant
        )]
        private static partial Regex InterpreterVersionPattern();

        [GeneratedRegex(@"[-_.]+", RegexOptions.CultureInvariant)]
        private static partial Regex ProjectNameSeparatorPattern();

        protected override void _performPreInitializationSteps()
        {
            lock (_indexUpdateCheckLock)
            {
                _indexUpdateCheckProbed = false;
                _indexUpdateCheckSupported = false;
                _interpreterVersion = default;
            }

            lock (_pipConfigurationLock)
            {
                _pipConfiguration = null;
            }
        }

        private bool TryGetIndexUpdateCheckInterpreter(out PythonVersion interpreter)
        {
            lock (_indexUpdateCheckLock)
            {
                if (!_indexUpdateCheckProbed)
                {
                    _indexUpdateCheckProbed = true;
                    _indexUpdateCheckSupported = ProbeIndexUpdateCheckSupport(
                        out _interpreterVersion
                    );
                }

                interpreter = _interpreterVersion;
                return _indexUpdateCheckSupported
                    && !Settings.Get(Settings.K.DisablePipHttpUpdateCheck);
            }
        }

        private bool ProbeIndexUpdateCheckSupport(out PythonVersion interpreter)
        {
            interpreter = default;

            if (HasCustomIndexConfigured())
            {
                Logger.Info(
                    "Pip: a custom package index is configured, available updates will keep "
                        + "being listed through the pip CLI"
                );
                return false;
            }

            string? detected = DetectInterpreterVersion();
            if (detected is null || !PythonVersion.TryParse(detected, out interpreter))
            {
                Logger.Warn(
                    "Pip: the Python version could not be determined, available updates will "
                        + "keep being listed through the pip CLI"
                );
                return false;
            }

            Logger.Info($"Pip: listing available updates against {DefaultSource.Url} over HTTP");
            return true;
        }

        private static readonly string[] IndexEnvironmentVariables =
        [
            "PIP_INDEX_URL",
            "PIP_EXTRA_INDEX_URL",
            "PIP_NO_INDEX",
            "PIP_FIND_LINKS",
        ];

        private static readonly string[] IndexConfigurationKeys =
        [
            "index-url",
            "extra-index-url",
            "no-index",
            "find-links",
        ];

        internal static bool IsIndexConfigurationLine(string line)
        {
            int separator = line.IndexOf('=');
            if (separator < 0)
                return false;

            string key = line[..separator].Trim();
            int lastDot = key.LastIndexOf('.');
            string name = lastDot >= 0 ? key[(lastDot + 1)..] : key;

            return IndexConfigurationKeys.Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        private bool HasCustomIndexConfigured()
        {
            foreach (string variable in IndexEnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                    return true;
            }

            return ReadPipConfiguration().Any(IsIndexConfigurationLine);
        }

        private readonly object _pipConfigurationLock = new();
        private IReadOnlyList<string>? _pipConfiguration;

        private IReadOnlyList<string> ReadPipConfiguration()
        {
            lock (_pipConfigurationLock)
            {
                if (_pipConfiguration is not null)
                    return _pipConfiguration;

                try
                {
                    _pipConfiguration = RunPipCommand(
                        " config list",
                        LoggableTaskType.OtherTask,
                        RedactUrlCredentials
                    );
                }
                catch (Exception e)
                {
                    Logger.Warn($"Pip: the pip configuration could not be read ({e.Message})");
                    _pipConfiguration = [];
                }

                return _pipConfiguration;
            }
        }

        internal string? GetConfiguredIndexUrl()
        {
            string? environmentValue = Environment.GetEnvironmentVariable("PIP_INDEX_URL");
            return string.IsNullOrWhiteSpace(environmentValue)
                ? ResolveConfiguredIndexUrl(null, ReadPipConfiguration())
                : environmentValue.Trim();
        }

        internal static string? ResolveConfiguredIndexUrl(
            string? environmentValue,
            IEnumerable<string> configurationLines
        )
        {
            if (!string.IsNullOrWhiteSpace(environmentValue))
                return environmentValue.Trim();

            string? globalValue = null;
            foreach (string line in configurationLines)
            {
                int separator = line.IndexOf('=');
                if (separator < 0)
                    continue;

                string key = line[..separator].Trim();
                string value = line[(separator + 1)..].Trim();
                if (value.Length >= 2 && (value[0] is '\'' or '"') && value[^1] == value[0])
                    value = value[1..^1];
                if (value.Length == 0)
                    continue;

                if (key.Equals("install.index-url", StringComparison.OrdinalIgnoreCase))
                    return value;
                if (key.Equals("global.index-url", StringComparison.OrdinalIgnoreCase))
                    globalValue = value;
            }

            return globalValue;
        }

        private string? DetectInterpreterVersion()
        {
            if (Status.ExecutableCallArgs.Contains("-m pip", StringComparison.Ordinal))
            {
                try
                {
                    using Process p = new()
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = Status.ExecutablePath,
                            Arguments =
                                "-c \"import sys; print('%d.%d.%d' % sys.version_info[:3])\"",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            StandardOutputEncoding = System.Text.Encoding.UTF8,
                        },
                    };

                    p.Start();
                    RegisterListingProcess(p);
                    string output = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit();

                    if (p.ExitCode is 0 && output.Length > 0)
                        return output;
                }
                catch (Exception e)
                {
                    Logger.Warn($"Pip: the Python version could not be queried ({e.Message})");
                }
            }

            return ParseInterpreterVersion(Status.Version);
        }

        [GeneratedRegex(
            @"^pip \S+ from (?<path>.+?)[\\/]pip[\\/]? \(python ",
            RegexOptions.CultureInvariant
        )]
        private static partial Regex SitePackagesPattern();

        internal static string? ParseSitePackagesDirectory(string? pipVersionOutput)
        {
            if (pipVersionOutput is null)
                return null;

            Match match = SitePackagesPattern().Match(pipVersionOutput.Trim());
            return match.Success ? match.Groups["path"].Value : null;
        }

        internal static string ResolveInstallLocation(
            string? pipVersionOutput,
            string executablePath,
            string packageId,
            Func<string, bool> directoryExists
        )
        {
            string sitePackages =
                ParseSitePackagesDirectory(pipVersionOutput)
                ?? Path.Join(Path.GetDirectoryName(executablePath), "Lib", "site-packages");

            foreach (string name in new[] { packageId, packageId.Replace('-', '_') })
            {
                string candidate = Path.Join(sitePackages, name);
                if (directoryExists(candidate))
                    return candidate;
            }

            return sitePackages;
        }

        internal static string? ParseInterpreterVersion(string? pipVersionOutput)
        {
            if (pipVersionOutput is null)
                return null;

            Match match = InterpreterVersionPattern().Match(pipVersionOutput);
            return match.Success ? match.Groups["version"].Value : null;
        }

        private static readonly SemaphoreSlim _updateFetchSemaphore = new(6, 6);
        internal static readonly TimeSpan UpdateResolutionBudget = TimeSpan.FromSeconds(45);

        // A per-request cap below the listing's own budget can never help:
        // the budget token already bounds the whole listing, while a tighter
        // client timeout kills individual lookups that pypi.org answers
        // slowly but correctly, leaving the budget unused.
        internal static TimeSpan UpdateRequestTimeout => UpdateResolutionBudget;

        internal static async Task<VersionResolution> ResolveLatestVersionAsync(
            HttpClient client,
            string packageId,
            PythonVersion interpreter,
            CancellationToken token
        )
        {
            bool acquired = false;
            try
            {
                await _updateFetchSemaphore.WaitAsync(token).ConfigureAwait(false);
                acquired = true;

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"https://pypi.org/simple/{NormalizeProjectNameForUrl(packageId)}/"
                );
                request.Headers.Accept.ParseAdd("application/vnd.pypi.simple.v1+json");

                var cacheKey = (interpreter.Original, packageId);
                bool wasCached = _latestVersionCache.TryGetValue(
                    cacheKey,
                    out CachedResolution cached
                );
                if (wasCached)
                    request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);

                using HttpResponseMessage response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (wasCached && response.StatusCode is HttpStatusCode.NotModified)
                    return new VersionResolution(cached.Version, false);

                if (response.StatusCode is HttpStatusCode.NotFound)
                    return new VersionResolution(null, false);

                response.EnsureSuccessStatusCode();

                string? resolved;
                using (
                    Stream stream = await response
                        .Content.ReadAsStreamAsync(token)
                        .ConfigureAwait(false)
                )
                using (
                    JsonDocument document = await JsonDocument
                        .ParseAsync(stream, cancellationToken: token)
                        .ConfigureAwait(false)
                )
                {
                    resolved = ResolveLatestCompatibleVersion(
                        packageId,
                        document.RootElement,
                        interpreter
                    );
                }

                if (response.Headers.ETag?.Tag is string etag)
                    _latestVersionCache[cacheKey] = new CachedResolution(etag, resolved);

                return new VersionResolution(resolved, false);
            }
            catch (Exception e)
            {
                Logger.Debug(
                    $"Pip: the latest version of {packageId} could not be resolved: {e.Message}"
                );

                string reason = token.IsCancellationRequested
                    ? $"the update check ran out of time before this lookup finished: {DescribeFailure(e)}"
                    : DescribeFailure(e);

                if (
                    _latestVersionCache.TryGetValue(
                        (interpreter.Original, packageId),
                        out CachedResolution known
                    )
                )
                {
                    // The stale version is still a complete answer for this
                    // listing — the caller keeps the last known one by design.
                    // Report a failure only when nothing usable comes back,
                    // or a fully served listing still lands in the health
                    // record and turns the manager card red.
                    return new VersionResolution(known.Version, false, reason);
                }

                PackageListingScope.ReportIncomplete(e);
                return new VersionResolution(null, true, reason);
            }
            finally
            {
                if (acquired)
                    _updateFetchSemaphore.Release();
            }
        }

        internal static string NormalizeProjectNameForUrl(string name) =>
            Uri.EscapeDataString(
                ProjectNameSeparatorPattern().Replace(name, "-").ToLowerInvariant()
            );

        internal static string NormalizeForFileMatch(string value)
        {
            StringBuilder builder = new(value.Length);
            bool lastWasSeparator = false;

            foreach (char character in value)
            {
                if (character is '-' or '_' or '.')
                {
                    if (!lastWasSeparator)
                        builder.Append('_');
                    lastWasSeparator = true;
                    continue;
                }

                builder.Append(char.ToLowerInvariant(character));
                lastWasSeparator = false;
            }

            return builder.ToString();
        }

        internal static bool IsInterpreterAllowed(string? requiresPython, PythonVersion interpreter)
        {
            if (string.IsNullOrWhiteSpace(requiresPython))
                return true;

            if (!PythonVersionSpecifier.TryParse(requiresPython, out PythonVersionSpecifier spec))
                return false;

            return spec.IsSatisfiedBy(interpreter);
        }

        private static bool IsYanked(JsonElement file) =>
            file.TryGetProperty("yanked", out JsonElement yanked)
            && yanked.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.String => !string.IsNullOrEmpty(yanked.GetString()),
                _ => false,
            };

        private static string? ReadString(JsonElement owner, string property) =>
            owner.TryGetProperty(property, out JsonElement value)
            && value.ValueKind is JsonValueKind.String
                ? value.GetString()
                : null;

        internal static string? ResolveLatestCompatibleVersion(
            string projectName,
            string json,
            PythonVersion interpreter
        )
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return ResolveLatestCompatibleVersion(projectName, document.RootElement, interpreter);
        }

        private static string? ResolveLatestCompatibleVersion(
            string projectName,
            JsonElement root,
            PythonVersion interpreter
        )
        {
            if (
                root.ValueKind is not JsonValueKind.Object
                || !root.TryGetProperty("files", out JsonElement files)
                || files.ValueKind is not JsonValueKind.Array
            )
                throw new InvalidDataException(
                    "The package index response does not contain a file list"
                );

            if (
                !root.TryGetProperty("versions", out JsonElement versions)
                || versions.ValueKind is not JsonValueKind.Array
            )
                throw new InvalidDataException(
                    "The package index response does not contain a version list"
                );

            List<(PythonVersion Parsed, string Raw)> candidates = [];
            foreach (JsonElement node in versions.EnumerateArray())
            {
                if (node.ValueKind is not JsonValueKind.String)
                    continue;

                string raw = node.GetString()!;
                if (!PythonVersion.TryParse(raw, out PythonVersion parsed) || parsed.IsPreRelease)
                    continue;

                candidates.Add((parsed, raw));
            }

            candidates.Sort((a, b) => b.Parsed.CompareTo(a.Parsed));

            List<(string Normalized, JsonElement File)> normalizedFiles = [];
            foreach (JsonElement file in files.EnumerateArray())
            {
                if (file.ValueKind is not JsonValueKind.Object)
                    continue;

                if (ReadString(file, "filename") is not string filename)
                    continue;

                normalizedFiles.Add((NormalizeForFileMatch(filename), file));
            }

            string normalizedName = NormalizeForFileMatch(projectName);
            foreach ((PythonVersion _, string raw) in candidates)
            {
                string prefix = $"{normalizedName}_{NormalizeForFileMatch(raw)}";
                foreach ((string normalizedFile, JsonElement file) in normalizedFiles)
                {
                    if (!normalizedFile.StartsWith(prefix, StringComparison.Ordinal))
                        continue;

                    if (
                        normalizedFile.Length > prefix.Length
                        && normalizedFile[prefix.Length] is not '_'
                    )
                        continue;

                    if (IsYanked(file))
                        continue;

                    if (!IsInterpreterAllowed(ReadString(file, "requires-python"), interpreter))
                        continue;

                    return raw;
                }
            }

            return null;
        }

        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
        {
            if (TryGetIndexUpdateCheckInterpreter(out PythonVersion interpreter))
                return GetAvailableUpdatesFromIndex(interpreter);

            return GetAvailableUpdatesFromCli();
        }

        private IReadOnlyList<Package> GetAvailableUpdatesFromCli()
        {
            return ParseAvailableUpdates(
                RunPipCommand(" list --outdated " + GetListingFormatArgument() + GetProxyArgument(), LoggableTaskType.ListUpdates),
                DefaultSource,
                this
            );
        }

        private IReadOnlyList<Package> GetAvailableUpdatesFromIndex(PythonVersion interpreter)
        {
            INativeTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.ListUpdates);
            try
            {
                IReadOnlyList<Package> installed = ParseInstalledPackages(
                    RunPipCommand(" list " + GetListingFormatArgument() + GetProxyArgument(), LoggableTaskType.ListInstalledPackages),
                    DefaultSource,
                    this
                );

                logger.Log(
                    $"Resolving the newest version compatible with Python {interpreter.Original} "
                        + $"for {installed.Count} installed packages"
                );

                using HttpClient client = new(CoreTools.GenericHttpClientParameters)
                {
                    Timeout = UpdateRequestTimeout,
                };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);

                using CancellationTokenSource budget = new(UpdateResolutionBudget);

                var resolutions = installed
                    .Select(package =>
                        ResolveLatestVersionAsync(
                            client,
                            package.Id,
                            interpreter,
                            budget.Token
                        )
                    )
                    .ToArray();
                Task.WhenAll(resolutions).GetAwaiter().GetResult();

                int failures = 0;
                string? firstFailure = null;
                List<Package> packages = [];
                for (int i = 0; i < installed.Count; i++)
                {
                    VersionResolution resolution = resolutions[i].Result;
                    if (resolution.Failed)
                    {
                        failures++;
                        firstFailure ??= $"{installed[i].Id}: {resolution.Error}";
                        logger.Error(
                            $"The latest version of {installed[i].Id} could not be resolved: "
                                + resolution.Error
                        );
                        continue;
                    }

                    if (resolution.Error is not null)
                        logger.Log(
                            $"The latest version of {installed[i].Id} could not be refreshed, "
                                + $"keeping the last known one: {resolution.Error}"
                        );

                    if (resolution.Version is null)
                        continue;

                    if (CompareVersions(installed[i].VersionString, resolution.Version) is null or >= 0)
                        continue;

                    packages.Add(
                        new Package(
                            installed[i].Name,
                            installed[i].Id,
                            installed[i].VersionString,
                            resolution.Version,
                            DefaultSource,
                            this,
                            new(PackageScope.Global)
                        )
                    );
                }

                if (failures > 0)
                    PackageListingScope.ReportIncomplete(new HttpRequestException(
                        $"{failures} of {installed.Count} version lookups against "
                            + $"{DefaultSource.Url} failed, the update list would be incomplete. "
                            + $"First failure: {firstFailure}"
                    ));

                logger.Log($"Found {packages.Count} updates, {failures} lookups failed");
                logger.Close(0);
                return packages;
            }
            catch (Exception e)
            {
                logger.Error(e);
                logger.Close(1);
                throw;
            }
        }

        protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
        {
            return ParseInstalledPackages(
                RunPipCommand(" list -v " + GetListingFormatArgument() + GetProxyArgument(), LoggableTaskType.ListInstalledPackages),
                DefaultSource,
                this
            );
        }

        private static string GetListingFormatArgument() =>
            PackageListingScope.IsListingOnly ? "--format=columns " : "";

        [GeneratedRegex(@"(?<=://)[^/?#\r\n]*@", RegexOptions.CultureInvariant)]
        private static partial Regex UrlCredentialsPattern();

        internal static string RedactUrlCredentials(string text) =>
            UrlCredentialsPattern().Replace(text, "****@");

        private IReadOnlyList<string> RunPipCommand(
            string arguments,
            LoggableTaskType taskType,
            Func<string, string>? redactLog = null
        )
        {
            redactLog ??= static text => text;
            using Process p = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments = Status.ExecutableCallArgs + arguments,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                },
            };

            IProcessTaskLogger logger = TaskLogger.CreateNew(taskType, p);
            // Redirected Python output otherwise uses the ANSI code page, which garbles non-ASCII
            // paths, and background pip calls must keep keyring plugins strictly non-interactive.
            PyPIKeyringClient.ApplyNonInteractiveEnvironment(p.StartInfo.Environment);

            p.Start();
            p.StandardInput.Close();
            RegisterListingProcess(p);

            Task<string> stdErrTask = p.StandardError.ReadToEndAsync();
            string? line;
            List<string> outputLines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(redactLog(line));
                outputLines.Add(line);
            }

            string error = redactLog(stdErrTask.GetAwaiter().GetResult());
            logger.AddToStdErr(error);
            p.WaitForExit();
            logger.Close(p.ExitCode);

            if (p.ExitCode != 0)
            {
                var failure = new InvalidOperationException(
                    $"{Name} exited with code {p.ExitCode} while listing packages: {error.Trim()}"
                );
                Logger.Warn(failure.Message);
                PackageListingScope.ReportIncomplete(failure);
            }

            return outputLines;
        }

        internal static IReadOnlyList<Package> ParseAvailableUpdates(
            IEnumerable<string> outputLines,
            IManagerSource source,
            Pip manager
        )
        {
            return ParsePackages(outputLines, source, manager, expectAvailableVersion: true);
        }

        internal static IReadOnlyList<Package> ParseInstalledPackages(
            IEnumerable<string> outputLines,
            IManagerSource source,
            Pip manager
        )
        {
            return ParsePackages(outputLines, source, manager, expectAvailableVersion: false);
        }

        private static IReadOnlyList<Package> ParsePackages(
            IEnumerable<string> outputLines,
            IManagerSource source,
            Pip manager,
            bool expectAvailableVersion
        )
        {
            bool dashesPassed = false;
            bool headerPassed = false;
            bool hasContent = false;
            string? header = null;
            (int Start, int End)? locationColumn = null;
            string? malformedRow = null;
            List<Package> packages = [];
            int requiredElements = expectAvailableVersion ? 3 : 2;

            foreach (string line in outputLines)
            {
                string[] elements = Regex
                    .Replace(line.Trim(), " {2,}", " ")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (elements.Length == 0 || FALSE_PACKAGE_IDS.Contains(elements[0]))
                {
                    if (elements.Length > 0 && elements[0] == "Package")
                    {
                        hasContent = true;
                        headerPassed = elements.Length >= 2 && elements[1] == "Version"
                            && (!expectAvailableVersion || (elements.Length >= 3 && elements[2] == "Latest"));
                        // `pip list -v` adds each package's site-packages folder in a Location column.
                        header = expectAvailableVersion ? null : line;
                    }
                    continue;
                }

                hasContent = true;
                if (!dashesPassed)
                {
                    if (elements.Length >= requiredElements && elements.All(element => element.All(character => character == '-')))
                    {
                        dashesPassed = true;
                        locationColumn = header is null ? null : FindColumn(header, line, "Location");
                    }
                    continue;
                }

                if (elements.Length < requiredElements)
                {
                    malformedRow ??= line;
                    continue;
                }

                if (
                    FALSE_PACKAGE_VERSIONS.Contains(elements[1])
                )
                {
                    malformedRow ??= line;
                    continue;
                }

                packages.Add(
                    expectAvailableVersion
                        ? new Package(
                            CoreTools.FormatAsName(elements[0]),
                            elements[0],
                            elements[1],
                            elements[2],
                            source,
                            manager,
                            new(PackageScope.Global)
                        )
                        : new Package(
                            CoreTools.FormatAsName(elements[0]),
                            elements[0],
                            elements[1],
                            source,
                            manager,
                            new(PackageScope.Global)
                        )
                        {
                            InstallLocation = locationColumn is { } column
                                ? IPackage.NormalizeInstallLocation(SliceByCodePoints(line, column.Start, column.End))
                                : null,
                        }
                );
            }

            if ((hasContent && (!headerPassed || !dashesPassed)) || malformedRow is not null)
                PackageListingScope.ReportIncomplete(new InvalidDataException(
                    malformedRow is not null
                        ? $"Pip returned a malformed package row: {malformedRow}"
                        : "Pip did not return the expected package table header."
                ));

            return packages;
        }

        // pip pads its table by Python string length, which counts code points, not UTF-16 units.
        private static string SliceByCodePoints(string line, int start, int end)
        {
            var text = new System.Text.StringBuilder();
            int index = 0;
            foreach (System.Text.Rune rune in line.EnumerateRunes())
            {
                if (index >= end)
                    break;
                if (index >= start)
                    text.Append(rune.ToString());
                index++;
            }

            return text.ToString();
        }

        // The span of the dashes under the column whose header is exactly the given title.
        private static (int Start, int End)? FindColumn(string header, string dashes, string title)
        {
            int start = -1;
            for (int i = 0; i <= dashes.Length; i++)
            {
                bool dash = i < dashes.Length && dashes[i] == '-';
                if (dash && start < 0)
                {
                    start = i;
                }
                else if (!dash && start >= 0)
                {
                    if (header.Length >= start + title.Length
                        && string.CompareOrdinal(header, start, title, 0, title.Length) == 0
                        && (header.Length == start + title.Length || header[start + title.Length] == ' '))
                        return (start, i);
                    start = -1;
                }
            }

            return null;
        }

        public override IReadOnlyList<string> FindCandidateExecutableFiles()
        {
            IEnumerable<string> foundPaths = OperatingSystem.IsWindows()
                ? CoreTools.WhichMultiple("python")
                : CoreTools.WhichMultiple("python3").Concat(CoreTools.WhichMultiple("python"));

            IReadOnlyList<string> installed = OperatingSystem.IsWindows()
                ? FindInstalledPythons(GetPythonInstallRoots())
                : [];

            IReadOnlyList<PythonCandidate> ranked = RankCandidates(foundPaths, installed);
            _lastCandidates = ranked;
            return ranked.Select(candidate => candidate.Path).ToList();
        }

        internal readonly record struct PythonCandidate(
            string Path,
            PythonEnvironmentKind Kind,
            bool Managed
        );

        private IReadOnlyList<PythonCandidate> _lastCandidates = [];
        private readonly HashSet<string> _reportedUnmanaged = [];

        private static string[] GetPythonInstallRoots()
        {
            string localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData
            );
            return
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                localAppData.Length > 0 ? Path.Join(localAppData, "Programs", "Python") : "",
                localAppData.Length > 0 ? Path.Join(localAppData, "Python") : "",
            ];
        }

        [GeneratedRegex(
            @"^(?:Python|pythoncore-)(?<major>[0-9])\.?(?<minor>[0-9]{1,3})(?:[^0-9]|$)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase
        )]
        private static partial Regex PythonInstallDirectoryPattern();

        internal static IReadOnlyList<string> FindInstalledPythons(IEnumerable<string> roots)
        {
            List<(Version Version, string Path)> found = [];
            foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Path.IsPathRooted(root) || !Directory.Exists(root))
                    continue;

                try
                {
                    foreach (string directory in Directory.EnumerateDirectories(root))
                    {
                        Match match = PythonInstallDirectoryPattern().Match(Path.GetFileName(directory));
                        string executable = Path.Join(directory, "python.exe");
                        if (!match.Success || !File.Exists(executable))
                            continue;

                        found.Add((
                            new Version(
                                int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture),
                                int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture)
                            ),
                            executable
                        ));
                    }
                }
                catch (Exception e)
                {
                    Logger.Debug($"Pip: {root} could not be searched for Python installs ({e.Message})");
                }
            }

            return found.OrderByDescending(f => f.Version).Select(f => f.Path).ToList();
        }

        internal static IReadOnlyList<string> OrderCandidates(
            IEnumerable<string> onPath,
            IEnumerable<string> installed
        ) => RankCandidates(onPath, installed).Select(candidate => candidate.Path).ToList();

        internal static IReadOnlyList<PythonCandidate> RankCandidates(
            IEnumerable<string> onPath,
            IEnumerable<string> installed
        ) =>
            onPath
                .Concat(installed)
                .DistinctBy(GetCandidateIdentity, StringComparer.Ordinal)
                .Select(path =>
                {
                    PythonEnvironmentKind kind = ClassifyEnvironment(path);
                    return new PythonCandidate(path, kind, IsEnvironmentManaged(path, kind));
                })
                .OrderBy(GetCandidateRank)
                .ToList();

        private static string GetCandidateIdentity(string path) =>
            GetEnvironmentKey(path)
            ?? (OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path);

        private static int GetCandidateRank(PythonCandidate candidate)
        {
            if (!candidate.Managed)
                return 2;

            return candidate.Kind is PythonEnvironmentKind.StoreAlias
                && IsStoreInstallerStub(candidate.Path)
                ? 1
                : 0;
        }

        internal static bool IsAppExecutionAlias(string path) =>
            OperatingSystem.IsWindows()
            && string.Equals(
                Path.GetFileName(Path.GetDirectoryName(path)),
                "WindowsApps",
                StringComparison.OrdinalIgnoreCase
            );

        internal static bool IsStoreInstallerStub(string aliasPath)
        {
            try
            {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(aliasPath));
                return directory is not null
                    && !Directory
                        .EnumerateDirectories(directory, "PythonSoftwareFoundation.*")
                        .Any();
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static PythonEnvironmentKind ClassifyEnvironment(string executablePath)
        {
            string? directory;
            try
            {
                directory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
            }
            catch (Exception)
            {
                return PythonEnvironmentKind.Unknown;
            }

            if (directory is null)
                return PythonEnvironmentKind.Unknown;

            string? parent = Path.GetDirectoryName(directory);
            if (
                File.Exists(Path.Join(directory, "pyvenv.cfg"))
                || (parent is not null && File.Exists(Path.Join(parent, "pyvenv.cfg")))
            )
                return PythonEnvironmentKind.VirtualEnvironment;

            if (
                IsCondaNamedEnvironment(directory)
                || (parent is not null && IsCondaNamedEnvironment(parent))
            )
                return PythonEnvironmentKind.CondaEnvironment;

            if (IsAppExecutionAlias(executablePath))
                return PythonEnvironmentKind.StoreAlias;

            try
            {
                if (Directory.EnumerateFiles(directory, "python*._pth").Any())
                    return PythonEnvironmentKind.Embedded;
            }
            catch (Exception)
            {
                return PythonEnvironmentKind.Unknown;
            }

            return PythonEnvironmentKind.System;
        }

        private static bool IsCondaNamedEnvironment(string directory) =>
            Directory.Exists(Path.Join(directory, "conda-meta"))
            && string.Equals(
                Path.GetFileName(Path.GetDirectoryName(directory)),
                "envs",
                StringComparison.OrdinalIgnoreCase
            );

        public static bool IsManagedByDefault(PythonEnvironmentKind kind) =>
            kind is PythonEnvironmentKind.System or PythonEnvironmentKind.StoreAlias;

        public static bool CanOptInEnvironments() =>
            SecureSettings.Get(SecureSettings.K.AllowCustomManagerPaths);

        private static string? GetEnvironmentKey(string executablePath)
        {
            try
            {
                string directory =
                    Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? executablePath;
                return OperatingSystem.IsWindows() ? directory.ToLowerInvariant() : directory;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static bool IsSameEnvironment(string executableA, string executableB) =>
            GetEnvironmentKey(executableA) is { } keyA
            && GetEnvironmentKey(executableB) is { } keyB
            && keyA == keyB;

        public static bool? GetEnvironmentChoice(string executablePath)
        {
            if (GetEnvironmentKey(executablePath) is not { } key)
                return null;

            return Settings.GetDictionaryItem<string, string>(Settings.K.PipEnvironmentOverrides, key) switch
            {
                "managed" when CanOptInEnvironments() => true,
                "ignored" => false,
                _ => null,
            };
        }

        public static bool IsEnvironmentManaged(string executablePath) =>
            IsEnvironmentManaged(executablePath, ClassifyEnvironment(executablePath));

        public static bool IsEnvironmentManaged(string executablePath, PythonEnvironmentKind kind) =>
            GetEnvironmentChoice(executablePath) ?? IsManagedByDefault(kind);

        public static void SetEnvironmentManaged(string executablePath, bool managed)
        {
            if (GetEnvironmentKey(executablePath) is not { } key)
                return;

            if (!managed)
                Settings.SetDictionaryItem(Settings.K.PipEnvironmentOverrides, key, "ignored");
            else if (IsManagedByDefault(ClassifyEnvironment(executablePath)))
                Settings.RemoveDictionaryKey<string, string>(Settings.K.PipEnvironmentOverrides, key);
            else if (CanOptInEnvironments())
                Settings.SetDictionaryItem(Settings.K.PipEnvironmentOverrides, key, "managed");
        }

        protected override bool CanSelectAutomatically(string candidate)
        {
            foreach (PythonCandidate known in _lastCandidates)
            {
                if (known.Path == candidate)
                    return known.Managed;
            }

            return IsEnvironmentManaged(candidate);
        }

        protected override bool CanUseSelectedExecutable(string path) =>
            GetEnvironmentChoice(path) is not false;

        public bool IsChosenExecutable(string path) =>
            GetUserSelectedExecutablePath() is { } selected
            && IsSameEnvironment(selected, path)
            && CanUseSelectedExecutable(selected);

        protected override void _loadManagerExecutableFile(
            out bool found,
            out string path,
            out string callArguments
        )
        {
            var (pythonFound, python) = GetExecutableFile();

            if (!pythonFound)
            {
                foreach (PythonCandidate skipped in _lastCandidates)
                {
                    bool firstReport;
                    lock (_reportedUnmanaged)
                        firstReport = _reportedUnmanaged.Add(skipped.Path);

                    if (firstReport)
                        Logger.Warn(
                            $"Pip: {skipped.Path} ({skipped.Kind}) is not managed, "
                                + "allow it in the Pip settings to manage it"
                        );
                }
            }

            found = pythonFound;
            path = pythonFound ? python : "";
            callArguments = "-m pip ";
        }

        protected override IReadOnlyList<string> ListVersionsForUpdateSelection(IPackage update, bool includePreReleases) =>
            includePreReleases && DetailsHelper is PipPkgDetailsHelper pip
                ? pip.GetVersionsIncludingPreReleases(update)
                : base.ListVersionsForUpdateSelection(update, includePreReleases);

        public override int? CompareVersions(string versionA, string versionB)
        {
            if (
                PythonVersion.TryParse(versionA, out PythonVersion parsedA)
                && PythonVersion.TryParse(versionB, out PythonVersion parsedB)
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
                    Arguments = Status.ExecutableCallArgs + "--version " + GetProxyArgument(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                },
            };
            process.Start();
            version = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();

            if (process.ExitCode is 9009)
            {
                throw new InvalidOperationException(
                    "Microsoft Store python alias is not a valid python install"
                );
            }
        }

        protected override void _performExtraLoadingSteps()
        {
            Environment.SetEnvironmentVariable(
                "PIP_REQUIRE_VIRTUALENV",
                "false",
                EnvironmentVariableTarget.Process
            );

            Environment.SetEnvironmentVariable(
                "PIP_DISABLE_PIP_VERSION_CHECK",
                "1",
                EnvironmentVariableTarget.Process
            );

            _ = PyPIIndexClient.PreWarmIndexAsync(
                GetConfiguredIndexUrl,
                GetPythonExecutablePath
            );
        }
    }
}
