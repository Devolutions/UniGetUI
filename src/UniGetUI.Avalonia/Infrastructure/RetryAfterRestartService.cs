using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.Views;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.Operations.Reboot;

namespace UniGetUI.Avalonia.Infrastructure;

internal static class RetryAfterRestartService
{
    public static bool CanQueue(PackageOperation operation) => RetryAfterRestartStore.CanQueue(operation);

    public static bool IsQueued(PackageOperation operation)
        => RetryAfterRestartStore.IsQueued(operation.Package.Manager.Id, operation.Package.Id);

    public static void Queue(PackageOperation operation)
    {
        if (!CanQueue(operation))
            return;

        RetryAfterRestartStore.Queue(operation);
        MainWindow.Instance?.UpdateSystemTrayStatus();

        if (MainWindow.Instance is not { } mainWindow)
            return;

        string title = CoreTools.Translate("{0} will be retried after the next restart", operation.Package.Name);
        string message = CoreTools.Translate("Restart your computer when you are ready. UniGetUI will retry it the next time it starts.");
        if (!SystemRestartService.CanShutDown)
        {
            mainWindow.ShowRuntimeNotification(title, message, MainWindow.RuntimeNotificationLevel.Success);
            return;
        }

        mainWindow.ShowActionToast(
            title,
            message,
            CoreTools.Translate("Restart now"),
            () => _ = SystemRestartService.ConfirmAndRestartAsync(mainWindow),
            InfoBarSeverity.Informational
        );
    }

    public static void Cancel(PackageOperation operation)
    {
        RetryAfterRestartStore.Cancel(operation.Package.Manager.Id, operation.Package.Id);
        MainWindow.Instance?.UpdateSystemTrayStatus();
    }

    public static async Task RunDueAsync()
    {
        try
        {
            await PEInterface.WhenManagersLoaded;
            var due = await Task.Run(RetryAfterRestartStore.GetDue);
            if (due.Count == 0)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var started = new List<OperationHistoryRecord>();
                foreach (var record in due)
                {
                    if (OperationHistoryActionService.RunQueuedRetry(record))
                    {
                        RetryAfterRestartStore.Remove(record);
                        started.Add(record);
                    }
                    else
                    {
                        Logger.Warn($"Could not retry the {record.Kind} of {record.PackageId} after the restart: its package manager is not available. UniGetUI will try again the next time it starts");
                    }
                }

                if (started.Count == 0)
                    return;

                Logger.Info($"Retrying {started.Count} operations that were waiting for a restart");
                MainWindow.Instance?.ShowRuntimeNotification(
                    CoreTools.Translate("Retrying after the restart"),
                    started.Count == 1
                        ? CoreTools.Translate(
                            "{0} was waiting for your computer to restart, so UniGetUI is retrying it now",
                            started[0].PackageName.Length > 0 ? started[0].PackageName : started[0].PackageId)
                        : CoreTools.Translate(
                            "{0} operations were waiting for your computer to restart, so UniGetUI is retrying them now",
                            started.Count),
                    MainWindow.RuntimeNotificationLevel.Success
                );
            });
        }
        catch (Exception ex)
        {
            Logger.Error("Could not retry the operations that were waiting for a restart");
            Logger.Error(ex);
        }
    }
}
