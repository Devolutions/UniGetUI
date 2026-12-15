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

        Assert.Equal(expected, OperationHistoryActionService.InstallOptionsAtRecordedScope(record).InstallationScope);
    }
}
