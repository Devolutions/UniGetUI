using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Devolutions.Now.Policy.Api;
using UniGetUI.Interface;
using UniGetUI.Interface.AgentRegistration;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.Tests;

public sealed class RemoteInventorySnapshotTests
{
    private static readonly DateTime Installed = new(2026, 11, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Updated = Installed.AddMinutes(5);

    internal sealed class SnapshotManager(
        string id, bool enabled = true, bool found = true, bool ready = true, bool probed = true)
        : IPackageManager
    {
        public ManagerProperties Properties { get; } = new(IsDummy: true);
        public ManagerCapabilities Capabilities { get; } = new(IsDummy: true);
        public ManagerStatus Status { get; } = new() { Found = found, Probed = probed };
        public string Id => id;
        public string Name => id;
        public string DisplayName => id;
        public IManagerSource DefaultSource => new ManagerSource(this, "default", new Uri("https://example.test/feed"));
        public IManagerLogger TaskLogger => throw new NotSupportedException();
        public IMultiSourceHelper SourcesHelper => throw new NotSupportedException();
        public IPackageDetailsHelper DetailsHelper => throw new NotSupportedException();
        public IPackageOperationHelper OperationHelper => throw new NotSupportedException();
        public IReadOnlyList<ManagerDependency> Dependencies => [];
        public Encoding OutputEncoding => Encoding.UTF8;
        public bool InstallerUrlFollowsPackageVersion => false;
        public bool CommandLineIsShellInterpreted => false;
        public bool IdentifiersAreQuotedOnCommandLine => true;
        public bool LastUpdatesListingFailed => false;
        public bool LastInstalledListingFailed { get; set; }
        public bool InstalledListingTimesOut { get; set; }
        public bool InstalledListingSkipped { get; set; }
        public TimeSpan ListingTaskTimeout => TimeSpan.FromSeconds(60);
        public IReadOnlyList<IPackage> ListInstalledPackages(out ListingFailureKind failure)
        {
            var packages = GetInstalledPackages();
            failure = InstalledListingSkipped ? ListingFailureKind.NotRun
                : InstalledListingTimesOut ? ListingFailureKind.TimedOut
                : LastInstalledListingFailed ? ListingFailureKind.Failed
                : ListingFailureKind.None;
            return packages;
        }
        public IReadOnlyList<IPackage> ListedPackages { get; set; } = [];
        public ManualResetEventSlim? ListingGate { get; set; }
        public long InstalledPackagesGeneration => 0;
        public void InvalidateInstalledPackages() { }
        public int? CompareVersions(string versionA, string versionB) => throw new NotSupportedException();
        public bool CanUpdateToExactVersion => false;
        public IPackage? ResolveSkippedMajorUpdate(IPackage update, UniGetUI.PackageEngine.Serializable.InstallOptions? options = null) => update;
        public void Initialize() => throw new NotSupportedException();
        public bool IsEnabled() => enabled;
        // Set to answer as if the manager changed after its scan state was read.
        public bool? ReadyNow { get; set; }
        public bool IsReady() => ReadyNow ?? (ready && enabled && found);
        public IReadOnlyList<IPackage> FindPackages(string query) => throw new NotSupportedException();
        public IReadOnlyList<IPackage> FindPackages(string query, out bool failed) => throw new NotSupportedException();
        public ManagerHealthRecord GetHealthRecord() => throw new NotSupportedException();
        public bool ExpectsInstalledPackages => true;
        public bool IsInitializing { get; set; }
        public IReadOnlyList<ManagerMaintenanceAction> GetMaintenanceActions() => [];
        public Func<IReadOnlyList<IPackage>>? AvailableUpdates { get; set; }
        public IReadOnlyList<IPackage> GetAvailableUpdates() =>
            AvailableUpdates?.Invoke() ?? throw new NotSupportedException();
        public IReadOnlyList<IPackage> GetInstalledPackages()
        {
            ListingGate?.Wait(TimeSpan.FromSeconds(30));
            return ListedPackages;
        }
        public void RefreshPackageIndexes() => throw new NotSupportedException();
        public void AttemptFastRepair() => throw new NotSupportedException();
        public IReadOnlyList<string> FindCandidateExecutableFiles() => [];
        public Tuple<bool, string> GetExecutableFile() => Tuple.Create(false, "");
    }

    private static Package Row(IPackageManager manager, string id, string? scope, string version = "1.0", string? newVersion = null) =>
        new(id, id, version, newVersion ?? version, manager.DefaultSource, manager,
            scope is null ? null : new OverridenInstallationOptions(scope));

    private static CompletedPackageScan Scan(DateTime at, IEnumerable<IPackage> packages, params IPackageManager[] succeeded) =>
        new(packages.ToArray(), at, succeeded.ToHashSet());

    private static IpcRemoteManagerInfo Manager(RemoteInventorySnapshot snapshot, string name) =>
        Assert.Single(snapshot.Managers, manager => manager.Name == name);

    private sealed class TestInstalledLoader(IReadOnlyList<IPackageManager> managers) : InstalledPackagesLoader(managers)
    {
        protected override bool WillQueryAnyManager() => false;
        protected override Task WhenAddingPackage(IPackage package) => Task.CompletedTask;
    }

    [Fact]
    public async Task CurrentListCannotIdentifyARowAfterAnIncompleteScan()
    {
        var old = InstalledPackagesLoader.Instance;
        var manager = new SnapshotManager("a");
        manager.ListedPackages = [Row(manager, "p", "user")];
        var loader = new TestInstalledLoader([manager]);
        var backend = new IpcRemoteInventoryBackend();
        try
        {
            await loader.ReloadPackages();
            Assert.True(backend.IsOnlyInstalledRow("a", "p", "user"));

            manager.LastInstalledListingFailed = true;
            await loader.ReloadPackages();
            Assert.Single(loader.Packages);
            Assert.False(backend.IsOnlyInstalledRow("a", "p", "user"));
            var snapshot = IpcRemoteInventory.BuildSnapshot([manager], loader.LastCompletedScan, null, []);
            Assert.Equal(RemoteManagerScanState.Failed, Manager(snapshot, "a").InstalledScan);
            Assert.Empty(snapshot.InstalledPackages);

            manager.LastInstalledListingFailed = false;
            manager.InstalledListingTimesOut = true;
            await loader.ReloadPackages();
            snapshot = IpcRemoteInventory.BuildSnapshot([manager], loader.LastCompletedScan, null, []);
            Assert.Equal(RemoteManagerScanState.TimedOut, Manager(snapshot, "a").InstalledScan);
            Assert.Empty(snapshot.InstalledPackages);

            // Ready when queued, then not ready when the listing ran: it was never scanned.
            manager.InstalledListingTimesOut = false;
            manager.InstalledListingSkipped = true;
            await loader.ReloadPackages();
            snapshot = IpcRemoteInventory.BuildSnapshot([manager], loader.LastCompletedScan, null, []);
            Assert.Equal(RemoteManagerScanState.NotScanned, Manager(snapshot, "a").InstalledScan);
            Assert.Empty(snapshot.InstalledPackages);
        }
        finally
        {
            InstalledPackagesLoader.Instance = old;
        }
    }

    [Fact]
    public async Task OperationArrivingDuringARescanIsCheckedAgainstTheLastCompletedScan()
    {
        var old = InstalledPackagesLoader.Instance;
        var manager = new SnapshotManager("a");
        var observed = new ManagerSource(manager, "observed-feed", new Uri("https://feed.example.test/v2"));
        manager.ListedPackages =
        [
            new Package("p", "p", "1.0", "1.0", observed, manager, new OverridenInstallationOptions("user")),
        ];
        var loader = new TestInstalledLoader([manager]);
        var backend = new IpcRemoteInventoryBackend();
        using var gate = new ManualResetEventSlim(true);
        manager.ListingGate = gate;
        Task? rescan = null;
        try
        {
            await loader.ReloadPackages();
            gate.Reset();
            rescan = loader.ReloadPackagesListingOnly();
            Assert.True(loader.IsLoading);

            Assert.True(backend.IsOnlyInstalledRow("a", "p", "user"));
            Assert.Contains(observed, IpcRemoteInventory.ScannedSources());
        }
        finally
        {
            gate.Set();
            if (rescan is not null)
                await rescan.WaitAsync(TimeSpan.FromSeconds(30));
            InstalledPackagesLoader.Instance = old;
        }
    }

    [Fact]
    public void UpdateListedForAnotherVersionIsNotShownOnTheRow()
    {
        var a = new SnapshotManager("a");
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a],
            Scan(Installed, [Row(a, "p", "user", "2.0")], a),
            Scan(Updated, [Row(a, "p", "user", "1.0", "2.0"), Row(a, "q", null, "1.0", "2.0")], a),
            []);

        var row = Assert.Single(snapshot!.InstalledPackages);
        Assert.Equal("", row.NewVersion);
        Assert.False(row.IsUpgradable);
    }

    [Fact]
    public void EachManagerReportsItsOwnInstalledScanState()
    {
        var completed = new SnapshotManager("completed");
        var failed = new SnapshotManager("failed");
        var timedOut = new SnapshotManager("timed-out");
        var unscanned = new SnapshotManager("unscanned");
        var disabled = new SnapshotManager("disabled", enabled: false);
        var missing = new SnapshotManager("missing", found: false);
        IPackageManager[] managers = [completed, failed, timedOut, unscanned, disabled, missing];
        var scan = new CompletedPackageScan(
            [Row(completed, "p", null), Row(failed, "partial", null), Row(timedOut, "q", null)],
            Installed,
            new HashSet<IPackageManager> { completed },
            FailedManagers: new Dictionary<IPackageManager, ManagerScanFailure>
            {
                [failed] = ManagerScanFailure.Failed,
                [timedOut] = ManagerScanFailure.TimedOut,
            });

        var snapshot = IpcRemoteInventory.BuildSnapshot(managers, scan, Scan(Updated, [], completed, failed), []);

        Assert.Equal(
            [
                ("completed", "Completed"), ("disabled", "Disabled"), ("failed", "Failed"),
                ("missing", "NotInstalled"), ("timed-out", "TimedOut"), ("unscanned", "NotScanned"),
            ],
            snapshot.Managers.Select(manager => (manager.Name, manager.InstalledScan)));
        Assert.Equal("2026-11-15T10:00:00.0000000Z", Manager(snapshot, "completed").InstalledCompletedAt);
        Assert.Equal("2026-11-15T10:05:00.0000000Z", Manager(snapshot, "completed").UpdatesCompletedAt);
        Assert.All(
            snapshot.Managers.Where(manager => manager.Name != "completed"),
            manager =>
            {
                Assert.Null(manager.InstalledCompletedAt);
                Assert.Null(manager.UpdatesCompletedAt);
            });
        Assert.Equal("p", Assert.Single(snapshot.InstalledPackages).Id);
        Assert.False(snapshot.IsComplete);
    }

    [Fact]
    public void BeforeAnyScanEveryUsableManagerIsNotScanned()
    {
        var a = new SnapshotManager("a");
        var probing = new SnapshotManager("probing", found: false) { IsInitializing = true };
        // The probe threw: Found was never set, so the manager may well be installed.
        var unprobed = new SnapshotManager("unprobed", found: false, probed: false);
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a, new SnapshotManager("b", enabled: false), probing, unprobed], null, null, []);

        Assert.Equal(RemoteManagerScanState.NotScanned, Manager(snapshot, "a").InstalledScan);
        Assert.Equal(RemoteManagerScanState.Disabled, Manager(snapshot, "b").InstalledScan);
        Assert.Equal(RemoteManagerScanState.NotScanned, Manager(snapshot, "probing").InstalledScan);
        Assert.Equal(RemoteManagerScanState.NotScanned, Manager(snapshot, "unprobed").InstalledScan);
        Assert.False(snapshot.IsComplete);
        Assert.Empty(snapshot.InstalledPackages);
        Assert.Empty(snapshot.Updates);
    }

    [Fact]
    public void WhileAManagersPresenceIsUnknownTheLastScanDecidesItsState()
    {
        // A re-probe resets Found until it finishes; the scan that listed the manager still stands.
        var reprobing = new SnapshotManager("reprobing", found: false) { IsInitializing = true };
        var unprobed = new SnapshotManager("unprobed", found: false, probed: false);
        var unlisted = new SnapshotManager("unlisted", found: false) { IsInitializing = true };
        // Once absence is established, it wins over an older scan that listed the manager.
        var removed = new SnapshotManager("removed", found: false);
        var scan = new CompletedPackageScan(
            [Row(reprobing, "p", null), Row(unprobed, "q", null), Row(removed, "r", null)],
            Installed,
            new HashSet<IPackageManager> { reprobing, removed },
            FailedManagers: new Dictionary<IPackageManager, ManagerScanFailure> { [unprobed] = ManagerScanFailure.Failed });

        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [reprobing, unprobed, unlisted, removed], scan, Scan(Updated, [], reprobing, removed), []);

        Assert.Equal(RemoteManagerScanState.Completed, Manager(snapshot, "reprobing").InstalledScan);
        Assert.Equal("2026-11-15T10:05:00.0000000Z", Manager(snapshot, "reprobing").UpdatesCompletedAt);
        Assert.Equal(RemoteManagerScanState.Failed, Manager(snapshot, "unprobed").InstalledScan);
        Assert.Equal(RemoteManagerScanState.NotScanned, Manager(snapshot, "unlisted").InstalledScan);
        Assert.Equal(RemoteManagerScanState.NotInstalled, Manager(snapshot, "removed").InstalledScan);
        Assert.Null(Manager(snapshot, "removed").UpdatesCompletedAt);
        Assert.Equal("p", Assert.Single(snapshot.InstalledPackages).Id);
        Assert.False(snapshot.IsComplete);
    }

    [Fact]
    public void AScanThatMergedScopesDoesNotCompleteItsManagers()
    {
        var a = new SnapshotManager("a");
        var scan = new CompletedPackageScan(
            [Row(a, "p", "user")], Installed, new HashSet<IPackageManager> { a }, DistinguishesReportedScopes: false);

        var snapshot = IpcRemoteInventory.BuildSnapshot([a], scan, null, []);

        Assert.Equal(RemoteManagerScanState.Failed, Manager(snapshot, "a").InstalledScan);
        Assert.Empty(snapshot.InstalledPackages);
    }

    [Fact]
    public void ManagersKeepTheirDescriptionAndAreNamedLikeTheirPackages()
    {
        var a = new SnapshotManager("a");
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a],
            Scan(Installed, [Row(a, "p", null)], a),
            null,
            [new IpcRemoteManagerInfo { Name = "a", DisplayName = "Described", NotificationsSuppressed = true }]);

        var manager = Assert.Single(snapshot.Managers);
        Assert.Equal("Described", manager.DisplayName);
        Assert.True(manager.NotificationsSuppressed);
        Assert.Equal(manager.Name, Assert.Single(snapshot.InstalledPackages).Manager);
    }

    [Fact]
    public void EnabledAndReadyAgreeWithTheStateRatherThanAnEarlierDescription()
    {
        // The description was read before the managers were toggled.
        var disabled = new SnapshotManager("disabled", enabled: false);
        var enabled = new SnapshotManager("enabled", ready: false);
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [disabled, enabled],
            Scan(Installed, [Row(disabled, "p", null), Row(enabled, "q", null)], disabled, enabled),
            null,
            [
                new IpcRemoteManagerInfo { Name = "disabled", Enabled = true, Ready = true },
                new IpcRemoteManagerInfo { Name = "enabled", Enabled = false, Ready = true },
            ]);

        Assert.Equal(
            (false, RemoteManagerScanState.Disabled),
            (Manager(snapshot, "disabled").Enabled, Manager(snapshot, "disabled").InstalledScan));
        Assert.Equal(
            (true, false, RemoteManagerScanState.Completed),
            (Manager(snapshot, "enabled").Enabled, Manager(snapshot, "enabled").Ready, Manager(snapshot, "enabled").InstalledScan));
        Assert.Equal("q", Assert.Single(snapshot.InstalledPackages).Id);
    }

    [Fact]
    public void AManagerThatBecomesReadyAfterItsStateWasReadIsNotReportedReady()
    {
        var disabled = new SnapshotManager("disabled", enabled: false) { ReadyNow = true };
        var missing = new SnapshotManager("missing", found: false) { ReadyNow = true };
        var snapshot = IpcRemoteInventory.BuildSnapshot([disabled, missing], null, null, []);

        Assert.Equal(
            (false, false, RemoteManagerScanState.Disabled),
            (Manager(snapshot, "disabled").Enabled, Manager(snapshot, "disabled").Ready, Manager(snapshot, "disabled").InstalledScan));
        Assert.Equal(
            (true, false, RemoteManagerScanState.NotInstalled),
            (Manager(snapshot, "missing").Enabled, Manager(snapshot, "missing").Ready, Manager(snapshot, "missing").InstalledScan));
    }

    [Fact]
    public void DisabledAndMissingManagersAreNotExpectedAndTheirRowsAreDropped()
    {
        var a = new SnapshotManager("a");
        var disabled = new SnapshotManager("disabled", enabled: false);
        var missing = new SnapshotManager("missing", found: false);

        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a, disabled, missing],
            Scan(Installed, [Row(a, "p", null), Row(disabled, "q", null), Row(missing, "r", null)], a),
            null,
            []);

        Assert.Equal(RemoteManagerScanState.Completed, Manager(snapshot, "a").InstalledScan);
        Assert.Equal("p", Assert.Single(snapshot.InstalledPackages).Id);
    }

    [Fact]
    public void DisabledManagersKeepObservedSourcesWithoutExportingTheirPackages()
    {
        var enabled = new SnapshotManager("enabled");
        var disabled = new SnapshotManager("disabled", enabled: false);
        var installedSource = new ManagerSource(disabled, "observed-installed", new Uri("https://example.test/installed"));
        var updateSource = new ManagerSource(disabled, "observed-updates", new Uri("https://example.test/updates"));
        var installed = new Package("q", "q", "1.0", "1.0", installedSource, disabled);
        var update = new Package("q", "q", "1.0", "2.0", updateSource, disabled);

        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [enabled, disabled],
            Scan(Installed, [Row(enabled, "p", null), installed], enabled),
            Scan(Updated, [update]),
            []);

        Assert.NotNull(snapshot);
        Assert.Equal("p", Assert.Single(snapshot.InstalledPackages).Id);
        Assert.Empty(snapshot.Updates);
        Assert.Null(Manager(snapshot, "enabled").UpdatesCompletedAt);
        Assert.Contains(snapshot.Sources, source => source.Manager == "disabled" && source.Name == "observed-installed");
        Assert.Contains(snapshot.Sources, source => source.Manager == "disabled" && source.Name == "observed-updates");
        Assert.All(snapshot.Sources, source => Assert.Equal("", source.Url));
    }

    [Fact]
    public void InstalledRowsCarryTheScanEvidenceAndUpdatesDoNot()
    {
        var a = new SnapshotManager("winget");
        var entry = new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "{771FD6B0-FA20-440A-A002-3B3BAC16DC50}_is1");
        Package Evidenced(string? newVersion = null) =>
            new("p", "p", "1.0", newVersion ?? "1.0", a.DefaultSource, a)
            {
                InstalledEntry = entry,
                InstallLocation = "\"C:\\Users\\someone\\AppData\\Local\\Programs\\Microsoft VS Code\\\"",
            };

        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a], Scan(Installed, [Evidenced()], a), Scan(Updated, [Evidenced("2.0")], a), []);

        IpcPackageInfo row = Assert.Single(snapshot!.InstalledPackages);
        Assert.Equal(entry, row.InstalledEntry);
        Assert.Equal(@"C:\Users\someone\AppData\Local\Programs\Microsoft VS Code\", row.InstallLocation);
        IpcPackageInfo update = Assert.Single(snapshot.Updates);
        Assert.Null(update.InstalledEntry);
        Assert.Null(update.InstallLocation);
    }

    [Fact]
    public void EvidenceTheAgentCannotUseIsNotSent()
    {
        var winget = new SnapshotManager("winget");
        var pip = new SnapshotManager("pip");
        var entry = new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, "Git_is1");
        IPackage[] rows =
        [
            new Package("unc", "unc", "1.0", winget.DefaultSource, winget)
            {
                InstalledEntry = new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry64, new string('k', 256)),
                InstallLocation = @"\\server\share\app",
            },
            new Package("device", "device", "1.0", winget.DefaultSource, winget) { InstallLocation = @"\\?\C:\app" },
            new Package("requests", "requests", "1.0", pip.DefaultSource, pip) { InstalledEntry = entry },
        ];

        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [winget, pip], Scan(Installed, rows, winget, pip), null, []);

        Assert.All(snapshot!.InstalledPackages, row =>
        {
            Assert.Null(row.InstalledEntry);
            Assert.Null(row.InstallLocation);
        });
    }

    [Fact]
    public void ScopeDistinctInstallationsStaySeparateAndTakeTheirOwnUpdate()
    {
        var a = new SnapshotManager("a");
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a],
            Scan(Installed, [Row(a, "p", "user"), Row(a, "p", "machine")], a),
            Scan(Updated, [Row(a, "p", "machine", "1.0", "2.0")], a),
            []);

        Assert.NotNull(snapshot);
        Assert.Equal(IpcRemoteInventory.FormatUtc(Updated), Manager(snapshot, "a").UpdatesCompletedAt);
        Assert.Equal(2, snapshot.InstalledPackages.Count);
        var user = snapshot.InstalledPackages.Single(row => row.ReportedScope == "user");
        var machine = snapshot.InstalledPackages.Single(row => row.ReportedScope == "machine");
        Assert.Equal("", user.NewVersion);
        Assert.False(user.IsUpgradable);
        Assert.Equal("2.0", machine.NewVersion);
        Assert.True(machine.IsUpgradable);
    }

    [Fact]
    public void UnscopedUpdateIsAttributedOnlyToALoneInstallation()
    {
        var a = new SnapshotManager("a");
        var lone = IpcRemoteInventory.BuildSnapshot(
            [a], Scan(Installed, [Row(a, "p", "user")], a), Scan(Updated, [Row(a, "p", null, "1.0", "2.0")], a), []);
        var two = IpcRemoteInventory.BuildSnapshot(
            [a],
            Scan(Installed, [Row(a, "p", "user"), Row(a, "p", "machine")], a),
            Scan(Updated, [Row(a, "p", null, "1.0", "2.0")], a),
            []);
        var unscopedAndScoped = IpcRemoteInventory.BuildSnapshot(
            [a],
            Scan(Installed, [Row(a, "p", null), Row(a, "p", "user")], a),
            Scan(Updated, [Row(a, "p", null, "1.0", "2.0")], a),
            []);

        Assert.Equal("2.0", Assert.Single(lone!.InstalledPackages).NewVersion);
        Assert.All(two!.InstalledPackages, row => Assert.Equal("", row.NewVersion));
        Assert.All(unscopedAndScoped!.InstalledPackages, row => Assert.Equal("", row.NewVersion));
    }

    [Fact]
    public void UpdatesAreSentOnlyForManagersWhoseUpdateScanCompleted()
    {
        var a = new SnapshotManager("a");
        var b = new SnapshotManager("b");
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a, b],
            Scan(Installed, [Row(a, "p", null), Row(b, "q", null)], a, b),
            Scan(Updated, [Row(a, "p", null, "1.0", "2.0"), Row(b, "q", null, "1.0", "2.0")], a),
            []);

        Assert.Equal("a", Assert.Single(snapshot.Updates).Manager);
        Assert.Equal("2.0", snapshot.InstalledPackages.Single(row => row.Id == "p").NewVersion);
        Assert.Equal("", snapshot.InstalledPackages.Single(row => row.Id == "q").NewVersion);
        Assert.NotNull(Manager(snapshot, "a").UpdatesCompletedAt);
        Assert.Null(Manager(snapshot, "b").UpdatesCompletedAt);
        Assert.False(snapshot.IsComplete);
    }

    [Fact]
    public void TheInventoryIsCompleteWhenEveryEnabledInstalledManagerCompletedBothScans()
    {
        var a = new SnapshotManager("a");
        var b = new SnapshotManager("b");
        var snapshot = IpcRemoteInventory.BuildSnapshot(
            [a, b, new SnapshotManager("disabled", enabled: false), new SnapshotManager("missing", found: false)],
            Scan(Installed, [Row(a, "p", null), Row(b, "q", null)], a, b),
            Scan(Updated, [Row(a, "p", null, "1.0", "2.0")], a, b),
            []);

        Assert.True(snapshot.IsComplete);
    }

    private sealed class SnapshotBackend(RemoteInventorySnapshot? snapshot, bool listingFails = false) : IAgentRegistrationBackend
    {
        public RemoteInventorySnapshot? TryGetInventorySnapshot() =>
            listingFails ? throw new InvalidOperationException("The managers could not be listed.") : snapshot;
        public string? FindManagerId(ManagerName manager) => throw new NotSupportedException();
        public RemoteSourceResolution ResolveSource(string managerId, string sourceName) =>
            throw new NotSupportedException();
        public bool IsOnlyInstalledRow(string managerId, string packageId, string reportedScope) =>
            throw new NotSupportedException();
        public bool IsManagerEnabled(string managerId) => throw new NotSupportedException();
        public Task<RemoteGrantDelivery> SubmitGrantAsync(
            RemoteGrantPlan plan, string grant, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> RescanInventoryAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public bool RefreshInstalledInventory() => throw new NotSupportedException();
    }

    /// <summary>
    /// The GetInventorySnapshot responses for a representative machine, kept in
    /// Fixtures/AgentInterop so the Agent's interop tests can cite them. Set
    /// UNIGETUI_REGENERATE_FIXTURES=1 to rewrite them after an intended change.
    /// </summary>
    [Theory]
    [InlineData("inventory-snapshot-response.json", "complete")]
    [InlineData("inventory-snapshot-response-no-update-scan.json", "no-update-scan")]
    [InlineData("inventory-snapshot-response-partial.json", "partial")]
    [InlineData("inventory-snapshot-response-unavailable.json", "unavailable")]
    public async Task InventorySnapshotResponsesMatchTheInteropFixtures(string fixture, string state)
    {
        var winget = new SnapshotManager("winget");
        var winps = new SnapshotManager("winps");
        var pwsh = new SnapshotManager("pwsh");
        var dotnet = new SnapshotManager("dotnet-tool");
        var pip = new SnapshotManager("pip");
        var cargo = new SnapshotManager("cargo", enabled: false, ready: false);
        IPackageManager[] managers = [winget, winps, pwsh, dotnet, pip, cargo];
        IPackageManager[] scanned = [winget, winps, pwsh, dotnet, pip];
        bool partial = state == "partial";

        var completed = new DateTime(2026, 11, 15, 13, 20, 5, DateTimeKind.Utc).AddTicks(1234567);
        // In the partial scan, Windows PowerShell's listing failed and pip's timed out after
        // listing some rows, which are not sent.
        var installed = new CompletedPackageScan(
            [
                Row(winget, "7zip.7zip", null, "24.08"),
                Row(dotnet, "dotnet-ef", null, "9.0.0"),
                Row(winget, "Git.Git", "user", "2.47.0"),
                Row(winget, "Git.Git", "machine", "2.46.0"),
                Row(pwsh, "Pester", "user", "5.6.1"),
                Row(winps, "PSReadLine", null, "2.0.0"),
                Row(pip, "requests", "machine", "2.32.3"),
            ],
            completed,
            (partial ? [winget, pwsh, dotnet] : scanned).ToHashSet(),
            FailedManagers: partial
                ? new Dictionary<IPackageManager, ManagerScanFailure>
                {
                    [winps] = ManagerScanFailure.Failed,
                    [pip] = ManagerScanFailure.TimedOut,
                }
                : null);
        var updates = Scan(
            completed.AddMinutes(2),
            [Row(dotnet, "dotnet-ef", null, "9.0.0", "10.0.0"), Row(winget, "Git.Git", "machine", "2.46.0", "2.47.1")],
            partial ? [winget] : scanned);
        IpcRemoteManagerInfo[] info = managers
            .Select(manager => new IpcRemoteManagerInfo
            {
                Name = manager.Name,
                DisplayName = manager.DisplayName,
                Enabled = manager.IsEnabled(),
                Ready = manager.IsReady(),
            })
            .ToArray();

        RemoteInventorySnapshot? snapshot = state == "unavailable"
            ? null
            : IpcRemoteInventory.BuildSnapshot(managers, installed, state == "no-update-scan" ? null : updates, info);
        // Unavailable: listing the managers failed, the only way no snapshot is produced.
        byte[] response = await new AgentRequestDispatcher(new SnapshotBackend(snapshot, listingFails: snapshot is null))
            .HandleAsync("11111111-2222-3333-4444-555555555555", "GetInventorySnapshot", default);

        AssertMatchesFixture(fixture, JsonNode.Parse(response)!);
    }

    private static void AssertMatchesFixture(string name, JsonNode actual, [CallerFilePath] string here = "")
    {
        string path = Path.Combine(Path.GetDirectoryName(here)!, "Fixtures", "AgentInterop", name);
        if (Environment.GetEnvironmentVariable("UNIGETUI_REGENERATE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            File.WriteAllText(path, actual.ToJsonString(options).ReplaceLineEndings("\n") + "\n");
        }

        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), actual),
            $"{name} no longer matches the response UniGetUI sends.");
    }

    [Fact]
    public void OnlyInstalledRowRequiresOneInstallationWithTheReportedScope()
    {
        var a = new SnapshotManager("a");
        string managerId = IpcManagerSettingsApi.GetPublicManagerId(a);
        IPackage[] one = [Row(a, "p", null), Row(a, "other", "user")];
        IPackage[] two = [Row(a, "p", "user"), Row(a, "p", "machine")];

        Assert.True(IpcRemoteInventory.IsOnlyInstalledRow(one, managerId, "p", ""));
        Assert.False(IpcRemoteInventory.IsOnlyInstalledRow(one, managerId, "p", "user"));
        Assert.False(IpcRemoteInventory.IsOnlyInstalledRow(one, managerId, "P", ""));
        Assert.False(IpcRemoteInventory.IsOnlyInstalledRow(one, "b", "p", ""));
        Assert.False(IpcRemoteInventory.IsOnlyInstalledRow(two, managerId, "p", "user"));
        Assert.False(IpcRemoteInventory.IsOnlyInstalledRow([], managerId, "p", ""));
    }
}
