using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Operations.LockedFiles;

namespace UniGetUI.PackageOperations;

public class CloseLockingProcessesOperation : AbstractOperation
{
    private readonly IReadOnlyList<LockingProcess> _processes;

    public CloseLockingProcessesOperation(IReadOnlyList<LockingProcess> processes)
        : base(false)
    {
        _processes = processes;
        string names = LockingProcessNames.Join(processes);
        Metadata.Status = CoreTools.Translate("Closing {0}", names);
        Metadata.Title = CoreTools.Translate("Closing {0}", names);
        Metadata.OperationInformation = " ";
        Metadata.SuccessTitle = CoreTools.Translate("Done!");
        Metadata.SuccessMessage = CoreTools.Translate("Done!");
        Metadata.FailureTitle = CoreTools.Translate("Failed to close process");
        Metadata.FailureMessage = CoreTools.Translate("The process(es) {0} could not be closed", names);
    }

    protected override void ApplyRetryAction(string retryMode) { }

    protected override async Task<OperationVeredict> PerformOperation()
    {
        try
        {
            foreach (var process in _processes)
            {
                Line(
                    $"Asking {process.DisplayName} (pid={process.ProcessId}) to close...",
                    LineType.Information
                );
            }

            var stillRunning = await Task.Run(() => LockingProcessFinder.Close(_processes, CancellationToken), CancellationToken);
            CancellationToken.ThrowIfCancellationRequested();

            foreach (var process in stillRunning)
            {
                Line(
                    $"{process.DisplayName} (pid={process.ProcessId}) is still running",
                    LineType.Error
                );
            }

            return stillRunning.Count > 0 ? OperationVeredict.Failure : OperationVeredict.Success;
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            return OperationVeredict.Canceled;
        }
        catch (Exception ex)
        {
            Line(ex.ToString(), LineType.Error);
            return OperationVeredict.Failure;
        }
    }

    public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
}
