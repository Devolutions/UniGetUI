using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

public sealed class OperationStepTrackerTests
{
    [Fact]
    public void RedirectedWinGetUpdate_MovesThroughDownloadVerifyAndInstall()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.InQueue);
        Assert.Equal(OperationBoardColumn.Waiting, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);

        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveLine("Found 7-Zip [7zip.7zip] Version 26.06");
        Assert.Equal("7zip.7zip", tracker.Snapshot.PackageId);
        Assert.Equal("26.06", tracker.Snapshot.PackageVersion);

        tracker.ObserveLine("Downloading https://github.com/ip7z/7zip/releases/download/26.06/7z2606-x64.msi");
        Assert.Equal(OperationBoardColumn.Downloading, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);
        Assert.StartsWith("https://", tracker.Snapshot.DownloadUrl);

        tracker.ObserveDownloadBytes(500, 1000);
        Assert.Equal(50, tracker.Snapshot.StepPercent);

        tracker.ObserveDownloadBytes(1000, 1000);
        Assert.Equal(OperationBoardColumn.Verifying, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("Successfully verified installer hash");
        Assert.Equal(OperationBoardColumn.Verifying, tracker.Snapshot.Column);
        Assert.Equal(100, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("Starting package install...");
        Assert.Equal(OperationBoardColumn.Installing, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("The installer will request to run as administrator. Expect a prompt.");
        Assert.Equal(OperationBoardColumn.Waiting, tracker.Snapshot.Column);

        tracker.ObserveLine("Successfully installed");
        Assert.Equal(OperationBoardColumn.Installing, tracker.Snapshot.Column);
        Assert.Equal(100, tracker.Snapshot.StepPercent);

        tracker.ObserveStatus(OperationStatus.Succeeded);
        Assert.Equal(OperationBoardColumn.Finished, tracker.Snapshot.Column);
        Assert.Equal(100, tracker.Snapshot.StepPercent);
        Assert.Equal("Done", tracker.Snapshot.StepKey);
    }

    [Fact]
    public void ParsedPercent_FillsTheCurrentStepWithoutLoopingPastTheLine()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveLine("Downloading https://example.test/app.exe");
        tracker.ObserveLine("  ██████  42%");
        Assert.Equal(42, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("  ██████  10%");
        Assert.Equal(42, tracker.Snapshot.StepPercent);
    }

    [Fact]
    public void StructuredDownloadProgress_DrivesTheDownloadArc()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveStructured(OperationProgress.FromDownload(25, 100));
        Assert.Equal(OperationBoardColumn.Downloading, tracker.Snapshot.Column);
        Assert.Equal(25, tracker.Snapshot.StepPercent);
    }

    [Fact]
    public void InitialUpdatingStage_DoesNotSkipTheDownload()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveStructured(OperationProgress.ForStage(OperationProgressStage.Updating));
        Assert.Equal(OperationBoardColumn.Waiting, tracker.Snapshot.Column);

        tracker.ObserveLine("Downloading https://example.test/app.exe");
        Assert.Equal(OperationBoardColumn.Downloading, tracker.Snapshot.Column);
    }

    [Fact]
    public void MissingDownloadTotal_DoesNotInventAPercentage()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveLine("Downloading https://example.test/app.exe");
        tracker.ObserveDownloadBytes(4096, null);
        Assert.Equal(OperationBoardColumn.Downloading, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);
    }

    [Fact]
    public void FailedOperation_EndsInFinishedAtFullArc()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveLine("Starting package install...");
        tracker.ObserveStatus(OperationStatus.Failed);
        Assert.Equal(OperationBoardColumn.Finished, tracker.Snapshot.Column);
        Assert.Equal("Failed", tracker.Snapshot.StepKey);
        Assert.Equal(100, tracker.Snapshot.StepPercent);
    }

    [Fact]
    public void PreOperationUninstall_ReturnsToWaitingBeforeTheDownload()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveLine("Running PreOperation (1/1)...");
        Assert.Equal(OperationBoardColumn.Installing, tracker.Snapshot.Column);
        Assert.Equal("Uninstalling", tracker.Snapshot.StepKey);

        tracker.ObserveLine("Starting package uninstall...");
        tracker.ObserveLine("Successfully uninstalled");
        Assert.Equal("Uninstalling", tracker.Snapshot.StepKey);
        Assert.Equal(100, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("PreOperation 1 out of 1 finished with result Succeeded");
        Assert.Equal(OperationBoardColumn.Waiting, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);

        tracker.ObserveLine("Downloading https://example.test/app.exe");
        Assert.Equal(OperationBoardColumn.Downloading, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);
    }

    [Fact]
    public void QueueLine_KeepsTheCardInWaiting()
    {
        var tracker = new OperationStepTracker();
        tracker.ObserveStatus(OperationStatus.Running);
        tracker.ObserveLine("Operation on queue (position 2)...");
        Assert.Equal(OperationBoardColumn.Waiting, tracker.Snapshot.Column);
        Assert.Equal(0, tracker.Snapshot.StepPercent);
    }
}
