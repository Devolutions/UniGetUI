using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.Tests;

public sealed class OperationHistoryRevertVersionTests
{
    [Theory]
    // An unpinned install installed a newer release than the one recorded.
    [InlineData("1.0.0", new[] { "1.1.0" }, "1.1.0")]
    [InlineData("1.0.0", new[] { "1.0.0", "1.1.0" }, "1.0.0")]
    // Several copies, none of them recorded: none is known to be the one installed.
    [InlineData("1.0.0", new[] { "1.1.0", "1.2.0" }, "1.0.0")]
    [InlineData("1.0.0", new string[0], "1.0.0")]
    public void ARevertUninstallsTheVersionInstalledNow(string recorded, string[] installed, string expected)
    {
        Assert.Equal(expected, OperationHistoryActionService.ResolveInstalledVersion(recorded, installed));
    }

    private static OperationHistoryRecord Record(string id, string timestamp, string scope = "", string source = "nuget.org") => new()
    {
        Id = id,
        ManagerName = ".NET Tool",
        PackageId = "dotnet-ef",
        SourceName = source,
        PackageScope = scope,
        TimestampUtc = timestamp,
        VersionAfter = "1.0.0",
    };

    [Fact]
    public void APinnedOperationKeepsItsRecordedVersion()
    {
        // The pinned version is known: a copy there now may be another operation's.
        var record = Record("a", "2026-01-01T00:00:00.0000000Z");

        Assert.False(OperationHistoryActionService.MayLookForTheInstalledVersion(
            record, new InstallOptions { Version = "1.0.0" }, [record]));
        Assert.True(OperationHistoryActionService.MayLookForTheInstalledVersion(
            record, new InstallOptions(), [record]));
    }

    [Fact]
    public void ALaterOperationOnThePackageKeepsTheRecordedVersion()
    {
        // A later update may have installed the copy there now: it is not known to be this one's.
        var record = Record("a", "2026-01-01T00:00:00.0000000Z");
        var later = Record("b", "2026-02-01T00:00:00.0000000Z");
        var earlier = Record("c", "2025-12-01T00:00:00.0000000Z");
        var otherPackage = Record("d", "2026-02-01T00:00:00.0000000Z");
        otherPackage.PackageId = "dotnet-format";

        Assert.False(OperationHistoryActionService.MayLookForTheInstalledVersion(
            record, new InstallOptions(), [record, later]));
        Assert.True(OperationHistoryActionService.MayLookForTheInstalledVersion(
            record, new InstallOptions(), [record, earlier, otherPackage]));
    }

    [Fact]
    public void OnlyCopiesFromTheRecordedSourceAndScopeStandForTheRecordedOne()
    {
        var manager = new UniGetUI.PackageEngine.Managers.DotNetManager.DotNet();
        var nuget = new ManagerSource(manager, "nuget.org", new Uri("https://api.nuget.org/v3/index.json"));
        var internalFeed = new ManagerSource(manager, "internal", new Uri("https://feeds.example.test/v3/index.json"));
        IPackage[] installed =
        [
            new Package("dotnet-ef", "dotnet-ef", "2.0.0", nuget, manager, new OverridenInstallationOptions(PackageScope.Local)),
            new Package("dotnet-ef", "dotnet-ef", "3.0.0", internalFeed, manager, new OverridenInstallationOptions(PackageScope.Global)),
            new Package("dotnet-ef", "dotnet-ef", "4.0.0", nuget, manager, new OverridenInstallationOptions(PackageScope.Global)),
        ];

        Assert.Equal(["4.0.0"], OperationHistoryActionService.InstalledVersionsOfRecordedCopy(
            Record("a", "", PackageScope.Global), manager, installed));
        Assert.Equal(["2.0.0", "4.0.0"], OperationHistoryActionService.InstalledVersionsOfRecordedCopy(
            Record("a", ""), manager, installed));
        Assert.Equal(["3.0.0"], OperationHistoryActionService.InstalledVersionsOfRecordedCopy(
            Record("a", "", PackageScope.Global, "internal"), manager, installed));
    }
}
