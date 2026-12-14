using UniGetUI.Extensions.Drivers;

namespace UniGetUI.Extensions.Drivers.Tests;

public class DriverRunnerAndCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(DriverRunnerAndCacheTests), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void AnUnelevatedRunStartsTheSystemPowerShellDirectly()
    {
        var startInfo = PowerShellDriverScriptRunner.BuildStartInfo(elevator: null);

        Assert.Equal(PowerShellDriverScriptRunner.PowerShellPath, startInfo.FileName);
        Assert.Equal(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", DriverScripts.EncodedStandardInputLoader], startInfo.ArgumentList);
        Assert.False(startInfo.UseShellExecute);
    }

    [Fact]
    public void AnElevatedRunGoesThroughTheElevatorWithItsArguments()
    {
        var elevation = new DriversElevation(false, false, @"C:\Tools\elevator.exe", ["-A", "--direct"]);

        var startInfo = PowerShellDriverScriptRunner.BuildStartInfo(elevation);

        Assert.Equal(@"C:\Tools\elevator.exe", startInfo.FileName);
        Assert.Equal(["-A", "--direct", PowerShellDriverScriptRunner.PowerShellPath], startInfo.ArgumentList.Take(3));
        Assert.Equal(DriverScripts.EncodedStandardInputLoader, startInfo.ArgumentList[^1]);
    }

    [Theory]
    [InlineData(true, "", DriversErrorKind.ElevationProhibited)]
    [InlineData(false, "", DriversErrorKind.NoElevator)]
    public void AnElevationThatCannotHappenIsRefusedBeforeStarting(bool prohibited, string elevatorPath, DriversErrorKind kind)
    {
        var elevation = new DriversElevation(false, prohibited, elevatorPath, []);

        var ex = Assert.Throws<DriversException>(() => PowerShellDriverScriptRunner.BuildStartInfo(elevation));

        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task ProhibitedElevationIsRefusedEvenWhenAlreadyAdministrator()
    {
        bool prompted = false;
        var runner = new PowerShellDriverScriptRunner(() => new DriversElevation(true, true, "", [], () => prompted = true));

        var ex = await Assert.ThrowsAsync<DriversException>(() => runner.RunAsync("exit", elevated: true, CancellationToken.None));

        Assert.Equal(DriversErrorKind.ElevationProhibited, ex.Kind);
        Assert.False(prompted);
    }

    [Theory]
    [InlineData(1223, "", "", true)]
    [InlineData(999, "", "gsudo: The operation was canceled by the user.", true)]
    [InlineData(999, "", "gsudo: something else failed", false)]
    [InlineData(1, "", "Program 'powershell.exe' failed to run: blocked by group policy", false)]
    [InlineData(0, "", "", false)]
    [InlineData(1223, "UNIGETUI-DRIVERS:{}", "", false)]
    public void OnlyARealCancellationIsReportedAsOne(int exitCode, string output, string error, bool cancelled)
        => Assert.Equal(cancelled, PowerShellDriverScriptRunner.IsElevationCancelled(exitCode, output, error));

    [Fact]
    public void TheScanSkipsTheDeviceLookupWhenNothingIsOffered()
        => Assert.Contains("if ($result.Updates.Count -gt 0) { try {", DriverScripts.Scan());

    [Fact]
    public void TheCacheRoundTripsAScan()
    {
        var cache = new DriverScanCache(Path.Combine(_root, "nested", "drivers.json"), "2027.1.0");
        var checkedAt = new DateTimeOffset(2026, 11, 13, 8, 30, 0, TimeSpan.FromHours(-5));
        DriverUpdate update = new() { Id = "8c3e5f0a-6b1d-4e2f-9a7b-1c2d3e4f5a6b", Title = "Contoso \u00ae Display", RebootBehavior = DriverRebootBehavior.CanRequestReboot, Size = 42 };

        cache.Save(new DriverScanSnapshot([update], checkedAt));
        DriverScanSnapshot? loaded = cache.Load();

        Assert.NotNull(loaded);
        Assert.Equal(checkedAt, loaded.CheckedAt);
        Assert.Equal(update, Assert.Single(loaded.Updates));
    }

    [Fact]
    public void AMissingOrCorruptCacheReadsAsNothing()
    {
        var cache = new DriverScanCache(Path.Combine(_root, "drivers.json"), "2027.1.0");
        Assert.Null(cache.Load());

        Directory.CreateDirectory(_root);
        File.WriteAllText(cache.Path, "{ not json");

        Assert.Null(cache.Load());
    }

    private const string FirstId = "8c3e5f0a-6b1d-4e2f-9a7b-1c2d3e4f5a6b";
    private const string SecondId = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";

    private static DriverScanSnapshot Snapshot(string id, DateTimeOffset checkedAt) => new([new DriverUpdate { Id = id }], checkedAt);

    [Fact]
    public void AScanSavedByAnotherVersionIsReturnedAsOutdated()
    {
        string path = Path.Combine(_root, "drivers.json");
        var checkedAt = new DateTimeOffset(2026, 12, 10, 11, 19, 0, TimeSpan.FromHours(1));
        new DriverScanCache(path, "2026.3.6").Save(Snapshot(FirstId, checkedAt));

        DriverScanSnapshot? other = new DriverScanCache(path, "2027.1.0").Load();
        DriverScanSnapshot? same = new DriverScanCache(path, "2026.3.6").Load();

        Assert.NotNull(other);
        Assert.True(other.IsOutdated);
        Assert.Equal(checkedAt, other.CheckedAt);
        Assert.Equal(FirstId, Assert.Single(other.Updates).Id);
        Assert.NotNull(same);
        Assert.False(same.IsOutdated);
    }

    [Fact]
    public void AScanSavedBeforeTheVersionWasRecordedIsReturnedAsOutdated()
    {
        var cache = new DriverScanCache(Path.Combine(_root, "drivers.json"), "2027.1.0");
        Directory.CreateDirectory(_root);
        File.WriteAllText(cache.Path, $$"""{"checkedAt":"2026-12-10T11:19:00+01:00","updates":[{"id":"{{FirstId}}"}]}""");

        DriverScanSnapshot? loaded = cache.Load();

        Assert.NotNull(loaded);
        Assert.True(loaded.IsOutdated);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 11, 19, 0, TimeSpan.FromHours(1)), loaded.CheckedAt);
        Assert.Equal(FirstId, Assert.Single(loaded.Updates).Id);
    }

    [Fact]
    public void TwoVersionsSharingTheFileKeepTheirOwnScan()
    {
        string path = Path.Combine(_root, "drivers.json");
        var now = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        var stable = new DriverScanCache(path, "2027.1.0");
        var beta = new DriverScanCache(path, "2027.2.0-beta1");

        stable.Save(Snapshot(FirstId, now));
        beta.Save(Snapshot(SecondId, now.AddMinutes(5)));

        DriverScanSnapshot? fromStable = stable.Load();
        DriverScanSnapshot? fromBeta = beta.Load();
        Assert.NotNull(fromStable);
        Assert.False(fromStable.IsOutdated);
        Assert.Equal(FirstId, Assert.Single(fromStable.Updates).Id);
        Assert.NotNull(fromBeta);
        Assert.False(fromBeta.IsOutdated);
        Assert.Equal(SecondId, Assert.Single(fromBeta.Updates).Id);
        Assert.DoesNotContain("\"checkedAt\":null", File.ReadAllText(path));
    }

    [Fact]
    public void OnlyTheNewestScansAreKept()
    {
        string path = Path.Combine(_root, "drivers.json");
        var now = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        string[] versions = [.. Enumerable.Range(1, DriverScanCache.MaxEntries + 1).Select(minor => $"2027.{minor}.0")];

        for (int i = 0; i < versions.Length; i++)
            new DriverScanCache(path, versions[i]).Save(Snapshot(FirstId, now.AddHours(i)));

        Assert.True(new DriverScanCache(path, versions[0]).Load()!.IsOutdated);
        Assert.All(versions.Skip(1), version => Assert.False(new DriverScanCache(path, version).Load()!.IsOutdated));
    }
}
