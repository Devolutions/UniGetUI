using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class CargoDetailsProvenanceTests : IDisposable
{
    private const string Id = "collision-tool";
    private const string Checksum = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly string ManifestPath = CargoTestRegistry.CratePath(Id);
    private static readonly string VersionPath = CargoTestRegistry.VersionPath(Id, "1.2.3");
    private static readonly string IndexPath = CargoTestRegistry.IndexPath(Id);
    private readonly CargoTestSandbox _sandbox = new();
    private readonly Cargo _manager = new FixtureCargo();
    private readonly CargoTestRegistry _registry = new();

    public CargoDetailsProvenanceTests()
    {
        _registry.Crate(Id, maxStable: "2.1.0", newest: "2.1.0", """
            "description":"Public crates.io package, unrelated to the same-id foreign package.",
            "homepage":"https://publisher.test/collision-tool",
            """, """["cli","rust"]""",
            """[{"category":"Command-line utilities","description":"CLI tools","id":"command-line-utilities"}]""");
        _registry.Version(Id, "1.2.3", Checksum, """
            "crate_size":4096,"license":"MIT","published_by":{"name":"Fixture Publisher"},
            "created_at":"2026-09-01T12:00:00Z","updated_at":"2026-10-20T12:00:00Z",
            """);
        _registry.Version(Id, "2.1.0");
        _registry.Index(Id, CargoTestRegistry.IndexLine("1.0.0"), CargoTestRegistry.IndexLine("1.2.3"),
            CargoTestRegistry.IndexLine("2.1.0", pubtime: "2026-12-14T08:00:00Z"),
            CargoTestRegistry.IndexLine("1.2.4", yanked: true));
        _manager.Initialize();
        // The public wrappers return early for an unready manager. Prove these tests
        // reach Cargo's provider rather than passing because initialization was skipped.
        Assert.True(_manager.IsReady());
    }

    public void Dispose()
    {
        _registry.Dispose();
        _sandbox.Dispose();
    }

    [Theory]
    [InlineData("git")]
    [InlineData("path")]
    [InlineData("private-registry")]
    public void ForeignSourcesCannotReceiveCratesIoDetailsOrSourceDownloadMetadata(string sourceKind)
    {
        var foreign = new PackageDetails(Package(ForeignSource(sourceKind)));
        _manager.DetailsHelper.GetDetails(foreign);

        AssertNoCratesIoMetadata(foreign);
        Assert.Empty(_registry.RequestPaths);

        // The same identifier really exists in the fixture registry. Warming its
        // cache must not allow the foreign package to inherit its download metadata.
        var registry = new PackageDetails(Package());
        _manager.DetailsHelper.GetDetails(registry);
        Assert.Equal("1.2.3", registry.Version);
        Assert.Equal(Checksum, registry.InstallerHash);
        Assert.Equal([ManifestPath, VersionPath], _registry.RequestPaths);

        _manager.DetailsHelper.GetDetails(foreign);
        AssertNoCratesIoMetadata(foreign);
        Assert.Equal([ManifestPath, VersionPath], _registry.RequestPaths);
    }

    [Theory]
    [InlineData("git")]
    [InlineData("path")]
    [InlineData("private-registry")]
    public void ForeignSourcesCannotReceiveCratesIoVersionCatalogs(string sourceKind)
    {
        var foreign = Package(ForeignSource(sourceKind));
        Assert.Empty(_manager.DetailsHelper.GetVersions(foreign));
        Assert.Empty(_registry.RequestPaths);

        Assert.Equal(["2.1.0", "1.2.4", "1.2.3", "1.0.0"], _manager.DetailsHelper.GetVersions(Package()));
        Assert.Equal([IndexPath], _registry.RequestPaths);

        Assert.Empty(_manager.DetailsHelper.GetVersions(foreign));
        Assert.Equal([IndexPath], _registry.RequestPaths);
    }

    [Fact]
    public void CratesIoDetailsUseSelectedVersionSourceUrlAndChecksum()
    {
        var details = new PackageDetails(Package());
        _manager.DetailsHelper.GetDetails(details);

        Assert.Equal("1.2.3", details.Version);
        Assert.Equal("Source", details.InstallerType);
        Assert.Equal("https://crates.io/api/v1/crates/collision-tool/1.2.3/download",
            details.InstallerUrl?.AbsoluteUri);
        Assert.Equal(Checksum, details.InstallerHash);
        Assert.Equal(4096, details.InstallerSize);
        Assert.Equal(new Uri($"{_registry.BaseUrl}/api/v1/crates/{Id}"), details.ManifestUrl);
        Assert.Equal("Public crates.io package, unrelated to the same-id foreign package.", details.Description);
        Assert.Equal("Fixture Publisher", details.Author);
        Assert.Equal("Fixture Publisher", details.Publisher);
        Assert.Equal("MIT", details.License);
        Assert.Equal("https://publisher.test/collision-tool", details.HomepageUrl?.AbsoluteUri);
        Assert.Equal("2026-09-01T12:00:00Z", details.UpdateDate);
        Assert.Equal(["cli", "rust", "Command-line utilities"], details.Tags);
        Assert.Equal([ManifestPath, VersionPath], _registry.RequestPaths);
    }

    [Fact]
    public void UpdateRowsAreDatedByTheOfferedVersion()
    {
        var update = new PackageBuilder().WithManager(_manager).WithId(Id).WithVersion("1.2.3")
            .WithNewVersion("2.1.0").WithSource(_manager.DefaultSource).Build();
        Assert.True(update.IsUpgradable);

        var details = new PackageDetails(update);
        _manager.DetailsHelper.GetDetails(details);

        Assert.Equal("1.2.3", details.Version);
        Assert.Equal("2026-12-14T08:00:00Z", details.UpdateDate);
    }

    [Fact]
    public void CratesIoVersionCatalogListsIndexVersionsNewestFirst()
    {
        Assert.Equal(["2.1.0", "1.2.4", "1.2.3", "1.0.0"], _manager.DetailsHelper.GetVersions(Package()));
        Assert.Equal([IndexPath], _registry.RequestPaths);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(503)]
    public void DetailsKeepTheCrateInformationWhenTheVersionRequestFails(int versionStatus)
    {
        _registry.Respond(VersionPath, versionStatus, "{}");
        var details = new PackageDetails(Package());
        _manager.DetailsHelper.GetDetails(details);

        Assert.Equal("https://publisher.test/collision-tool", details.HomepageUrl?.AbsoluteUri);
        Assert.Equal(["cli", "rust", "Command-line utilities"], details.Tags);
        Assert.Equal("Public crates.io package, unrelated to the same-id foreign package.", details.Description);
        Assert.Null(details.InstallerHash);
    }

    [Theory]
    [InlineData(200, "2026-12-14T08:00:00Z")]
    [InlineData(503, null)]
    public void UpdateDetailsDateTheOfferedVersionAndSurviveAnIndexFailure(int indexStatus, string? expectedDate)
    {
        if (indexStatus != 200)
            _registry.Respond(IndexPath, indexStatus, "unavailable");
        var details = new PackageDetails(new Package(Id, Id, "1.2.3", "2.1.0", _manager.DefaultSource, _manager));
        _manager.DetailsHelper.GetDetails(details);

        Assert.Equal(expectedDate, details.UpdateDate);
        Assert.Equal("1.2.3", details.Version);
        Assert.Equal(Checksum, details.InstallerHash);
    }

    [Theory]
    [InlineData("2.1.0", true)]
    [InlineData("1.2.4", false)]
    [InlineData("9.9.9", false)]
    public void OnlyPublishedVersionsThatAreNotYankedAreEligibleUpdateTargets(string version, bool expected)
    {
        Assert.Equal(expected, ((FixtureCargo)_manager).IsEligible(Package(), version));
        Assert.Equal([IndexPath], _registry.RequestPaths);
    }

    private Package Package(IManagerSource? source = null) =>
        new PackageBuilder().WithManager(_manager).WithId(Id).WithVersion("1.2.3")
            .WithSource(source ?? _manager.DefaultSource).Build();

    private IManagerSource ForeignSource(string sourceKind)
    {
        string url = sourceKind switch
        {
            "git" => "https://github.com/private-owner/collision-tool#deadbeef",
            "path" => new Uri(_sandbox.PathFor("local-collision-tool")).AbsoluteUri,
            _ => "https://private.test/index",
        };
        string name = sourceKind switch
        {
            "git" => "git+" + url,
            "path" => _sandbox.PathFor("local-collision-tool"),
            _ => "registry+" + url,
        };
        return new SourceBuilder().WithManager(_manager).WithName(name).WithUrl(url).Build();
    }

    private static void AssertNoCratesIoMetadata(PackageDetails details)
    {
        Assert.Null(details.Version);
        Assert.Null(details.Description);
        Assert.Null(details.ManifestUrl);
        Assert.Null(details.InstallerType);
        Assert.Null(details.InstallerUrl);
        Assert.Null(details.InstallerHash);
        Assert.Equal(0, details.InstallerSize);
        Assert.Empty(details.Tags);
    }

    // Keep the actual Cargo details provider and public readiness checks, but never
    // launch a process or depend on a locally installed Cargo executable.
    private sealed class FixtureCargo : Cargo
    {
        internal bool? IsEligible(IPackage package, string version) => IsEligibleUpdateTarget(package, version);

        protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
        {
            found = true;
            path = "cargo-not-launched-by-details-tests";
            callArguments = "";
        }

        protected override void _loadManagerVersion(out string version) => version = "1.99.0-fixture";
    }
}
