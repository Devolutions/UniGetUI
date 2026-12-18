using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Operations.History;

namespace UniGetUI.Tests;

public sealed class OperationHistoryRevertVersionTests
{
    [Theory]
    [InlineData(PackageScope.Global, PackageScope.Global)]
    [InlineData(PackageScope.Local, PackageScope.Local)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ARevertKeepsTheRecordedScope(string? recorded, string? expected)
    {
        // The uninstall removes the copy at the recorded scope, and a downgrade reinstalls it
        // there, whatever the saved options name.
        var record = new OperationHistoryRecord { PackageId = "Contoso.Module", PackageScope = recorded };

        Assert.Equal(expected, OperationHistoryActionService.RecordedScope(record)?.Scope);
    }

    [Theory]
    [InlineData("update-package", "", OperationHistoryRecord.StatusSucceeded, false)]
    [InlineData("update-package", "1.0.0", OperationHistoryRecord.StatusSucceeded, true)]
    [InlineData("uninstall-package", "", OperationHistoryRecord.StatusSucceeded, true)]
    [InlineData("update-package", "1.0.0", OperationHistoryRecord.StatusFailed, false)]
    public void AnUpdateWhosePreviousVersionIsUnknownCannotBeReverted(string kind, string versionBefore, string status, bool revertible)
    {
        var record = new OperationHistoryRecord
        {
            Kind = kind,
            Status = status,
            PackageId = "Contoso.Module",
            VersionBefore = versionBefore,
            VersionAfter = "2.0.0",
        };

        Assert.Equal(revertible, OperationHistoryActionService.RecordCanBeReverted(record));
    }

    [Theory]
    [InlineData(PackageScope.User, PackageScope.User)]
    [InlineData(null, PackageScope.Global)]
    public void AReinstallNamesTheRecordedScopeInItsOptions(string? recorded, string expected)
    {
        // PowerShell installs at the scope the options name before the package's: saved options
        // for all users would otherwise reinstall a per-user copy for every user.
        var options = new UniGetUI.PackageEngine.Serializable.InstallOptions { InstallationScope = PackageScope.Global };
        var record = new OperationHistoryRecord
        {
            PackageId = "Contoso.Module",
            PackageScope = recorded,
            OptionsJson = options.AsJsonString(),
        };

        Assert.Equal(expected, OperationHistoryActionService.InstallOptionsAtRecordedScope(
            record, new UniGetUI.PackageEngine.Managers.PowerShell7Manager.PowerShell7()).InstallationScope);
    }

    [Fact]
    public void ARevertDropsTheScopeTheSavedArgumentsChoose()
    {
        // PowerShell 7 passes a custom -Scope instead of the one it would choose: a revert of a
        // per-user copy would otherwise act on the copy for all users.
        var manager = new UniGetUI.PackageEngine.Managers.PowerShell7Manager.PowerShell7();
        var options = new UniGetUI.PackageEngine.Serializable.InstallOptions
        {
            CustomParameters_Install = ["-Scope", "AllUsers", "-NoClobber"],
            CustomParameters_Update = ["-Scope:AllUsers"],
            CustomParameters_Uninstall = ["-SkipDependencyCheck", "-Scope", "AllUsers"],
        };
        var record = new OperationHistoryRecord
        {
            PackageId = "Contoso.Module",
            PackageScope = PackageScope.User,
            OptionsJson = options.AsJsonString(),
        };

        var reverted = OperationHistoryActionService.OptionsAtRecordedScope(record, manager);
        Assert.Equal(["-NoClobber"], reverted.CustomParameters_Install);
        Assert.Empty(reverted.CustomParameters_Update);
        Assert.Equal(["-SkipDependencyCheck"], reverted.CustomParameters_Uninstall);

        // With no scope recorded, the saved arguments are what there is to go by.
        record.PackageScope = null;
        Assert.Equal(["-Scope", "AllUsers", "-NoClobber"],
            OperationHistoryActionService.OptionsAtRecordedScope(record, manager).CustomParameters_Install);
    }
}
