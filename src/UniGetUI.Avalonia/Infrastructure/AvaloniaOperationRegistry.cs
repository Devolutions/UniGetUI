using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.Views;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.Operations.Reboot;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Global registry of operations for the Avalonia shell.
/// The operations panel binds to <see cref="OperationViewModels"/>.
/// </summary>
public static class AvaloniaOperationRegistry
{
    /// <summary>Raw operations — kept for compatibility / queue checks.</summary>
    public static readonly ObservableCollection<AbstractOperation> Operations = new();

    /// <summary>Bindable view-models shown in the operations panel.</summary>
    public static readonly AvaloniaList<OperationViewModel> OperationViewModels = new();

    // Mirrors WinUI's MainApp.Tooltip.ErrorsOccurred / RestartRequired
    private static readonly ConcurrentDictionary<AbstractOperation, int> _errorCounts = new();
    private static int _errorsOccurred;
    public static int ErrorsOccurred => _errorsOccurred;
    public static bool AppRestartRequired { get; set; }

    private static bool _shortcutDialogOpen;

    /// <summary>
    /// Register an operation and create its UI view-model.
    /// Must be called before <c>operation.MainThread()</c>.
    /// </summary>
    public static void Add(AbstractOperation op)
    {
        IpcOperationApi.Track(op);
        ElevatedUpdatesTip.Watch(op);
        var vm = new OperationViewModel(op);

        Dispatcher.UIThread.Post(() =>
        {
            if (!Operations.Contains(op))
            {
                Operations.Add(op);
                OperationViewModels.Add(vm);
            }

            // A queued operation must not start in efficiency mode.
            BackgroundEfficiencyMode.Refresh();
        });

        op.OperationStarting += (_, _) =>
        {
            Dispatcher.UIThread.Post(() => ShowOperationProgressNotification(op));
        };

        op.OperationSucceeded += (_, _) =>
        {
            if (_errorCounts.TryRemove(op, out int errCount) && errCount > 0)
                Interlocked.Add(ref _errorsOccurred, -errCount);

            if (!Settings.Get(Settings.K.MaintainSuccessfulInstalls))
                _ = RemoveAfterDelayAsync(op, milliseconds: 4000);

            Dispatcher.UIThread.Post(() => ShowOperationSuccessNotification(op));

            _ = RunPostOperationChecksAsync();
            Dispatcher.UIThread.Post(UpdateTrayStatus);
        };

        op.OperationFailed += (_, _) =>
        {
            _errorCounts.AddOrUpdate(op, 1, (_, n) => n + 1);
            Interlocked.Increment(ref _errorsOccurred);

            Dispatcher.UIThread.Post(() => ShowOperationFailureNotification(op));
            Dispatcher.UIThread.Post(UpdateTrayStatus);
        };

        // Keep the canceled card visible, matching the removed WinUI control, but retain the
        // old short IPC lifetime so canceled operations do not stay tracked indefinitely.
        int cancelHandled = 0;
        op.StatusChanged += (_, status) =>
        {
            if (status is OperationStatus.Canceled && Interlocked.Exchange(ref cancelHandled, 1) == 0)
            {
                WindowsAppNotificationBridge.RemoveProgress(op);
                _ = ForgetTrackingAfterDelayAsync(op, milliseconds: 2500);
            }

            Dispatcher.UIThread.Post(UpdateTrayStatus);
        };

        // Record history once the run has ended. The terminal success/failure/cancel line is appended
        // AFTER the OperationSucceeded/Failed/Finished events fire, so recording during those events
        // would persist truncated output and a wrong failure summary (and read the log concurrently
        // with the writer). RunEnded comes after that line and before anything awaiting the run
        // resumes, so a retry cannot reset what describes the run (its route, its exit code) first.
        // The outcome is the one the run published (RunOutcome): a cancellation that comes in after
        // the run finished (Cancel() saw it running) can set Status to Canceled before this reads it.
        var historyLock = new object();
        OperationStatus? finishedStatus = null;
        op.OperationFinished += (_, _) =>
        {
            _ = RunElevationCleanupAsync();
            lock (historyLock)
                finishedStatus = op.RunOutcome ?? op.Status;
        };
        // RunEnded may run on the UI thread (a run refused before it starts): the record is taken
        // there, before a retry can change the operation, and written on a worker.
        op.RunEnded += (_, _) =>
        {
            OperationStatus? status;
            lock (historyLock)
            {
                status = finishedStatus;
                finishedStatus = null;
            }
            if (status is { } completed
                && CaptureOperationHistory(op, StatusStringFor(completed)) is { } record)
                _ = Task.Run(() => SaveOperationHistory(record));
        };
    }

    public static void RetryFailed()
    {
        var failed = OperationViewModels
            .Where(vm => vm.Operation.Status is OperationStatus.Failed
                && PackageOperation.IsWorthRetryingInBulk(vm.Operation))
            .ToList();
        foreach (var vm in failed)
            vm.Operation.Retry(AbstractOperation.RetryMode.Retry);
    }

    public static void ClearSuccessful()
    {
        var succeeded = OperationViewModels
            .Where(vm => vm.Operation.Status is OperationStatus.Succeeded)
            .ToList();
        foreach (var vm in succeeded)
            Remove(vm);
    }

    public static void ClearFinished()
    {
        var finished = OperationViewModels
            .Where(vm => vm.Operation.Status
                is OperationStatus.Succeeded or OperationStatus.Failed or OperationStatus.Canceled)
            .ToList();
        foreach (var vm in finished)
            Remove(vm);
    }

    public static void CancelAll()
    {
        var active = OperationViewModels
            .Where(vm => vm.Operation.Status is OperationStatus.Running or OperationStatus.InQueue)
            .ToList();
        foreach (var vm in active)
            vm.Operation.Cancel();
    }

    /// <summary>Remove a view-model (and its backing operation) from the panel. Called by the Close button.</summary>
    public static void Remove(OperationViewModel vm)
    {
        if (_errorCounts.TryRemove(vm.Operation, out int errCount) && errCount > 0)
            Interlocked.Add(ref _errorsOccurred, -errCount);

        Dispatcher.UIThread.Post(() =>
        {
            OperationViewModels.Remove(vm);
            Operations.Remove(vm.Operation);
            UpdateTrayStatus();
        });
        AbstractOperation.RemoveFromQueue(vm.Operation);
        if (vm.Operation.Status is not (OperationStatus.InQueue or OperationStatus.Running))
        {
            IpcOperationApi.ForgetTracking(vm.Operation.Metadata.Identifier);
        }
    }

    private static async Task ForgetTrackingAfterDelayAsync(AbstractOperation op, int milliseconds)
    {
        await Task.Delay(milliseconds);
        if (op.Status is not (OperationStatus.InQueue or OperationStatus.Running))
            IpcOperationApi.ForgetTracking(op.Metadata.Identifier);
    }

    private static async Task RemoveAfterDelayAsync(AbstractOperation op, int milliseconds)
    {
        await Task.Delay(milliseconds);

        if (_errorCounts.TryRemove(op, out int errCount) && errCount > 0)
            Interlocked.Add(ref _errorsOccurred, -errCount);

        Dispatcher.UIThread.Post(() =>
        {
            var vm = OperationViewModels.FirstOrDefault(v => v.Operation == op);
            if (vm is not null) OperationViewModels.Remove(vm);
            Operations.Remove(op);
            UpdateTrayStatus();
            if (op.Status is not (OperationStatus.InQueue or OperationStatus.Running))
            {
                IpcOperationApi.ForgetTracking(op.Metadata.Identifier);
            }
            UpdateTrayStatus();
        });
    }

    private static void UpdateTrayStatus()
    {
        // Runs whenever an operation is added, removed or changes status.
        BackgroundEfficiencyMode.Refresh();

        if (Application.Current?.ApplicationLifetime
                is IClassicDesktopStyleApplicationLifetime { MainWindow: UniGetUI.Avalonia.Views.MainWindow mw })
            mw.UpdateSystemTrayStatus();
    }

    private static void ShowOperationProgressNotification(AbstractOperation op)
    {
        if (Settings.AreProgressNotificationsDisabled())
            return;

        string title = op.Metadata.Title.Length > 0
            ? op.Metadata.Title
            : CoreTools.Translate("Operation in progress");

        string message = op.Metadata.Status.Length > 0
            ? op.Metadata.Status
            : CoreTools.Translate("Please wait...");

        AccessibilityAnnouncementService.Announce(
            $"{title}. {message}",
            AutomationLiveSetting.Polite);

        if (OperatingSystem.IsWindows()) WindowsAppNotificationBridge.ShowProgress(op);
        else if (OperatingSystem.IsMacOS()) MacOsNotificationBridge.ShowProgress(op);
    }

    private static void ShowOperationSuccessNotification(AbstractOperation op)
    {
        if (Settings.AreSuccessNotificationsDisabled())
            return;

        string title = OperationNotificationText.SuccessTitle(op);
        string message = OperationNotificationText.SuccessMessage(op);

        AccessibilityAnnouncementService.Announce(
            $"{title}. {message}",
            AutomationLiveSetting.Polite);

        WindowsAppNotificationBridge.RemoveProgress(op);

        if (OperatingSystem.IsWindows()) WindowsAppNotificationBridge.ShowSuccess(op);
        else if (OperatingSystem.IsMacOS()) MacOsNotificationBridge.ShowSuccess(op);
    }

    private static void ShowOperationFailureNotification(AbstractOperation op)
    {
        if (Settings.AreErrorNotificationsDisabled())
            return;

        string title = op.Metadata.FailureTitle.Length > 0
            ? op.Metadata.FailureTitle
            : CoreTools.Translate("Failed");

        string message = op.Metadata.FailureMessage.Length > 0
            ? op.Metadata.FailureMessage
            : CoreTools.Translate("An error occurred while processing this package");

        AccessibilityAnnouncementService.Announce(
            $"{title}. {message}",
            AutomationLiveSetting.Assertive);

        WindowsAppNotificationBridge.RemoveProgress(op);

        if (OperatingSystem.IsWindows()) WindowsAppNotificationBridge.ShowError(op);
        else if (OperatingSystem.IsMacOS()) MacOsNotificationBridge.ShowError(op);

        if (op is PackageOperation packageOperation && PackageOperation.CanRetryClosingLockingApps(packageOperation))
            ShowCloseLockingAppsToast(packageOperation, title, message);
    }

    private static void ShowCloseLockingAppsToast(PackageOperation op, string title, string message)
    {
        if (MainWindow.Instance is not { } mainWindow)
            return;

        InfoBarViewModel? toast = null;
        EventHandler<OperationStatus>? onStatusChanged = null;
        onStatusChanged = (_, status) =>
        {
            if (status is OperationStatus.Failed)
                return;
            op.StatusChanged -= onStatusChanged;
            if (toast is not null)
                Dispatcher.UIThread.Post(() => mainWindow.DismissToast(toast));
        };

        toast = mainWindow.ShowActionToast(
            title,
            message,
            CoreTools.Translate("Close them and retry"),
            () =>
            {
                op.StatusChanged -= onStatusChanged;
                if (op.Status is OperationStatus.Failed && PackageOperation.CanRetryClosingLockingApps(op))
                    op.Retry(AbstractOperation.RetryMode.Retry_CloseLockingApps);
            },
            secondaryActionText: RetryAfterRestartService.CanQueue(op) || RetryAfterRestartService.IsQueued(op)
                ? CoreTools.Translate("Retry after the next restart")
                : null,
            secondaryAction: () =>
            {
                op.StatusChanged -= onStatusChanged;
                if (op.Status is OperationStatus.Failed)
                    RetryAfterRestartService.Queue(op);
            },
            onClosed: () => op.StatusChanged -= onStatusChanged
        );
        op.StatusChanged += onStatusChanged;
    }

    private static string StatusStringFor(OperationStatus status) => status switch
    {
        OperationStatus.Succeeded => OperationHistoryRecord.StatusSucceeded,
        OperationStatus.Failed => OperationHistoryRecord.StatusFailed,
        OperationStatus.Canceled => OperationHistoryRecord.StatusCanceled,
        _ => status.ToString().ToLowerInvariant(),
    };

    private static OperationHistoryRecord? CaptureOperationHistory(AbstractOperation op, string status)
    {
        try
        {
            return OperationHistoryRecord.FromOperation(op, status);
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to read the operation for its history");
            Logger.Warn(ex);
            return null;
        }
    }

    private static void SaveOperationHistory(OperationHistoryRecord record)
    {
        try
        {
            OperationHistoryStore.Add(record);
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to write operation history");
            Logger.Warn(ex);
        }
    }

    private static async Task RunElevationCleanupAsync()
    {
        // Let all remaining operations settle before making decisions
        await Task.Delay(500);

        long generation = await Dispatcher.UIThread.InvokeAsync(() =>
            Operations.Any(o => o.Status is OperationStatus.Running or OperationStatus.InQueue)
                ? -1L
                : CoreTools.UACCacheGeneration);

        if (generation < 0)
            return;

        if (Settings.Get(Settings.K.DoCacheAdminRightsForBatches))
        {
            if (await CoreTools.ResetUACForCurrentProcess(generation))
                Logger.Info("Clearing UAC prompt since there are no remaining operations");
        }
        else
        {
            await CoreTools.InvalidateUACCacheState(generation);
        }
    }

    private static async Task RunPostOperationChecksAsync()
    {
        // Let all remaining operations settle before making decisions
        await Task.Delay(500);

        if (!HasActiveOperations())
        {
            var unknownShortcuts = GetPendingDesktopShortcuts();

            if (unknownShortcuts.Count > 0 || HasPendingStartMenuShortcuts())
            {
                if (OperatingSystem.IsWindows())
                {
                    if (Views.MainWindow.IsWindowOnScreen)
                        Dispatcher.UIThread.Post(() => _ = AutoOpenShortcutsDialogAsync(unknownShortcuts));
                }
                else if (OperatingSystem.IsMacOS() && unknownShortcuts.Count > 0)
                {
                    MacOsNotificationBridge.ShowNewShortcutsNotification(unknownShortcuts);
                }
            }
        }
    }

    public static bool HasActiveOperations()
        => Operations.Any(o => o.Status is OperationStatus.Running or OperationStatus.InQueue);

    public static void PromptPendingShortcutsIfAny()
    {
        if (!OperatingSystem.IsWindows()) return;
        var unknownShortcuts = GetPendingDesktopShortcuts();
        if (unknownShortcuts.Count == 0 && !HasPendingStartMenuShortcuts()) return;
        Dispatcher.UIThread.Post(() => _ = AutoOpenShortcutsDialogAsync(unknownShortcuts));
    }

    private static List<string> GetPendingDesktopShortcuts()
    {
        return Settings.Get(Settings.K.AskToDeleteNewDesktopShortcuts)
            ? DesktopShortcutsDatabase.GetUnknownShortcuts()
            : [];
    }

    private static bool HasPendingStartMenuShortcuts()
    {
        return Settings.Get(Settings.K.AskAboutNewStartMenuShortcuts)
            && StartMenuShortcutsDatabase.GetPendingShortcuts().Count > 0;
    }

    private static async Task AutoOpenShortcutsDialogAsync(IReadOnlyList<string> shortcuts)
    {
        if (_shortcutDialogOpen) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
            return;

        var pending = shortcuts.ToList();
        _shortcutDialogOpen = true;
        try
        {
            bool startMenuPending = HasPendingStartMenuShortcuts();
            var scope = (pending.Count > 0, startMenuPending) switch
            {
                (true, true) => ShortcutDialogScope.All,
                (false, true) => ShortcutDialogScope.StartMenu,
                _ => ShortcutDialogScope.Desktop,
            };

            await new Views.ManageShortcutsWindow(
                pending.Count > 0 ? pending : null,
                scope
            ).ShowDialog(owner);
        }
        finally
        {
            _shortcutDialogOpen = false;
            foreach (var shortcut in pending)
                DesktopShortcutsDatabase.RemoveFromUnknownShortcuts(shortcut);
        }
    }
}
