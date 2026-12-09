using UniGetUI.Avalonia.ViewModels.Pages.LogPages;
using UniGetUI.PackageEngine.Operations.History;

namespace UniGetUI.Tests;

public sealed class OperationHistoryRouteTests
{
    [Fact]
    public void AnOperationTheAgentRanSaysSoInsteadOfAdministratorPrivileges()
    {
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusSucceeded,
            RanElevated = true,
            RanThroughAgent = true,
        });

        Assert.Equal("Run by Devolutions Agent, without an administrator prompt", row.RouteLabel);
        Assert.EndsWith("\nRun by Devolutions Agent, without an administrator prompt", row.StatusTooltip);
    }

    [Fact]
    public void AnOperationElevatedHereSaysItRanWithAdministratorPrivileges()
    {
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusSucceeded,
            RanElevated = true,
        });

        Assert.Equal("Run with administrator privileges", row.RouteLabel);
    }

    [Fact]
    public void AnUnelevatedOperationAddsNothingToItsStatus()
    {
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusSucceeded,
            RanElevated = false,
        });

        Assert.Null(row.RouteLabel);
        Assert.Equal(row.StatusLabel, row.StatusTooltip);
    }
}
