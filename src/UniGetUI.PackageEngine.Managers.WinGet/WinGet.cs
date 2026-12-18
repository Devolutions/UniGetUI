using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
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
using UniGetUI.PackageEngine.PackageClasses;
using WindowsPackageManager.Interop;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.WingetManager
{
    public class WinGet : PackageManager
    {
        // Add/Remove-programs identifiers legitimately contain spaces, for example
        // "ARP\Machine\X86\Microsoft Copilot"; GetIdNamePiece quotes them.
        public override bool IdentifiersAreQuotedOnCommandLine => true;

        public override bool ExpectsInstalledPackages => true;

        private readonly PublishedListing _installedRows = new();
        private readonly PublishedListing _updateRows = new();

        /// <summary>
        /// The installed rows of the latest listing, for the Microsoft Store manager to compare its
        /// own with, waiting up to
        /// <paramref name="wait"/> while one is running; null when there is none, it failed, or it
        /// takes longer.
        /// </summary>
        public IReadOnlyList<IPackage>? PeekInstalledRows(TimeSpan wait) => _installedRows.Peek(wait);

        /// <summary>The update rows of the latest listing, under the same terms as <see cref="PeekInstalledRows"/>.</summary>
        public IReadOnlyList<IPackage>? PeekUpdateRows(TimeSpan wait) => _updateRows.Peek(wait);

        /// <summary>
        /// The Microsoft Store Product ID an uncorrelated <c>MSIX\...</c> identifier resolves to, or
        /// null to keep the local identifier. Wired by the Package Engine from the Microsoft Store
        /// manager, which owns the Store catalog and the persisted family-to-Product-ID map.
        /// </summary>
        public Func<string, string?> StoreProductIdForMsixId { get; set; } = _ => null;

        /// <summary>
        /// The identifier an installed row is shown under: for a Store app WinGet lists by its local
        /// <c>MSIX\...</c> identifier alone (no catalog claimed it), its Store Product ID when one is
        /// known; the identifier itself otherwise. Catalog-correlated rows keep their catalog
        /// identifier. The local identifier stays on the row (installed entry, and the local
        /// identifier operations fall back to), so it still selects the installed package.
        /// </summary>
        internal string ResolveMsixDisplayId(string id)
        {
            if (!id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase))
                return id;

            try
            {
                string? productId = StoreProductIdForMsixId(id);
                return string.IsNullOrWhiteSpace(productId) ? id : productId.Trim();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not resolve the Microsoft Store Product ID of {id}: {ex.Message}");
                return id;
            }
        }

        protected override IEnumerable<ManagerMaintenanceAction> GetExtraMaintenanceActions()
        {
            if (!OperatingSystem.IsWindows())
                yield break;

            yield return new ManagerMaintenanceAction
            {
                Id = "repair-winget",
                AvailableWhenNotReady = true,
                Title = CoreTools.Translate("Reset WinGet"),
                Description = CoreTools.Translate(
                    "Clear WinGet's cache, reset its sources, repair it and reset App Installer. Requires administrator rights."
                ),
                RequiresElevation = true,
                RunAsync = () =>
                    WinGetRepair.RunAsync(() =>
                        RunMaintenanceProcessAsync(CoreData.PowerShell5, WinGetRepair.Arguments, elevated: true)
                    ),
            };
            yield return new ManagerMaintenanceAction
            {
                Id = "reset-sources",
                AvailableWhenNotReady = true,
                Title = CoreTools.Translate("Reset sources"),
                Description = CoreTools.Translate(
                    "Restore WinGet's default sources and drop any source added since. Requires administrator rights."
                ),
                RequiresElevation = true,
                RunAsync = () =>
                    RunMaintenanceCommandAsync(
                        Path.Join(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "Microsoft",
                            "WindowsApps",
                            SystemWinGetExecutableName
                        ),
                        "source reset --force",
                        elevated: true
                    ),
            };
        }

        internal const string CliToolPreferenceEnvironmentVariable = "UNIGETUI_WINGET_CLI";
        internal const string ComApiPolicyEnvironmentVariable = "UNIGETUI_WINGET_COM";
        private const string SystemWinGetExecutableName = "winget.exe";
        private const string PingetExecutableName = "pinget.exe";

        public static string[] FALSE_PACKAGE_NAMES = ["", "e(s)", "have", "the", "Id"];
        public static string[] FALSE_PACKAGE_IDS =
        [
            "",
            "e(s)",
            "have",
            "an",
            "'winget",
            "pin'",
            "have",
            "an",
            "Version",
        ];
        public static string[] FALSE_PACKAGE_VERSIONS =
        [
            "",
            "have",
            "an",
            "'winget",
            "pin'",
            "have",
            "an",
            "Version",
        ];
        public LocalWinGetSource LocalPcSource { get; }
        public LocalWinGetSource AndroidSubsystemSource { get; }
        public LocalWinGetSource SteamSource { get; }
        public LocalWinGetSource UbisoftConnectSource { get; }
        public LocalWinGetSource GOGSource { get; }
        public LocalWinGetSource MicrosoftStoreSource { get; }
        public static bool NO_PACKAGES_HAVE_BEEN_LOADED { get; private set; }
        internal WinGetCliToolKind SelectedCliToolKind { get; private set; } =
            WinGetCliToolKind.SystemWinGet;

        private static readonly TimeSpan VersionProbeTimeout = TimeSpan.FromSeconds(30);

        private string? _pendingVersionOutput;

        private string? _pendingVersionFailure;

        // winget's local index isn't safe under concurrent process access: a `source update` (writer)
        // running alongside list/upgrade/search (readers) yields partial or empty results. The COM
        // backend serialized this implicitly; the CLI backends (winget.exe / pinget.exe) must do it
        // explicitly. Reentrant (Monitor) so same-thread nested invocations don't self-deadlock.
        private static readonly object _cliInvocationLock = new();

        // Safety valve: never wait on the CLI lock longer than this, so a hung process can't freeze all WinGet queries.
        private static readonly TimeSpan CliLockTimeout = TimeSpan.FromSeconds(120);

        internal static IDisposable AcquireCliLock()
        {
            bool taken = false;
            Monitor.TryEnter(_cliInvocationLock, CliLockTimeout, ref taken);
            if (!taken)
                Logger.Warn("WinGet CLI lock not acquired within timeout; proceeding unserialized to avoid a hang.");
            return new CliLockReleaser(taken);
        }

        private sealed class CliLockReleaser(bool taken) : IDisposable
        {
            private bool _released;
            public void Dispose()
            {
                if (_released || !taken) return;
                _released = true;
                Monitor.Exit(_cliInvocationLock);
            }
        }

        private static long _sourceIndexGeneration;

        internal static long SourceIndexGeneration => Volatile.Read(ref _sourceIndexGeneration);

        internal static void MarkSourceIndexRefreshed() =>
            Interlocked.Increment(ref _sourceIndexGeneration);

        internal CancellationToken CurrentListingCancellation => ListingCancellationToken;

        public WinGet()
        {
            Capabilities = new ManagerCapabilities
            {
                CanReinstallOnUpdate = true,
                CanRunAsAdmin = true,
                CanSkipIntegrityChecks = true,
                CanRunInteractively = true,
                SupportsCustomVersions = true,
                SupportsCustomVersionsOnUpdate = false,
                CanDownloadInstaller = true,
                SupportsReleaseNotes = true,
                CanListDependencies = true,
                SupportsCustomArchitectures = true,
                SupportedCustomArchitectures =
                [
                    Architecture.x86,
                    Architecture.x64,
                    Architecture.arm64,
                ],
                SupportsCustomScopes = true,
                SupportsCustomLocations = true,
                SupportsCustomSources = true,
                SupportsCustomPackageIcons = true,
                SupportsCustomPackageScreenshots = true,
                SupportsEmptySearchQuery = true,
                Sources = new SourceCapabilities
                {
                    KnowsPackageCount = false,
                    KnowsUpdateDate = true,
                    MustBeInstalledAsAdmin = true,
                },
                SupportsProxy = ProxySupport.Partially,
                SupportsProxyAuth = false,
                KnowsPackageReleaseDate = PackageReleaseDateSupport.Partial,
            };

            Properties = new ManagerProperties
            {
                Id = "winget",
                Name = "Winget",
                SetupGuide = "PACKAGE_MANAGERS.md#winget",
                DisplayName = "WinGet",
                Description = CoreTools.Translate(
                    "Microsoft's official package manager. Full of well-known and verified packages<br>Contains: <b>General Software, Microsoft Store apps</b>"
                ),
                IconId = IconType.WinGet,
                ColorIconId = "winget_color",
                ExecutableFriendlyName = "winget.exe",
                InstallVerb = "install",
                UninstallVerb = "uninstall",
                UpdateVerb = "update",
                KnownSources =
                [
                    new ManagerSource(
                        this,
                        "winget",
                        new Uri("https://cdn.winget.microsoft.com/cache")
                    ),
                    new ManagerSource(
                        this,
                        "winget-fonts",
                        new Uri("https://cdn.winget.microsoft.com/fonts")
                    ),
                    new ManagerSource(
                        this,
                        "msstore",
                        new Uri("https://storeedgefd.dsx.mp.microsoft.com/v9.0")
                    ),
                ],
                DefaultSource = new ManagerSource(
                    this,
                    "winget",
                    new Uri("https://cdn.winget.microsoft.com/cache")
                ),
            };

            SourcesHelper = new WinGetSourceHelper(this);
            DetailsHelper = new WinGetPkgDetailsHelper(this);
            OperationHelper = new WinGetPkgOperationHelper(this);

            LocalPcSource = new LocalWinGetSource(
                this,
                CoreTools.Translate("Local PC"),
                IconType.LocalPc,
                LocalWinGetSource.Type_t.LocalPC
            );
            AndroidSubsystemSource = new(
                this,
                CoreTools.Translate("Android Subsystem"),
                IconType.Android,
                LocalWinGetSource.Type_t.Android
            );
            SteamSource = new(this, "Steam", IconType.Steam, LocalWinGetSource.Type_t.Steam);
            UbisoftConnectSource = new(
                this,
                "Ubisoft Connect",
                IconType.UPlay,
                LocalWinGetSource.Type_t.Ubisoft
            );
            GOGSource = new(this, "GOG", IconType.GOG, LocalWinGetSource.Type_t.GOG);
            MicrosoftStoreSource = new(
                this,
                "Microsoft Store",
                IconType.MsStore,
                LocalWinGetSource.Type_t.MicrosftStore
            );
        }

        public static string GetProxyArgument()
        {
            if (!Settings.Get(Settings.K.EnableProxy))
                return "";
            var proxyUri = Settings.GetProxyUrl();
            if (proxyUri is null)
                return "";

            if (Settings.Get(Settings.K.EnableProxyAuth))
            {
                Logger.Warn(
                    "Proxy is enabled, but WinGet does not support proxy authentication, so the proxy setting will be ignored"
                );
                return "";
            }
            return $"--proxy {proxyUri.ToString().TrimEnd('/')}";
        }

        /// <summary>
        /// Returns the set of installer URL hosts from the WinGet manifest for a specific
        /// version of the given package, or null if it can't be resolved. Used for the
        /// installer-host-change warning on the Updates page (issue #4617).
        /// Returns a set (not a single host) so callers can do set-overlap comparison —
        /// see PingetPackageDetailsProvider.TryGetInstallerHostsForVersion for rationale.
        /// </summary>
        public static IReadOnlySet<string>? TryGetInstallerHostsForVersion(
            UniGetUI.PackageEngine.Interfaces.IPackage package,
            string version
        )
        {
            return PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(package, version);
        }

        public static bool InstallerHostsAreTrusted(
            UniGetUI.PackageEngine.Interfaces.IPackage package,
            IReadOnlySet<string> hosts
        )
        {
            return WinGetPkgOperationHelper.InstallerHostsAreTrusted(package, hosts);
        }

        public static IReadOnlyList<string>? TryGetInstallerUrls(
            UniGetUI.PackageEngine.Interfaces.IPackage package,
            string? version
        )
        {
            return PingetPackageDetailsProvider.TryGetInstallerUrls(package, version);
        }

        public bool ReportedUpdateNotApplicable(
            IReadOnlyList<string> processOutput,
            int returnCode
        )
        {
            return OperationHelper is WinGetPkgOperationHelper helper
                && helper.ReportedUpdateNotApplicable(processOutput, returnCode);
        }

        public bool ReportedUnconfirmedUpgradeLookup(IPackage package) =>
            WinGetPkgOperationHelper.ReportedUnconfirmedUpgradeLookup(package);

        public bool ReportedDifferentInstallTechnology(IReadOnlyList<string> processOutput) =>
            WinGetPkgOperationHelper.ReportedDifferentInstallTechnology(processOutput);

        public bool ReportedInstallerHashMismatch(int returnCode) =>
            WinGetPkgOperationHelper.ReportedInstallerHashMismatch(returnCode);

        public bool ReportedApplicationCurrentlyRunning(int returnCode) =>
            WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(returnCode);

        public bool ReportedWindowsInstallerBusy(IReadOnlyList<string> processOutput, int returnCode) =>
            WinGetPkgOperationHelper.ReportedWindowsInstallerBusy(processOutput, returnCode);

        public Task WaitForWindowsInstallerAsync(CancellationToken cancellationToken) =>
            WindowsInstallerLock.WaitBeforeRetryAsync(cancellationToken);

        public bool HonorsIntegrityCheckSkipWhenElevated =>
            SelectedCliToolKind is WinGetCliToolKind.BundledPinget;

        protected override bool IsUpdateSuppressed(UniGetUI.PackageEngine.Interfaces.IPackage update) =>
            WinGetPkgOperationHelper.IsStuckUpgradeLoop(update);

        public override bool CanUpdateToExactVersion =>
            SelectedCliToolKind is WinGetCliToolKind.SystemWinGet
            && Capabilities.SupportsCustomVersions
            && Capabilities.CanListVersions;

        // When an installed program's version falls outside every version range its manifests map
        // to Apps & Features, WinGet reports it as an approximate version: "< 3.15.2" (older than
        // the oldest known release) or "> 3.15.2" (newer than the newest). The default comparison
        // drops the prefix, so "< 3.15.2" read as 3.15.2 and the update to 3.15.2 was hidden as
        // already installed (#3889). Order them as WinGet's own Version does: by the base version,
        // then "< X" < "X" < "> X".
        public override int? CompareVersions(string versionA, string versionB)
        {
            var (baseA, boundA) = SplitApproximateVersion(versionA);
            var (baseB, boundB) = SplitApproximateVersion(versionB);
            return base.CompareVersions(baseA, baseB) switch
            {
                0 => boundA.CompareTo(boundB),
                var comparison => comparison,
            };
        }

        private static (string BaseVersion, int Bound) SplitApproximateVersion(string version)
        {
            if (version.StartsWith("< ", StringComparison.Ordinal))
                return (version[2..], -1);
            if (version.StartsWith("> ", StringComparison.Ordinal))
                return (version[2..], 1);
            return (version, 0);
        }

        protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
        {
            return WinGetHelper.Instance.FindPackages_UnSafe(query);
        }

        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
        {
            return _updateRows
                .Run(() =>
                    WinGetHelper
                        .Instance.GetAvailableUpdates_UnSafe()
                        .Where(p => p.Id != "Chocolatey.Chocolatey")
                        .ToArray()
                );
        }

        protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
        {
            try
            {
                var packages = _installedRows.Run(WinGetHelper.Instance.GetInstalledPackages_UnSafe);
                NO_PACKAGES_HAVE_BEEN_LOADED = false;
                return packages;
            }
            catch (Exception)
            {
                NO_PACKAGES_HAVE_BEEN_LOADED = true;
                throw;
            }
        }

        /// <summary>
        /// The latest result of a listing, kept for another manager to compare its own with. A
        /// reader waits while a listing runs, so it is not handed the previous one, and before the
        /// first listing has finished, since at startup it may not have started yet (WinGet can
        /// still be waiting on its CLI or COM server when the other manager has its own list).
        /// </summary>
        private sealed class PublishedListing
        {
            private readonly Lock _gate = new();
            private readonly TaskCompletionSource _firstPublished = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            private IReadOnlyList<IPackage>? _rows;
            private int _running;
            private TaskCompletionSource? _done;

            public IReadOnlyList<Package> Run(Func<IReadOnlyList<Package>> list)
            {
                TaskCompletionSource done;
                lock (_gate)
                {
                    if (_running++ == 0)
                        _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    done = _done!;
                }

                IReadOnlyList<Package>? rows = null;
                try
                {
                    rows = list();
                    return rows;
                }
                finally
                {
                    lock (_gate)
                    {
                        _rows = rows;
                        _firstPublished.TrySetResult();
                        if (--_running == 0)
                            done.TrySetResult();
                    }
                }
            }

            public IReadOnlyList<IPackage>? Peek(TimeSpan wait)
            {
                Task? pending;
                lock (_gate)
                {
                    pending = _running > 0 ? _done?.Task
                        : _firstPublished.Task.IsCompleted ? null
                        : _firstPublished.Task;
                }

                if (pending is not null && !pending.Wait(wait))
                    return null;

                lock (_gate)
                    return _rows;
            }
        }

        public ManagerSource GetLocalSource(string id)
        {
            var IdPieces = id.Split('\\');
            if (IdPieces[0] == "MSIX")
            {
                return MicrosoftStoreSource;
            }

            string MeaningfulId = IdPieces[^1];

            // Fast Local PC Check
            if (MeaningfulId[0] == '{')
            {
                return LocalPcSource;
            }

            // Check if source is android
            if (
                MeaningfulId.Count(x => x == '.') >= 2
                && MeaningfulId.All(c =>
                    (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '…'
                )
            )
            {
                return AndroidSubsystemSource;
            }

            // Check if source is Steam
            if (MeaningfulId == "Steam")
            {
                return SteamSource;
            }

            // Check if source is Ubisoft Connect
            if (MeaningfulId == "Uplay")
            {
                return UbisoftConnectSource;
            }

            if (GetLauncherGameSource(MeaningfulId) is { } launcherGameSource)
            {
                return launcherGameSource;
            }

            // Otherwise they are Local PC
            return LocalPcSource;
        }

        public override IManagerSource? FindVirtualSource(string name, string id)
        {
            LocalWinGetSource[] sources =
            [
                LocalPcSource,
                AndroidSubsystemSource,
                SteamSource,
                UbisoftConnectSource,
                GOGSource,
                MicrosoftStoreSource,
            ];
            return sources.FirstOrDefault(source => source.Name == name)
                ?? (
                    (
                        id.StartsWith(@"MSIX\", StringComparison.Ordinal)
                        || id.StartsWith(@"ARP\", StringComparison.Ordinal)
                    ) && !id.EndsWith('\\')
                        ? GetLocalSource(id)
                        : null
                );
        }

        public LocalWinGetSource? GetLauncherGameSource(string? localIdentifier)
        {
            if (string.IsNullOrEmpty(localIdentifier))
            {
                return null;
            }

            string key = localIdentifier.Split('\\')[^1];

            if (key.StartsWith("Steam App", StringComparison.Ordinal))
            {
                return SteamSource;
            }

            if (key.StartsWith("Uplay Install", StringComparison.Ordinal))
            {
                return UbisoftConnectSource;
            }

            if (key.EndsWith("_is1") && key.Replace("_is1", "").All(c => (c >= '0' && c <= '9')))
            {
                return GOGSource;
            }

            return null;
        }

        public override IReadOnlyList<string> FindCandidateExecutableFiles()
        {
            return FindCandidateExecutableFiles(
                executableName => CoreTools.WhichMultiple(executableName),
                File.Exists,
                GetBundledPingetExecutablePath(),
                GetCliToolPreference(),
                () => SystemWinGetLocator.EnumerateOffPathExecutables(File.Exists)
            );
        }

        internal static IReadOnlyList<string> FindCandidateExecutableFiles(
            Func<string, IReadOnlyList<string>> findExecutables,
            Func<string, bool> fileExists,
            string bundledPingetPath,
            WinGetCliToolPreference cliToolPreference = WinGetCliToolPreference.Default,
            Func<IEnumerable<string>>? findOffPathSystemWinGetFiles = null
        )
        {
            List<string> candidates = [];

            if (cliToolPreference is not WinGetCliToolPreference.BundledPinget)
            {
                candidates.AddRange(findExecutables(SystemWinGetExecutableName));
                candidates.AddRange(findOffPathSystemWinGetFiles?.Invoke() ?? []);
            }

            if (cliToolPreference is not WinGetCliToolPreference.SystemWinGet)
            {
                candidates.AddRange(
                    FindPingetExecutableFiles(findExecutables, fileExists, bundledPingetPath)
                );
            }

            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static IEnumerable<string> FindPingetExecutableFiles(
            Func<string, IReadOnlyList<string>> findExecutables,
            Func<string, bool> fileExists,
            string bundledPingetPath
        )
        {
            if (fileExists(bundledPingetPath))
            {
                yield return bundledPingetPath;
            }

            foreach (string pingetExecutablePath in findExecutables(PingetExecutableName))
            {
                yield return pingetExecutablePath;
            }
        }

        internal static string GetBundledPingetExecutablePath()
        {
            return GetBundledPingetExecutablePath(CoreData.UniGetUIExecutableDirectory, File.Exists);
        }

        internal static string GetBundledPingetExecutablePath(
            string executableDirectory,
            Func<string, bool> fileExists
        )
        {
            string installDirectory = CoreData.ResolveInstallationDirectory(
                executableDirectory,
                fileExists,
                static _ => false
            );
            string rootPingetPath = Path.Join(installDirectory, PingetExecutableName);
            if (fileExists(rootPingetPath))
            {
                return rootPingetPath;
            }

            string avaloniaPingetPath = Path.Join(
                installDirectory,
                "Avalonia",
                PingetExecutableName
            );
            return fileExists(avaloniaPingetPath) ? avaloniaPingetPath : rootPingetPath;
        }

        internal IWinGetManagerHelper CreateCliHelperForSelectedCliTool()
        {
            return CreateCliHelperForSelectedCliTool(Status.ExecutablePath);
        }

        internal IWinGetManagerHelper CreateCliHelperForSelectedCliTool(string executablePath)
        {
            return SelectedCliToolKind == WinGetCliToolKind.BundledPinget
                ? new PingetCliHelper(this, executablePath)
                : new WinGetCliHelper(this, executablePath);
        }

        private string ResolveLaunchableExecutableFile(string preferredPath, string callArguments)
        {
            var (resolvedPath, versionOutput, failureReason) = ResolveLaunchableExecutableFile(
                preferredPath,
                executablePath => TryReadExecutableVersion(executablePath, callArguments),
                FindCandidateExecutableFiles
            );

            _pendingVersionOutput = versionOutput;
            _pendingVersionFailure = failureReason;
            return resolvedPath;
        }

        internal static (
            string Path,
            string? VersionOutput,
            string? FailureReason
        ) ResolveLaunchableExecutableFile(
            string preferredPath,
            Func<string, (bool Succeeded, string Output, string FailureReason)> readVersion,
            Func<IReadOnlyList<string>> findCandidates
        )
        {
            var (succeeded, output, failureReason) = readVersion(preferredPath);

            if (succeeded)
            {
                return (preferredPath, output, null);
            }

            Logger.Warn(
                $"The WinGet executable at {preferredPath} cannot be run ({failureReason}); looking for another usable executable..."
            );

            foreach (string candidate in findCandidates())
            {
                if (IsSameExecutablePath(candidate, preferredPath))
                {
                    continue;
                }

                var (candidateSucceeded, candidateOutput, candidateFailureReason) = readVersion(
                    candidate
                );

                if (!candidateSucceeded)
                {
                    Logger.Warn(
                        $"The WinGet executable at {candidate} cannot be run either ({candidateFailureReason})"
                    );
                    continue;
                }

                Logger.ImportantInfo(
                    $"WinGet will use {candidate}, since {preferredPath} cannot be run on this machine"
                );
                return (candidate, candidateOutput, null);
            }

            Logger.Error("No usable WinGet executable could be found on this machine");
            return (preferredPath, null, failureReason);
        }

        internal static (
            bool Succeeded,
            string Output,
            string FailureReason
        ) TryReadExecutableVersion(string executablePath, string callArguments)
        {
            Task<string>? stdout = null;
            Task<string>? stderr = null;

            try
            {
                using Process process = new()
                {
                    StartInfo = BuildVersionProcessStartInfo(executablePath, callArguments),
                };

                var budget = Stopwatch.StartNew();
                process.Start();

                stdout = process.StandardOutput.ReadToEndAsync();
                stderr = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit((int)VersionProbeTimeout.TotalMilliseconds))
                {
                    KillProcessTree(process, executablePath);
                    return (false, "", "the process did not exit in time");
                }

                TimeSpan remaining = VersionProbeTimeout - budget.Elapsed;
                if (
                    !Task.WhenAll(stdout, stderr)
                        .Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)
                )
                {
                    KillProcessTree(process, executablePath);
                    return (
                        false,
                        "",
                        "the process exited but something it started still holds its output open"
                    );
                }

                string output = stdout.GetAwaiter().GetResult().Trim();
                string error = stderr.GetAwaiter().GetResult().Trim();

                if (process.ExitCode != 0)
                {
                    return (
                        false,
                        "",
                        error.Length > 0
                            ? $"exit code {process.ExitCode}: {error}"
                            : $"exit code {process.ExitCode}"
                    );
                }

                if (output.Length == 0)
                {
                    return (false, "", "no version was reported");
                }

                if (error.Length > 0)
                {
                    Logger.Error("WinGet STDERR not empty: " + error);
                }

                return (true, output, "");
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
            finally
            {
                ObserveAbandonedRead(stdout);
                ObserveAbandonedRead(stderr);
            }
        }

        private static void KillProcessTree(Process process, string executablePath)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Could not kill the unresponsive {executablePath} process: {ex.Message}"
                );
            }
        }

        private static void ObserveAbandonedRead(Task<string>? read)
        {
            if (read is null)
            {
                return;
            }

            if (read.IsCompleted)
            {
                _ = read.Exception;
                return;
            }

            read.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }

        private string ConsumePendingVersion()
        {
            string? output = _pendingVersionOutput;
            string? failureReason = _pendingVersionFailure;
            _pendingVersionOutput = null;
            _pendingVersionFailure = null;

            if (output is not null)
            {
                return output;
            }

            if (failureReason is null)
            {
                var (succeeded, probedOutput, probeFailureReason) = TryReadExecutableVersion(
                    Status.ExecutablePath,
                    Status.ExecutableCallArgs
                );

                if (succeeded)
                {
                    return probedOutput;
                }

                failureReason = probeFailureReason;
            }

            throw new InvalidOperationException(
                $"The WinGet executable at {Status.ExecutablePath} cannot be run: {failureReason}"
            );
        }

        private static ProcessStartInfo BuildVersionProcessStartInfo(
            string executablePath,
            string callArguments
        )
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = executablePath,
                Arguments = callArguments + " --version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            if (CoreTools.IsAdministrator())
            {
                AppPaths.RedirectTempToElevatedDirectory(startInfo);
            }

            return startInfo;
        }

        private static bool IsSameExecutablePath(string first, string second)
        {
            try
            {
                return Path.GetFullPath(first)
                    .Equals(Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return first.Equals(second, StringComparison.OrdinalIgnoreCase);
            }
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
            _pendingVersionOutput = null;
            _pendingVersionFailure = null;

            if (!found)
            {
                return;
            }

            if (!IsUserSelectedExecutablePath(path))
            {
                path = ResolveLaunchableExecutableFile(path, callArguments);
            }

            SelectedCliToolKind = GetCliToolKind(path);

            if (SelectedCliToolKind == WinGetCliToolKind.BundledPinget)
            {
                Logger.Warn("Using Pinget CLI tool.");
                WinGetHelper.Instance = new PingetCliHelper(this, path);
                return;
            }

            WinGetComApiPolicy comApiPolicy = GetComApiPolicy();
            if (!ShouldUseWinGetComApi(SelectedCliToolKind, comApiPolicy))
            {
                Logger.Warn("WinGet COM API usage is disabled; using WinGetCliHelper().");
                WinGetHelper.Instance = new WinGetCliHelper(this, path);
                return;
            }

            try
            {
                WinGetHelper.Instance = new NativeWinGetHelper(this);
            }
            catch (Exception ex)
            {
                if (
                    ex is WinGetComActivationException activationEx
                    && activationEx.IsExpectedFallbackCondition
                )
                {
                    Logger.Warn(
                        $"Native WinGet helper is unavailable on this machine ({activationEx.HResultHex}: {activationEx.Reason})"
                    );
                }
                else
                {
                    Logger.Warn(
                        $"Cannot instantiate Native WinGet Helper due to error: {ex.Message}"
                    );
                    Logger.Warn(ex);
                }

                Logger.Warn("WinGet will resort to using WinGetCliHelper()");
                WinGetHelper.Instance = CreateCliHelperForSelectedCliTool(path);
            }
        }

        internal static WinGetCliToolPreference GetCliToolPreference()
        {
            return GetCliToolPreference(
                static name => Environment.GetEnvironmentVariable(name),
                static key => Settings.GetValue(key)
            );
        }

        internal static WinGetCliToolPreference GetCliToolPreference(
            Func<string, string?> getEnvironmentVariable,
            Func<Settings.K, string> getSettingValue
        )
        {
            string? value = GetPolicyValue(
                CliToolPreferenceEnvironmentVariable,
                Settings.K.WinGetCliToolPreference,
                getEnvironmentVariable,
                getSettingValue
            );

            return ParseCliToolPreference(value) ?? WinGetCliToolPreference.Default;
        }

        internal static WinGetComApiPolicy GetComApiPolicy()
        {
            return GetComApiPolicy(
                static name => Environment.GetEnvironmentVariable(name),
                static key => Settings.GetValue(key)
            );
        }

        internal static WinGetComApiPolicy GetComApiPolicy(
            Func<string, string?> getEnvironmentVariable,
            Func<Settings.K, string> getSettingValue
        )
        {
            string? value = GetPolicyValue(
                ComApiPolicyEnvironmentVariable,
                Settings.K.WinGetComApiPolicy,
                getEnvironmentVariable,
                getSettingValue
            );

            return ParseComApiPolicy(value) ?? WinGetComApiPolicy.Default;
        }

        private static string? GetPolicyValue(
            string environmentVariableName,
            Settings.K settingKey,
            Func<string, string?> getEnvironmentVariable,
            Func<Settings.K, string> getSettingValue
        )
        {
            string? environmentValue = getEnvironmentVariable(environmentVariableName);
            if (!string.IsNullOrWhiteSpace(environmentValue))
            {
                return environmentValue;
            }

            string settingValue = getSettingValue(settingKey);
            return string.IsNullOrWhiteSpace(settingValue) ? null : settingValue;
        }

        private static WinGetCliToolPreference? ParseCliToolPreference(string? value)
        {
            return NormalizeCliToolPreferenceValue(value) switch
            {
                "default" => WinGetCliToolPreference.Default,
                "winget" => WinGetCliToolPreference.SystemWinGet,
                "pinget" => WinGetCliToolPreference.BundledPinget,
                _ => null,
            };
        }

        private static string NormalizeCliToolPreferenceValue(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant();
        }

        private static WinGetComApiPolicy? ParseComApiPolicy(string? value)
        {
            return NormalizePolicyValue(value) switch
            {
                "default" => WinGetComApiPolicy.Default,
                "enabled" or "enable" or "on" or "true" or "1" => WinGetComApiPolicy.Enabled,
                "disabled" or "disable" or "off" or "false" or "0" => WinGetComApiPolicy.Disabled,
                _ => null,
            };
        }

        internal static bool ShouldUseWinGetComApi(
            WinGetCliToolKind cliToolKind,
            WinGetComApiPolicy comApiPolicy
        )
        {
            return cliToolKind == WinGetCliToolKind.SystemWinGet
                && comApiPolicy != WinGetComApiPolicy.Disabled;
        }

        private static string NormalizePolicyValue(string? value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? ""
                : value.Trim().Replace("-", "").Replace("_", "").ToLowerInvariant();
        }

        internal static WinGetCliToolKind GetCliToolKind(string executablePath)
        {
            return IsPingetExecutablePath(executablePath)
                ? WinGetCliToolKind.BundledPinget
                : WinGetCliToolKind.SystemWinGet;
        }

        private static bool IsPingetExecutablePath(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            return Path.GetFileName(executablePath).Equals(
                    PingetExecutableName,
                    StringComparison.OrdinalIgnoreCase
                )
                || Path.GetFullPath(executablePath)
                    .Equals(
                        Path.GetFullPath(GetBundledPingetExecutablePath()),
                        StringComparison.OrdinalIgnoreCase
                    );
        }

        protected override void _loadManagerVersion(out string version)
        {
            bool usesCliHelper = WinGetHelper.Instance is WinGetCliHelper;
            bool usesPingetHelper = WinGetHelper.Instance is PingetCliHelper;

            string rawVersion = ConsumePendingVersion();

            version = usesPingetHelper
                ? $"Pinget CLI Version: {rawVersion}"
                : $"System WinGet (CLI) Version: {rawVersion}";

            if (usesPingetHelper)
                version += "\nUsing Pinget CLI helper (JSON parsing)";
            else if (usesCliHelper)
                version += "\nUsing WinGet CLI helper (CLI parsing)";
            else
            {
                version += "\nUsing Native WinGet helper (COM Api)";

                if (WinGetHelper.Instance is NativeWinGetHelper nativeHelper)
                {
                    version += $"\nActivation mode: {nativeHelper.ActivationMode}";
                    version += $"\nActivation source: {nativeHelper.ActivationSource}";
                }
            }
        }

        protected override void _performExtraLoadingSteps()
        {
            TryRepairTempFolderPermissions();
        }

        private void ReRegisterCOMServer()
        {
            WinGetHelper.Instance = new NativeWinGetHelper(this);
            NativePackageHandler.Clear();
        }

        public override void AttemptFastRepair()
        {
            try
            {
                TryRepairTempFolderPermissions();
                if (TryReloadMissingExecutable())
                {
                    NO_PACKAGES_HAVE_BEEN_LOADED = false;
                    return;
                }

                if (WinGetHelper.Instance is NativeWinGetHelper)
                {
                    if (
                        WinGetHelper.Instance is NativeWinGetHelper nativeHelper
                        && nativeHelper.HasActiveLocalPackageQuery
                    )
                    {
                        Logger.Warn(
                            "WinGet local package enumeration is still running; skipping COM reconnection so the retry can attach to the in-flight task."
                        );
                        return;
                    }

                    Logger.ImportantInfo("Attempting to reconnect to WinGet COM Server...");
                    ReRegisterCOMServer();
                    NO_PACKAGES_HAVE_BEEN_LOADED = false;
                }
                else
                {
                    Logger.Warn(
                        "Attempted to reconnect to COM Server but the active backend is not native WinGet."
                    );
                }
            }
            catch (Exception ex)
            {
                Logger.Error("An error ocurred while attempting to reconnect to COM Server");
                Logger.Error(ex);
            }
        }

        private static void TryRepairTempFolderPermissions()
        {
            // if (Settings.Get(Settings.K.DisableNewWinGetTroubleshooter)) return;

            try
            {
                string tempPath = Path.GetTempPath();
                string winGetTempPath = Path.Combine(tempPath, "WinGet");

                if (!Directory.Exists(winGetTempPath))
                {
                    Logger.Warn("WinGet temp folder does not exist, creating it...");
                    Directory.CreateDirectory(winGetTempPath);
                }

                var directoryInfo = new DirectoryInfo(winGetTempPath);
                var accessControl = directoryInfo.GetAccessControl();
                var rules = accessControl.GetAccessRules(true, true, typeof(NTAccount));

                bool userHasAccess = false;
                string currentUser = WindowsIdentity.GetCurrent().Name;

                foreach (FileSystemAccessRule rule in rules)
                {
                    if (
                        rule.IdentityReference.Value.Equals(
                            currentUser,
                            StringComparison.CurrentCultureIgnoreCase
                        )
                    )
                    {
                        userHasAccess = true;
                        break;
                    }
                }

                if (!userHasAccess)
                {
                    Logger.Warn(
                        "WinGet temp folder does not have correct permissions set, adding the current user..."
                    );
                    var rule = new FileSystemAccessRule(
                        currentUser,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow
                    );

                    accessControl.AddAccessRule(rule);
                    directoryInfo.SetAccessControl(accessControl);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(
                    "An error occurred while attempting to properly configure WinGet's temp folder permissions."
                );
                Logger.Error(ex);
            }
        }

        protected override bool IndexRefreshUpdatesOnlyCatalogues => true;

        public override void RefreshPackageIndexes()
        {
            using var _cliLock = AcquireCliLock();
            using Process p = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Status.ExecutablePath,
                    Arguments =
                        Status.ExecutableCallArgs
                        + " source update"
                        + (SelectedCliToolKind == WinGetCliToolKind.SystemWinGet
                            ? " --disable-interactivity "
                            : " ")
                        + GetCliToolProxyArgument(),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                },
            };

            IProcessTaskLogger logger = TaskLogger.CreateNew(LoggableTaskType.RefreshIndexes, p);

            if (CoreTools.IsAdministrator())
            {
                string WinGetTemp = AppPaths.RedirectTempToElevatedDirectory(p.StartInfo);
                logger.AddToStdErr(
                    $"[WARN] Redirecting %TEMP% folder to {WinGetTemp}, since UniGetUI was run as admin"
                );
            }

            try
            {
                p.Start();
                logger.AddToStdOut(p.StandardOutput.ReadToEnd());
                logger.AddToStdErr(p.StandardError.ReadToEnd());
                logger.Close(p.ExitCode);
                p.WaitForExit();
                p.Close();
            }
            finally
            {
                MarkSourceIndexRefreshed();
            }
        }

        private string GetCliToolProxyArgument()
        {
            return SelectedCliToolKind == WinGetCliToolKind.SystemWinGet
                ? GetProxyArgument()
                : "";
        }
    }

    public class LocalWinGetSource : ManagerSource
    {
        public enum Type_t
        {
            LocalPC,
            MicrosftStore,
            Steam,
            GOG,
            Android,
            Ubisoft,
        }

        public readonly Type_t Type;
        private readonly string name;
        private readonly IconType __icon_id;
        public override IconType IconId
        {
            get => __icon_id;
        }

        public LocalWinGetSource(WinGet manager, string name, IconType iconId, Type_t type)
            : base(
                manager,
                name,
                new Uri("https://microsoft.com/local-pc-source"),
                isVirtualManager: true
            )
        {
            Type = type;
            this.name = name;
            __icon_id = iconId;
            AsString = Name;
            AsString_DisplayName = Name;
        }
    }
}
