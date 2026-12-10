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
        // Screen readers hear the route with the status, and sighted users see its icon.
        Assert.Equal("Succeeded. Run by Devolutions Agent, without an administrator prompt", row.StatusAccessibleName);
        Assert.True(row.HasRoute);
        Assert.EndsWith("clipboard_list.svg", row.RouteIconPath);
    }

    [Fact]
    public void AnOperationElevatedHereSaysItRanWithAdministratorPrivileges()
    {
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusSucceeded,
            RanElevated = true,
            ExitCode = 0,
        });

        Assert.Equal("Run with administrator privileges", row.RouteLabel);
    }

    [Fact]
    public void AnElevatedInstallCompletedInProcessSaysItRanWithAdministratorPrivileges()
    {
        // In-process installers (Windows installer and macOS package feeds) report no exit code.
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusSucceeded,
            RanElevated = true,
            CompletedInProcess = true,
        });

        Assert.Equal("Run with administrator privileges", row.RouteLabel);
    }

    [Fact]
    public void AnElevatedRequestThatNeverRanSaysNothingAboutHowItRan()
    {
        // An elevated request the Agent refused: elevation was requested, nothing ran.
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusFailed,
            RanElevated = true,
        });

        Assert.Null(row.RouteLabel);
        Assert.Equal(row.StatusLabel, row.StatusTooltip);
        Assert.Equal(row.StatusLabel, row.StatusAccessibleName);
        Assert.False(row.HasRoute);
    }

    [Fact]
    public void AnOlderRecordOfADismissedPromptSaysNothingAboutHowItRan()
    {
        // Written before ElevationPromptDismissed was recorded: the elevator's exit code 999.
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusCanceled,
            RanElevated = true,
            ExitCode = 999,
        });

        Assert.Null(row.RouteLabel);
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

    [Fact]
    public void AnOperationWhoseElevationPromptWasDismissedSaysNothingAboutHowItRan()
    {
        // The elevator returns an exit code even when the prompt is dismissed.
        var row = new OperationHistoryRowViewModel(new OperationHistoryRecord
        {
            Status = OperationHistoryRecord.StatusCanceled,
            RanElevated = true,
            ExitCode = 999,
            ElevationPromptDismissed = true,
        });

        Assert.Null(row.RouteLabel);
    }
}
