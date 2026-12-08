using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.Reboot;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class RetryAfterRestartStoreTests : IDisposable
{
    private static readonly long TwoHours = TimeSpan.FromHours(2).Ticks;
    private const string BootA = "boot-a";
    private const string BootB = "boot-b";

    private readonly string _tempFile;

    public RetryAfterRestartStoreTests()
    {
        _tempFile = Path.Combine(Path.GetTempPath(), $"unigetui-retry-after-restart-{Guid.NewGuid():N}.json");
        RetryAfterRestartStore.TestFilePathOverride = _tempFile;
        BootSession.TestUptimeOverride = TwoHours;
        BootSession.TestIdOverride = BootA;
    }

    public void Dispose()
    {
        BootSession.TestUptimeOverride = null;
        BootSession.TestIdOverride = null;
        RetryAfterRestartStore.TestFilePathOverride = null;
        try
        {
            File.Delete(_tempFile);
        }
        catch
        {
        }
    }

    [Fact]
    public void AQueuedOperationWaitsWhileTheComputerHasNotRestarted()
    {
        using var operation = Update("Git.Git");

        RetryAfterRestartStore.Queue(operation);
        BootSession.TestUptimeOverride = TwoHours * 3;

        Assert.True(RetryAfterRestartStore.IsQueued(operation.Package));
        Assert.Equal(1, RetryAfterRestartStore.Count);
        Assert.Empty(RetryAfterRestartStore.GetDue());
        Assert.Equal(1, RetryAfterRestartStore.Count);
    }

    [Fact]
    public void AQueuedOperationIsHandedBackAfterARestartUntilItIsRemoved()
    {
        using var operation = Update("Git.Git", new InstallOptions { RunAsAdministrator = true });
        RetryAfterRestartStore.Queue(operation);

        BootSession.TestIdOverride = BootB;
        BootSession.TestUptimeOverride = TimeSpan.FromMinutes(3).Ticks;
        var entry = Assert.Single(RetryAfterRestartStore.GetDue());
        var record = entry.Record;
        Assert.Equal("update-package", record.Kind);
        Assert.Equal("Git.Git", record.PackageId);
        Assert.Equal("2.51.0", record.VersionAfter);
        Assert.Contains("RunAsAdministrator", record.OptionsJson);
        Assert.Empty(record.Output);
        Assert.Single(RetryAfterRestartStore.GetDue());

        RetryAfterRestartStore.Remove(entry);

        Assert.Empty(RetryAfterRestartStore.GetDue());
        Assert.Equal(0, RetryAfterRestartStore.Count);
    }

    [Fact]
    public void ARestartIsDetectedFromUptimeWhenThereIsNoBootId()
    {
        BootSession.TestIdOverride = "";
        using var operation = Update("Git.Git");
        RetryAfterRestartStore.Queue(operation);

        BootSession.TestUptimeOverride = TimeSpan.FromMinutes(3).Ticks;

        Assert.Single(RetryAfterRestartStore.GetDue());
    }

    [Fact]
    public void QueueingTheSamePackageAgainKeepsOneEntry()
    {
        using var first = Update("Git.Git");
        using var second = Update("Git.Git");

        RetryAfterRestartStore.Queue(first);
        RetryAfterRestartStore.Queue(second);

        Assert.Equal(1, RetryAfterRestartStore.Count);
    }

    [Fact]
    public void TheSamePackageOnAnotherSourceIsQueuedAndCanceledSeparately()
    {
        var manager = new PackageManagerBuilder().Build();
        using var fromFeedA = Update("Contoso.Tool", source: new SourceBuilder().WithManager(manager).WithName("feed-a").Build(), manager: manager);
        using var fromFeedB = Update("Contoso.Tool", source: new SourceBuilder().WithManager(manager).WithName("feed-b").Build(), manager: manager);

        RetryAfterRestartStore.Queue(fromFeedA);
        RetryAfterRestartStore.Queue(fromFeedB);
        Assert.Equal(2, RetryAfterRestartStore.Count);

        RetryAfterRestartStore.Cancel(fromFeedA.Package);

        Assert.False(RetryAfterRestartStore.IsQueued(fromFeedA.Package));
        Assert.True(RetryAfterRestartStore.IsQueued(fromFeedB.Package));
    }

    [Fact]
    public void ACanceledRetryIsNotRunAfterTheRestart()
    {
        using var git = Update("Git.Git");
        using var code = Update("Microsoft.VisualStudioCode");
        RetryAfterRestartStore.Queue(git);
        RetryAfterRestartStore.Queue(code);

        RetryAfterRestartStore.Cancel(git.Package);
        BootSession.TestIdOverride = BootB;

        var entry = Assert.Single(RetryAfterRestartStore.GetDue());
        Assert.Equal("Microsoft.VisualStudioCode", entry.Record.PackageId);
    }

    [Fact]
    public void ThePackageScopeIsKeptForTheRetry()
    {
        using var operation = Update("extras/git");
        operation.Package.OverridenOptions.Scope = PackageScope.Global;

        Assert.True(RetryAfterRestartStore.Queue(operation));
        BootSession.TestIdOverride = BootB;

        Assert.Equal(PackageScope.Global, Assert.Single(RetryAfterRestartStore.GetDue()).PackageScope);
    }

    [Fact]
    public void AnExplicitlyRequestedVersionIsKeptForTheRetry()
    {
        using var requested = Update("Git.Git", new InstallOptions { Version = "2.50.1", VersionIsExplicit = true });
        using var saved = Update("Microsoft.VisualStudioCode", new InstallOptions { Version = "1.90.0" });

        Assert.True(RetryAfterRestartStore.Queue(requested));
        Assert.True(RetryAfterRestartStore.Queue(saved));
        BootSession.TestIdOverride = BootB;

        var due = RetryAfterRestartStore.GetDue();
        var requestedEntry = Assert.Single(due, entry => entry.Record.PackageId == "Git.Git");
        Assert.True(requestedEntry.VersionIsExplicit);
        Assert.Contains("2.50.1", requestedEntry.Record.OptionsJson);
        Assert.False(Assert.Single(due, entry => entry.Record.PackageId == "Microsoft.VisualStudioCode").VersionIsExplicit);
    }

    [Fact]
    public void ARetryThatCannotBeSavedIsReportedAsNotQueued()
    {
        string blockingFile = Path.Combine(Path.GetTempPath(), $"unigetui-retry-blocker-{Guid.NewGuid():N}");
        File.WriteAllText(blockingFile, "");
        try
        {
            RetryAfterRestartStore.TestFilePathOverride = Path.Combine(blockingFile, "RetryAfterRestart.json");
            using var operation = Update("Git.Git");

            Assert.False(RetryAfterRestartStore.Queue(operation));
            Assert.Equal(0, RetryAfterRestartStore.Count);
        }
        finally
        {
            RetryAfterRestartStore.TestFilePathOverride = _tempFile;
            File.Delete(blockingFile);
        }
    }

    [Fact]
    public void ACancelOrRemovalThatCannotBeSavedIsReported()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var git = Update("Git.Git");
        using var code = Update("Microsoft.VisualStudioCode");
        Assert.True(RetryAfterRestartStore.Queue(git));
        Assert.True(RetryAfterRestartStore.Queue(code));
        BootSession.TestIdOverride = BootB;
        var due = RetryAfterRestartStore.GetDue().Single(entry => entry.Record.PackageId == "Git.Git");

        File.SetAttributes(_tempFile, FileAttributes.ReadOnly);
        try
        {
            Assert.False(RetryAfterRestartStore.Cancel(code.Package));
            Assert.False(RetryAfterRestartStore.Remove(due));
            Assert.Equal(2, RetryAfterRestartStore.Count);
        }
        finally
        {
            File.SetAttributes(_tempFile, FileAttributes.Normal);
        }

        Assert.True(RetryAfterRestartStore.Remove(due));
        Assert.Equal(1, RetryAfterRestartStore.Count);
    }

    [Fact]
    public void ARetryCanceledAfterItWasHandedBackIsNotClaimedAgain()
    {
        using var operation = Update("Git.Git");
        Assert.True(RetryAfterRestartStore.Queue(operation));
        BootSession.TestIdOverride = BootB;
        var due = Assert.Single(RetryAfterRestartStore.GetDue());

        Assert.True(RetryAfterRestartStore.Cancel(operation.Package));
        Assert.True(RetryAfterRestartStore.Cancel(operation.Package));

        Assert.False(RetryAfterRestartStore.Remove(due));
    }

    [Fact]
    public void ARetryIsKeptPerPackageAndClearedByAnOperationOnAnyOfItsCopies()
    {
        using var global = Update("git");
        global.Package.OverridenOptions.Scope = PackageScope.Global;
        using var user = Update("git");
        user.Package.OverridenOptions.Scope = PackageScope.User;

        Assert.True(RetryAfterRestartStore.Queue(global));
        Assert.True(RetryAfterRestartStore.Queue(user));
        Assert.Equal(1, RetryAfterRestartStore.Count);

        Assert.True(RetryAfterRestartStore.Cancel(global.Package));

        Assert.Equal(0, RetryAfterRestartStore.Count);
    }

    [Fact]
    public void AnOperationOnAnyCopyOfThePackageMatchesItsRetry()
    {
        using var global = Update("git");
        global.Package.OverridenOptions.Scope = PackageScope.Global;
        Assert.True(RetryAfterRestartStore.Queue(global));
        BootSession.TestIdOverride = BootB;
        var entry = Assert.Single(RetryAfterRestartStore.GetDue());

        using var user = Update("git");
        user.Package.OverridenOptions.Scope = PackageScope.User;
        using var unknown = Update("git");

        Assert.True(RetryAfterRestartStore.Matches(entry, global.Package));
        Assert.True(RetryAfterRestartStore.Matches(entry, user.Package));
        Assert.True(RetryAfterRestartStore.Matches(entry, unknown.Package));
        Assert.Equal(PackageScope.Global, entry.PackageScope);
    }

    [Fact]
    public void AnExplicitCustomInstallLocationIsKeptForTheRetry()
    {
        using var operation = Update("Git.Git", new InstallOptions
        {
            CustomInstallLocation = @"D:\Tools\Git",
            CustomInstallLocationIsExplicit = true,
        });

        Assert.True(RetryAfterRestartStore.Queue(operation));
        BootSession.TestIdOverride = BootB;

        var entry = Assert.Single(RetryAfterRestartStore.GetDue());
        Assert.True(entry.CustomInstallLocationIsExplicit);
        Assert.Contains("Tools", entry.Record.OptionsJson);
    }

    [Fact]
    public void AnOperationThatHasNotFailedCannotBeQueued()
    {
        using var operation = Update("Git.Git");

        Assert.False(RetryAfterRestartStore.CanQueue(operation));
    }

    [Fact]
    public void AnUnreadableFileStartsEmpty()
    {
        File.WriteAllText(_tempFile, "{ not json");

        Assert.Equal(0, RetryAfterRestartStore.Count);
        Assert.Empty(RetryAfterRestartStore.GetDue());
    }

    [Fact]
    public void AnEditMadeOutsideTheAppIsPickedUp()
    {
        using var operation = Update("Git.Git");
        RetryAfterRestartStore.Queue(operation);
        Assert.Equal(1, RetryAfterRestartStore.Count);

        File.WriteAllText(_tempFile, "[]");
        File.SetLastWriteTimeUtc(_tempFile, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(0, RetryAfterRestartStore.Count);
    }

    private static UpdatePackageOperation Update(
        string id,
        InstallOptions? options = null,
        IManagerSource? source = null,
        IPackageManager? manager = null)
    {
        var builder = new PackageBuilder()
            .WithId(id)
            .WithName(id)
            .WithVersion("2.50.0")
            .WithNewVersion("2.51.0");
        if (manager is not null)
            builder = builder.WithManager(manager);
        if (source is not null)
            builder = builder.WithSource(source);
        IPackage package = builder.Build();
        return new UpdatePackageOperation(package, options ?? new InstallOptions(), IgnoreParallelInstalls: true);
    }
}
