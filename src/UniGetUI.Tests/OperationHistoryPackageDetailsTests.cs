#if WINDOWS
using Avalonia.Controls;
using Avalonia.Headless;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.LogPages;
using UniGetUI.Avalonia.Views.Pages.LogPages;
using UniGetUI.Core.Data;
using UniGetUI.Interface.Telemetry;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.Serializable;
using CoreSettings = UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Tests;

public sealed class OperationHistoryPackageDetailsTests : IDisposable
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(OperationHistoryPackageDetailsTests).Assembly);
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(), nameof(OperationHistoryPackageDetailsTests), Guid.NewGuid().ToString("N"));

    public OperationHistoryPackageDetailsTests()
    {
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        OperationHistoryStore.TestFilePathOverride = Path.Combine(_testRoot, "OperationHistory.json");
        CoreSettings.ResetSettings();
    }

    public void Dispose()
    {
        CoreSettings.ResetSettings();
        OperationHistoryStore.TestFilePathOverride = null;
        CoreData.TEST_DataDirectoryOverride = null;
        Directory.Delete(_testRoot, recursive: true);
    }

    private static IPackageManager Pip => PEInterface.Managers.Single(m => m.Id == "pip");

    private static OperationHistoryRecord Record(
        string kind,
        string manager = "pip",
        string? source = null,
        string id = "black",
        string name = "Black",
        string before = "",
        string after = "") => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind,
            PackageId = id,
            PackageName = name,
            ManagerName = manager,
            SourceName = source ?? Pip.DefaultSource.Name,
            VersionBefore = before,
            VersionAfter = after,
            Status = OperationHistoryRecord.StatusSucceeded,
        };

    [Theory]
    [InlineData("install-package")]
    [InlineData("update-package")]
    [InlineData("uninstall-package")]
    public void PackageOperationsOnARegularSourceCanShowDetails(string kind)
    {
        Assert.True(OperationHistoryActionService.CanShowDetails(Record(kind)));
        Assert.True(OperationHistoryActionService.CanShowDetails(Record(kind, "winget", "winget", "Git.Git", "Git")));
    }

    [Theory]
    [InlineData("add-source")]
    [InlineData("remove-source")]
    [InlineData("download-package")]
    [InlineData("legacy-log")]
    public void NonPackageOperationsCannotShowDetails(string kind)
    {
        var record = Record(kind);

        Assert.False(OperationHistoryActionService.CanShowDetails(record));
        Assert.Null(OperationHistoryActionService.BuildDetailsPackage(record));
    }

    [Fact]
    public void AnUnknownManagerCannotShowDetails()
    {
        var record = Record("install-package", manager: "no-such-manager", source: "whatever");

        Assert.False(OperationHistoryActionService.CanShowDetails(record));
        Assert.Null(OperationHistoryActionService.BuildDetailsPackage(record));
    }

    [Fact]
    public void VirtualWinGetSourcesCannotShowDetails()
    {
        var winget = PEInterface.WinGet!;
        var byName = Record("uninstall-package", "winget", winget.LocalPcSource.Name, "SomeTool", before: "1.0");
        var store = Record("uninstall-package", "winget", winget.MicrosoftStoreSource.Name, "9NBLGGH4NNS1", before: "1.0");
        var byId = Record(
            "uninstall-package", "winget", "", @"ARP\Machine\X64\{01234567-89AB-CDEF-0123-456789ABCDEF}", before: "2.0");

        foreach (var record in new[] { byName, store, byId })
        {
            Assert.False(OperationHistoryActionService.CanShowDetails(record));
            Assert.Null(OperationHistoryActionService.BuildDetailsPackage(record));
        }
    }

    [Fact]
    public void CheckingWhetherDetailsCanBeShownRegistersNoSource()
    {
        string sourceName = "history-probe-" + Guid.NewGuid().ToString("N");

        Assert.True(OperationHistoryActionService.CanShowDetails(
            Record("install-package", "winget", sourceName, "Git.Git", "Git")));
        Assert.Null(PEInterface.WinGet!.SourcesHelper.Factory.GetSourceIfExists(sourceName));
    }

    [Theory]
    [InlineData("pip")]
    [InlineData("npm")]
    [InlineData("cargo")]
    public void AManagerWithoutCustomSourcesUsesItsDefaultSource(string managerId)
    {
        var manager = PEInterface.Managers.Single(m => m.Id == managerId);
        Assert.False(manager.Capabilities.SupportsCustomSources);

        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("install-package", managerId, manager.DefaultSource.Name, after: "1.0.0"));

        Assert.NotNull(package);
        Assert.Same(manager, package.Manager);
        Assert.Same(manager.DefaultSource, package.Source);
    }

    [Fact]
    public void ACustomSourceManagerKeepsTheRecordedSource()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("install-package", "winget", "msstore", "9NBLGGH4NNS1", "Some App", after: "1.0"));

        Assert.NotNull(package);
        Assert.Equal("msstore", package.Source.Name);
        Assert.False(package.Source.IsVirtualManager);
    }

    [Theory]
    [InlineData("git+https://github.com/BurntSushi/ripgrep#4649aa9")]
    [InlineData("registry+https://my-registry.example/index")]
    [InlineData("path+file:///C:/src/my-tool")]
    public void ACargoCrateFromAnotherOriginIsNotRebuiltFromCratesIo(string origin)
    {
        var record = Record("install-package", "cargo", origin, "ripgrep", "Ripgrep", after: "14.1.0");
        var failed = Record("install-package", "cargo", origin, "ripgrep", "Ripgrep", after: "14.1.0");
        failed.Status = OperationHistoryRecord.StatusFailed;

        Assert.Null(OperationHistoryActionService.BuildDetailsPackage(record));
        Assert.False(OperationHistoryActionService.CanShowDetails(record));
        Assert.False(OperationHistoryActionService.CanReRun(record));
        Assert.False(OperationHistoryActionService.CanRevert(record));
        Assert.Equal((false, false, false), OperationHistoryActionService.GetRetryModes(failed));
    }

    [Fact]
    public void ACargoCrateFromCratesIoStaysActionable()
    {
        var cargo = PEInterface.Managers.Single(m => m.Id == "cargo");
        var record = Record("install-package", "cargo", cargo.DefaultSource.Name, "ripgrep", "Ripgrep", after: "14.1.0");

        Assert.True(OperationHistoryActionService.CanShowDetails(record));
        Assert.True(OperationHistoryActionService.CanReRun(record));
        Assert.True(OperationHistoryActionService.CanRevert(record));
        Assert.Same(cargo.DefaultSource, OperationHistoryActionService.BuildDetailsPackage(record)!.Source);
    }

    private static OperationHistoryRecord GlobalNpmRecord(string kind)
    {
        var record = Record(
            kind, "npm", PEInterface.Managers.Single(m => m.Id == "npm").DefaultSource.Name,
            "typescript", "TypeScript", before: "5.4.0", after: kind == "update-package" ? "5.5.0" : "");
        record.PackageScope = PackageScope.Global;
        return record;
    }

    private static bool PassesGlobal(PackageOperation operation)
        => operation.Package.Manager.OperationHelper
            .GetParameters(operation.Package, operation.Options, operation.Role)
            .Contains("--global");

    [Theory]
    [InlineData("install-package")]
    [InlineData("update-package")]
    [InlineData("uninstall-package")]
    public void ReplayingAGlobalNpmOperationKeepsItsScope(string kind)
    {
        var npm = PEInterface.Managers.Single(m => m.Id == "npm");
        var record = GlobalNpmRecord(kind);

        var operation = OperationHistoryActionService.BuildSameKindOperation(
            record, npm, npm.DefaultSource, new InstallOptions());

        Assert.NotNull(operation);
        Assert.Equal(PackageScope.Global, operation.Package.OverridenOptions.Scope);
        Assert.True(PassesGlobal(operation));
    }

    [Theory]
    [InlineData("install-package", 1)]
    [InlineData("update-package", 2)]
    [InlineData("uninstall-package", 1)]
    public void RevertingAGlobalNpmOperationKeepsItsScope(string kind, int expectedOperations)
    {
        var npm = PEInterface.Managers.Single(m => m.Id == "npm");

        var operations = OperationHistoryActionService.BuildRevertOperations(GlobalNpmRecord(kind), npm, npm.DefaultSource);

        Assert.Equal(expectedOperations, operations.Count);
        Assert.All(operations, operation =>
        {
            Assert.Equal(PackageScope.Global, operation.Package.OverridenOptions.Scope);
            Assert.True(PassesGlobal(operation));
        });
    }

    [Fact]
    public void ARecordWithoutAScopeIsReplayedWithoutOne()
    {
        var npm = PEInterface.Managers.Single(m => m.Id == "npm");
        var record = GlobalNpmRecord("uninstall-package");
        record.PackageScope = null;

        var operation = OperationHistoryActionService.BuildSameKindOperation(
            record, npm, npm.DefaultSource, new InstallOptions());

        Assert.Null(operation!.Package.OverridenOptions.Scope);
        Assert.False(PassesGlobal(operation));
    }

    [Theory]
    [InlineData("npm", "typescript", "5.4.0")]
    [InlineData("bun", "typescript", "5.4.0")]
    [InlineData("cargo", "ripgrep", "14.1.0")]
    public void InstallingFromTheDetailsPackageRequestsTheCurrentRelease(string managerId, string id, string version)
    {
        var manager = PEInterface.Managers.Single(m => m.Id == managerId);
        var record = Record("uninstall-package", managerId, manager.DefaultSource.Name, id, id, before: version);

        var package = OperationHistoryActionService.BuildDetailsPackage(record);

        Assert.NotNull(package);
        Assert.False(package.HasConcreteVersion);
        Assert.Equal(version, package.VersionString);
        var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Install);
        Assert.DoesNotContain(parameters, parameter => parameter.Contains(version, StringComparison.Ordinal));
    }

    [Fact]
    public void ReplayingAnInstallStartedFromHistoryDetailsInstallsTheCurrentReleaseAgain()
    {
        var npm = PEInterface.Managers.Single(m => m.Id == "npm");
        var oldEntry = Record("uninstall-package", "npm", npm.DefaultSource.Name, "typescript", "TypeScript", before: "5.4.0");
        var detailsPackage = OperationHistoryActionService.BuildDetailsPackage(oldEntry)!;

        using var install = new InstallPackageOperation(detailsPackage, new InstallOptions(), IgnoreParallelInstalls: true);
        var newEntry = OperationHistoryRecord.FromOperation(install, OperationHistoryRecord.StatusSucceeded);
        var replay = OperationHistoryActionService.BuildSameKindOperation(newEntry, npm, npm.DefaultSource, new InstallOptions());

        Assert.Equal("", newEntry.VersionAfter);
        Assert.DoesNotContain(
            npm.OperationHelper.GetParameters(replay!.Package, replay.Options, OperationType.Install),
            parameter => parameter.Contains("5.4.0", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplayingAnInstallKeepsItsRecordedVersion()
    {
        var npm = PEInterface.Managers.Single(m => m.Id == "npm");
        var record = Record("install-package", "npm", npm.DefaultSource.Name, "typescript", "TypeScript", after: "5.4.0");

        var operation = OperationHistoryActionService.BuildSameKindOperation(record, npm, npm.DefaultSource, new InstallOptions());

        Assert.True(operation!.Package.HasConcreteVersion);
        Assert.Contains(
            npm.OperationHelper.GetParameters(operation.Package, operation.Options, OperationType.Install),
            parameter => parameter.Contains("5.4.0", StringComparison.Ordinal));
    }

    [Fact]
    public void TheDetailsPackageCarriesTheRecordedScope()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(GlobalNpmRecord("install-package"));

        Assert.Equal(PackageScope.Global, package!.OverridenOptions.Scope);
    }

    [Fact]
    public void ARecordWithoutASourceNameUsesTheDefaultSource()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("uninstall-package", source: "", before: "24.1.0"));

        Assert.Same(Pip.DefaultSource, package!.Source);
    }

    [Fact]
    public void AnInstallShowsTheInstalledVersionFromItsManagerAndSource()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("install-package", before: "", after: "24.1.0"));

        Assert.NotNull(package);
        Assert.Equal("Black", package.Name);
        Assert.Equal("black", package.Id);
        Assert.Equal("24.1.0", package.VersionString);
        Assert.Same(Pip, package.Manager);
        Assert.Equal(Pip.DefaultSource.Name, package.Source.Name);
        Assert.False(package.Source.IsVirtualManager);
    }

    [Fact]
    public void AnUpdateShowsTheVersionItUpdatedTo()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("update-package", before: "23.0.0", after: "24.1.0"));

        Assert.Equal("24.1.0", package!.VersionString);
    }

    [Fact]
    public void AnUninstallShowsTheRemovedVersionAndFallsBackToTheIdForItsName()
    {
        var package = OperationHistoryActionService.BuildDetailsPackage(
            Record("uninstall-package", name: "", before: "24.1.0"));

        Assert.Equal("black", package!.Name);
        Assert.Equal("24.1.0", package.VersionString);
    }

    [Theory]
    [InlineData("install-package", TEL_InstallReferral.DIRECT_SEARCH)]
    [InlineData("update-package", TEL_InstallReferral.ALREADY_INSTALLED)]
    [InlineData("uninstall-package", TEL_InstallReferral.ALREADY_INSTALLED)]
    public void TheReferralMatchesTheLiveOperationsPanel(string kind, TEL_InstallReferral expected)
        => Assert.Equal(expected, OperationHistoryActionService.DetailsReferral(Record(kind)));

    [Fact]
    public Task TheRowMenuStartsWithAnEnabledPackageDetailsItem() => _session.Dispatch(() =>
    {
        var row = new OperationHistoryRowViewModel(Record("install-package", after: "24.1.0"));

        var items = new OperationHistoryPage().BuildRowMenu(row).Items.ToList();

        var details = Assert.IsType<MenuItem>(items[0]);
        Assert.Equal("Package details", details.Header);
        Assert.True(details.IsEnabled);
        Assert.Same(row.ShowDetailsCommand, details.Command);
        Assert.IsType<Separator>(items[1]);
        Assert.Equal("Revert this operation", Assert.IsType<MenuItem>(items[2]).Header);
        Assert.Equal("Remove from history", Assert.IsType<MenuItem>(items[^1]).Header);
    }, CancellationToken.None);

    [Fact]
    public Task TheRowMenuDisablesPackageDetailsForASourceOperation() => _session.Dispatch(() =>
    {
        var row = new OperationHistoryRowViewModel(Record("add-source"));

        var details = Assert.IsType<MenuItem>(new OperationHistoryPage().BuildRowMenu(row).Items[0]);

        Assert.Equal("Package details", details.Header);
        Assert.False(details.IsEnabled);
    }, CancellationToken.None);
}
#endif
