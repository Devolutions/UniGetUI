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
}
