using UniGetUI.Interface;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public sealed class IpcUpgradableSnapshotTests : IDisposable
{
    private readonly UpgradablePackagesLoader _previousUpgradable = UpgradablePackagesLoader.Instance;

    public void Dispose() => UpgradablePackagesLoader.Instance = _previousUpgradable;

    private sealed class TestUpgradableLoader(IReadOnlyList<IPackageManager> managers)
        : UpgradablePackagesLoader(managers)
    {
        public Func<IPackageManager, IReadOnlyList<IPackage>> Updates { get; set; } = _ => [];
        public bool FailListing { get; set; }

        protected override bool WillQueryAnyManager() => false;

        protected override Task WhenAddingPackage(IPackage package) => Task.CompletedTask;

        protected override Task<bool> IsPackageValid(IPackage package) => Task.FromResult(true);

        protected override IReadOnlyList<IPackage> LoadPackagesFromManager(IPackageManager manager) =>
            Updates(manager);

        protected override IReadOnlyList<IPackage> LoadPackagesFromManager(
            IPackageManager manager,
            out bool failed
        )
        {
            failed = FailListing;
            return Updates(manager);
        }
    }

    private static Package Update(IPackageManager manager, string newVersion) =>
        new("Probe", "probe", "1.0", newVersion, manager.DefaultSource, manager, null);

    [Fact]
    public async Task RefreshReturnsTheListOfAScanStartedAfterTheCall()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]);
        string offered = "2.0";
        loader.Updates = m => [Update(m, offered)];
        await loader.ReloadPackages();

        offered = "3.0";

        Assert.Equal("2.0", Assert.Single(IpcPackageApi.ListUpgradablePackages()).NewVersion);
        Assert.Equal("3.0", Assert.Single(await IpcPackageApi.RefreshUpgradablePackagesAsync()).NewVersion);
        Assert.Equal("3.0", Assert.Single(IpcPackageApi.ListUpgradablePackages()).NewVersion);
    }

    [Fact]
    public async Task RefreshLoadIsListingOnlySoItStartsNoAutomaticUpdates()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]);
        loader.Updates = m => [Update(m, "2.0")];
        await loader.ReloadPackages();
        var finishedLoads = new List<bool>();
        loader.FinishedLoading += (_, e) => finishedLoads.Add(e.ListingOnly);

        await IpcPackageApi.RefreshUpgradablePackagesAsync();

        Assert.Equal([true], finishedLoads);
    }

    [Fact]
    public async Task RefreshAsksAManagerTheScanSkippedInsideTheListingOnlyScope()
    {
        var listed = new RemoteInventorySnapshotTests.SnapshotManager("listed");
        var late = new RemoteInventorySnapshotTests.SnapshotManager("late");
        var scopes = new List<bool>();
        late.AvailableUpdates = () =>
        {
            scopes.Add(PackageListingScope.IsListingOnly);
            return [];
        };
        var loader = new TestUpgradableLoader([listed]);
        await loader.ReloadPackages();

        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, null, _ => [late], listingOnly: true));
        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, null, _ => [late]));

        Assert.Equal([true, false], scopes);
        Assert.False(PackageListingScope.IsListingOnly);
    }

    [Fact]
    public void RefreshReadOfAnUnloadedListStartsAListingOnlyLoad()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]);
        loader.Updates = m => [Update(m, "2.0")];
        var finishedLoads = new List<bool>();
        loader.FinishedLoading += (_, e) => finishedLoads.Add(e.ListingOnly);

        Assert.Single(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, null, _ => [manager], listingOnly: true));

        Assert.Equal([true], finishedLoads);
    }

    [Fact]
    public async Task AManagerReinitializedAfterTheScanIsAskedDirectlyUntilTheNextScan()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]);
        await loader.ReloadPackages();
        Assert.Empty(IpcPackageApi.ManagersMissingFromLastScan(loader.LastCompletedScan, [manager]));

        IpcPackageApi.ForgetLastScanOf(manager);

        Assert.Equal([manager], IpcPackageApi.ManagersMissingFromLastScan(loader.LastCompletedScan, [manager]));
        Assert.Throws<NotSupportedException>(
            () => IpcPackageApi.GetUpgradablePackagesSnapshot(loader, "a", _ => [manager])
        );

        await loader.ReloadPackages();

        Assert.Empty(IpcPackageApi.ManagersMissingFromLastScan(loader.LastCompletedScan, [manager]));
        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, "a", _ => [manager]));
    }

    [Fact]
    public async Task EmptyListOfAManagerTheScanListedIsReturnedWithoutAskingItDirectly()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]);
        loader.Updates = m => [Update(m, "2.0")];
        await loader.ReloadPackages();
        Assert.Single(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, null, _ => [manager]));

        loader.Updates = _ => [];
        await loader.ReloadPackages();

        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, null, _ => [manager]));
        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, "a", _ => [manager]));
    }

    [Fact]
    public async Task EmptyListAfterAPartlyFailedScanIsReturnedWithoutAskingTheManagerDirectly()
    {
        var manager = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var loader = new TestUpgradableLoader([manager]) { FailListing = true };
        await loader.ReloadPackages();

        Assert.True(loader.LastLoadReportedFailures);
        Assert.Empty(IpcPackageApi.GetUpgradablePackagesSnapshot(loader, "a", _ => [manager]));
    }

    [Fact]
    public async Task AManagerTheScanDidNotListIsAskedDirectly()
    {
        var listed = new RemoteInventorySnapshotTests.SnapshotManager("listed");
        var late = new RemoteInventorySnapshotTests.SnapshotManager("late", ready: false);
        var loader = new TestUpgradableLoader([listed, late]);
        await loader.ReloadPackages();

        Assert.Throws<NotSupportedException>(
            () => IpcPackageApi.GetUpgradablePackagesSnapshot(loader, "late", _ => [late])
        );
    }

    [Fact]
    public async Task ManagersListedByTheLastScanAreNotScannedDirectly()
    {
        var listed = new RemoteInventorySnapshotTests.SnapshotManager("listed");
        var failing = new RemoteInventorySnapshotTests.SnapshotManager("failing");
        var unlisted = new RemoteInventorySnapshotTests.SnapshotManager("unlisted");

        var loader = new TestUpgradableLoader([listed]);
        await loader.ReloadPackages();
        var failingLoader = new TestUpgradableLoader([failing]) { FailListing = true };
        await failingLoader.ReloadPackages();

        Assert.Empty(loader.Packages);
        Assert.Equal(
            [unlisted],
            IpcPackageApi.ManagersMissingFromLastScan(loader.LastCompletedScan, [listed, unlisted])
        );
        Assert.True(failingLoader.LastLoadReportedFailures);
        Assert.Empty(IpcPackageApi.ManagersMissingFromLastScan(failingLoader.LastCompletedScan, [failing]));
    }

    [Fact]
    public void EveryManagerIsScannedDirectlyWithoutACompletedScan()
    {
        var a = new RemoteInventorySnapshotTests.SnapshotManager("a");
        var b = new RemoteInventorySnapshotTests.SnapshotManager("b");

        Assert.Equal([a, b], IpcPackageApi.ManagersMissingFromLastScan(null, [a, b]));
    }

    [Fact]
    public async Task AManagerNotReadyDuringTheScanIsScannedDirectly()
    {
        var late = new RemoteInventorySnapshotTests.SnapshotManager("late", ready: false);
        var loader = new TestUpgradableLoader([late]);
        await loader.ReloadPackages();

        Assert.Equal([late], IpcPackageApi.ManagersMissingFromLastScan(loader.LastCompletedScan, [late]));
    }

    [Theory]
    [InlineData(new string[] { }, false)]
    [InlineData(new[] { "--refresh" }, true)]
    [InlineData(new[] { "--refresh", "--manager", "winget" }, true)]
    [InlineData(new[] { "--manager", "winget", "--refresh", "true" }, true)]
    [InlineData(new[] { "--refresh", "false" }, false)]
    [InlineData(new[] { "--refresh", "False", "--manager", "winget" }, false)]
    public void RefreshFlagAcceptsABareFlagOrABoolean(string[] args, bool expected)
    {
        Assert.Equal(expected, IpcCliCommandRunner.GetFlagArgument(args, "--refresh"));
    }

    [Fact]
    public void RefreshFlagRejectsAValueThatIsNotABoolean()
    {
        Assert.Throws<InvalidOperationException>(
            () => IpcCliCommandRunner.GetFlagArgument(["--refresh", "yes"], "--refresh")
        );
    }
}
