using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class CargoClientTests : IDisposable
{
    public void Dispose()
    {
        CratesIOClient.TEST_ApiUrlOverride = null;
        CratesIOClient.TEST_IndexUrlOverride = null;
        CratesIOClient.InvalidateCache();
    }

    [Fact]
    public void GetManifest_ReturnsManifestAndResolvedUri()
    {
        using var server = new TestHttpServer(request =>
        {
            return request.Url?.AbsolutePath switch
            {
                "/api/v1/crates/ripgrep" => (
                    200,
                    """
                    {
                      "crate": {
                        "max_stable_version": "14.1.0",
                        "max_version": "14.1.0",
                        "name": "ripgrep",
                        "newest_version": "14.1.0"
                      },
                      "versions": null
                    }
                    """,
                    "application/json"
                ),
                _ => (404, string.Empty, "application/json"),
            };
        });
        CratesIOClient.TEST_ApiUrlOverride = $"{server.BaseUri.AbsoluteUri.TrimEnd('/')}/api/v1";

        var (uri, manifest) = CratesIOClient.GetManifest("ripgrep");

        Assert.Equal($"{server.BaseUri.AbsoluteUri.TrimEnd('/')}/api/v1/crates/ripgrep", uri.ToString());
        Assert.Equal("ripgrep", manifest.crate.name);
        Assert.Equal("14.1.0", manifest.crate.max_stable_version);
        Assert.Equal([CargoTestRegistry.CratePath("ripgrep")], server.RequestPaths);
    }

    [Fact]
    public void GetManifestVersion_ReturnsWrappedVersion()
    {
        using var server = new TestHttpServer(request =>
        {
            return request.Url?.AbsolutePath switch
            {
                "/api/v1/crates/ripgrep/14.1.0" => (
                    200,
                    """
                    {
                      "version": {
                        "checksum": "abc",
                        "dl_path": "/api/v1/crates/ripgrep/14.1.0/download",
                        "num": "14.1.0",
                        "yanked": false
                      }
                    }
                    """,
                    "application/json"
                ),
                _ => (404, string.Empty, "application/json"),
            };
        });
        CratesIOClient.TEST_ApiUrlOverride = $"{server.BaseUri.AbsoluteUri.TrimEnd('/')}/api/v1";

        var version = CratesIOClient.GetManifestVersion("ripgrep", "14.1.0");

        Assert.Equal("14.1.0", version.num);
    }

    [Fact]
    public void GetManifest_ThrowsWhenResponseContainsNullCrate()
    {
        using var server = new TestHttpServer(request =>
        {
            return request.Url?.AbsolutePath switch
            {
                "/api/v1/crates/ripgrep" => (200, """{"crate":null}""", "application/json"),
                _ => (404, string.Empty, "application/json"),
            };
        });
        CratesIOClient.TEST_ApiUrlOverride = $"{server.BaseUri.AbsoluteUri.TrimEnd('/')}/api/v1";

        Assert.Throws<NullResponseException>(() => CratesIOClient.GetManifest("ripgrep"));
    }

    [Fact]
    public void SelectUpdateChoosesHighestStableNonYankedVersionRegardlessOfOrder()
    {
        CargoIndexVersion[] versions =
        [
            CargoTestData.IndexVersion("9.0.0", yanked: true),
            CargoTestData.IndexVersion("2.0.0-beta.1"),
            CargoTestData.IndexVersion("1.4.0"),
            CargoTestData.IndexVersion("1.2.4"),
            CargoTestData.IndexVersion("invalid"),
            CargoTestData.IndexVersion("1.3.0"),
        ];
        Assert.Equal("1.4.0", CratesIOClient.SelectUpdate(versions, "1.2.3")?.vers);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.2.3+build.5")]
    [InlineData("2.0.0")]
    public void SelectUpdateNeverOffersEqualBuildMetadataOrDowngrades(string installed)
    {
        CargoIndexVersion[] versions =
        [
            CargoTestData.IndexVersion("1.2.2"),
            CargoTestData.IndexVersion("1.2.3+build.99"),
            CargoTestData.IndexVersion("3.0.0-alpha.1"),
            CargoTestData.IndexVersion("9.0.0", yanked: true),
        ];
        Assert.Null(CratesIOClient.SelectUpdate(versions, installed));
        Assert.Null(CratesIOClient.SelectUpdate([], installed));
    }

    [Fact]
    public void SelectUpdatePromotesPrereleaseToStableAndRejectsInvalidInstalledVersion()
    {
        CargoIndexVersion[] versions = [CargoTestData.IndexVersion("1.2.3")];
        Assert.Equal("1.2.3", CratesIOClient.SelectUpdate(versions, "1.2.3-rc.1")?.vers);
        Assert.Contains("Invalid installed Cargo version",
            Assert.Throws<InvalidDataException>(() => CratesIOClient.SelectUpdate(versions, "invalid")).Message);
    }

    [Fact]
    public void ManifestCacheAvoidsDuplicateRequestsAndManagerSuccessInvalidatesIt()
    {
        using var server = new TestHttpServer(_ => (200, """
            {"crate":{"name":"tool","max_stable_version":"1.2.3","max_version":"1.2.3","newest_version":"1.2.3"}}
            """, "application/json"));
        CratesIOClient.TEST_ApiUrlOverride = server.BaseUri.AbsoluteUri.TrimEnd('/') + "/api/v1";
        Assert.Equal("1.2.3", CratesIOClient.GetManifest("tool").Item2.crate.newest_version);
        Assert.Equal("1.2.3", CratesIOClient.GetManifest("tool").Item2.crate.newest_version);
        Assert.Equal([CargoTestRegistry.CratePath("tool")], server.RequestPaths);
        var manager = new Cargo();
        var package = new Infrastructure.Builders.PackageBuilder().WithManager(manager).WithId("tool").Build();
        Assert.Equal(Enums.OperationVeredict.Success,
            manager.OperationHelper.GetResult(package, Enums.OperationType.Install, [], 0));
        Assert.Equal("1.2.3", CratesIOClient.GetManifest("tool").Item2.crate.newest_version);
        Assert.Equal([CargoTestRegistry.CratePath("tool"), CargoTestRegistry.CratePath("tool")], server.RequestPaths);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public void ApiErrorsPropagateAndAreNotCachedAsSuccessfulNoUpdateResults(int status)
    {
        using var server = new TestHttpServer(_ => (status, "unavailable", "text/plain"));
        CratesIOClient.TEST_ApiUrlOverride = server.BaseUri.AbsoluteUri.TrimEnd('/') + "/api/v1";
        for (int request = 0; request < 2; request++)
        {
            var error = Assert.Throws<HttpRequestException>(() => CratesIOClient.GetManifest("tool"));
            Assert.Equal((System.Net.HttpStatusCode)status, error.StatusCode);
        }
        Assert.Equal([CargoTestRegistry.CratePath("tool"), CargoTestRegistry.CratePath("tool")], server.RequestPaths);
    }

    [Theory]
    [InlineData("a", "1/a")]
    [InlineData("ab", "2/ab")]
    [InlineData("abc", "3/a/abc")]
    [InlineData("just", "ju/st/just")]
    [InlineData("Cargo-Binstall", "ca/rg/cargo-binstall")]
    public void IndexPathsFollowTheCargoLayout(string id, string expected) =>
        Assert.Equal(expected, CratesIOClient.GetIndexPath(id));

    [Fact]
    public void UnchangedIndexFilesAreRevalidatedInsteadOfDownloadedAgain()
    {
        using var registry = new CargoTestRegistry();
        registry.Index("tool", CargoTestRegistry.IndexLine("1.2.3"));

        Assert.Equal("1.2.3", Assert.Single(CratesIOClient.GetIndexVersions("tool")).vers);
        CratesIOClient.GetIndexVersions("tool");
        Assert.Equal([null], registry.RevalidationTags);

        CratesIOClient.InvalidateCache();
        Assert.Equal("1.2.3", Assert.Single(CratesIOClient.GetIndexVersions("tool")).vers);
        CratesIOClient.GetIndexVersions("tool");
        Assert.Equal([null, registry.ETag], registry.RevalidationTags);
    }

    [Fact]
    public void ChangedIndexFilesReplaceTheCachedVersions()
    {
        string tag = $"\"{Guid.NewGuid():N}\"";
        string body = CargoTestRegistry.IndexLine("1.0.0");
        using var server = new TestHttpServer(_ => (200, body, "text/plain"),
            responseHeaders: new Dictionary<string, string> { ["ETag"] = tag });
        CratesIOClient.TEST_IndexUrlOverride = server.BaseUri.AbsoluteUri.TrimEnd('/');
        Assert.Equal(["1.0.0"], CratesIOClient.GetIndexVersions("tool").Select(v => v.vers));

        body += "\n" + CargoTestRegistry.IndexLine("1.1.0");
        CratesIOClient.InvalidateCache();

        Assert.Equal(["1.0.0", "1.1.0"], CratesIOClient.GetIndexVersions("tool").Select(v => v.vers));
    }

    [Fact]
    public void AnUnreadableIndexEntryDoesNotHideTheOthers()
    {
        using var registry = new CargoTestRegistry();
        registry.Index("tool", CargoTestRegistry.IndexLine("1.0.0"), "{\"vers\":", "{\"yanked\":false}",
            "", CargoTestRegistry.IndexLine("1.1.0", yanked: true) + "\r");

        var versions = CratesIOClient.GetIndexVersions("tool");

        Assert.Equal([("1.0.0", false), ("1.1.0", true)], versions.Select(v => (v.vers, v.yanked)));
    }

    [Fact]
    public void AnIndexResponseWithoutVersionsIsAnErrorRatherThanNoUpdates()
    {
        using var registry = new CargoTestRegistry();
        registry.Respond(CargoTestRegistry.IndexPath("tool"), 200, "<html>Sign in to this network</html>");
        Assert.Throws<NullResponseException>(() => CratesIOClient.GetIndexVersions("tool"));
    }

    [Fact]
    public void IndexFilesMayExceedTheApiResponseLimit()
    {
        using var registry = new CargoTestRegistry();
        string padding = new('x', 64 * 1024);
        registry.Index("tool", [.. Enumerable.Range(0, 80).Select(i =>
            $$"""{"name":"tool","vers":"1.{{i}}.0","features":{"a":["{{padding}}"]},"yanked":false}""")]);

        var versions = CratesIOClient.GetIndexVersions("tool");

        Assert.True(80 * padding.Length > CargoHttp.ManifestLimit);
        Assert.Equal("1.79.0", CratesIOClient.SelectUpdate(versions, "1.0.0")?.vers);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(503)]
    public void IndexErrorsPropagateAndAreNotCached(int status)
    {
        using var registry = new CargoTestRegistry();
        registry.Respond(CargoTestRegistry.IndexPath("tool"), status, "unavailable");
        for (int request = 0; request < 2; request++)
            Assert.Equal((System.Net.HttpStatusCode)status, Assert.Throws<HttpRequestException>(
                () => CratesIOClient.GetIndexVersions("tool")).StatusCode);
        Assert.Equal(2, registry.RequestPaths.Count);
    }

    [Fact]
    public async Task ApiRequestsArePacedByTheApiInterval()
    {
        TimeSpan previous = CargoHttp.ApiInterval;
        CargoHttp.ApiInterval = TimeSpan.FromMilliseconds(300);
        try
        {
            await CargoHttp.PaceApiAsync(default);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await CargoHttp.PaceApiAsync(default);
            await CargoHttp.PaceApiAsync(default);
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(550), $"Two paced requests took {watch.Elapsed}.");
        }
        finally
        {
            CargoHttp.ApiInterval = previous;
        }
    }
}
