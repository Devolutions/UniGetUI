using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;
using UniGetUI.Avalonia.Views;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Once, after an update that needed administrator approval, offers to let the Devolutions Agent
/// run such updates without the prompt, when the Agent is there and the setting can be turned on.
/// </summary>
internal static class ElevatedUpdatesTip
{
    private static int _considered;

    public static void Watch(AbstractOperation operation)
    {
        if (!OperatingSystem.IsWindows() || operation is not UpdatePackageOperation update)
            return;

        update.OperationSucceeded += (_, _) => _ = ConsiderAsync(update);
    }

    // Only an update the Agent could have run: its manager is one the broker supports, and its
    // source is not a virtual one (the Local PC source), which the broker never takes.
    internal static bool IsWorthSuggestingAfter(PackageOperation operation) =>
        !Settings.Get(Settings.K.ElevatedUpdatesTipShown)
        && !operation.RanThroughAgent
        && operation.WillRunElevated
        && BrokerRequestBuilder.SupportsManager(operation.Package.Manager.Name)
        && !operation.Package.Source.IsVirtualManager
        && !CoreTools.IsAdministrator();

    private static async Task ConsiderAsync(PackageOperation operation)
    {
        if (!IsWorthSuggestingAfter(operation))
            return;

        // One look at the Agent per run is enough: an update batch would otherwise ask it once
        // per package.
        if (Interlocked.Exchange(ref _considered, 1) == 1)
            return;

        try
        {
            var setting = new ElevatedUpdatesSetting();
            ElevatedUpdatesStatus status = await setting.ReadAsync(CancellationToken.None);
            if (!status.CanTurnOn)
                return;

            // Operations report success from their own thread.
            Dispatcher.UIThread.Post(() =>
            {
                if (Show(setting))
                    Settings.Set(Settings.K.ElevatedUpdatesTipShown, true);
                else
                    // Hidden (automatic updates in the background): offer it after a later update.
                    Interlocked.Exchange(ref _considered, 0);
            });
        }
        catch (Exception ex)
        {
            Logger.Warn("[ElevatedUpdates] Could not check whether to suggest updates without prompts");
            Logger.Warn(ex);
        }
    }

    /// <summary>Shows the tip, unless the window is hidden or minimized. Returns whether it did.</summary>
    private static bool Show(ElevatedUpdatesSetting setting)
    {
        if (MainWindow.Instance is not { IsVisible: true, WindowState: not WindowState.Minimized, DataContext: MainWindowViewModel main })
            return false;

        var toast = new InfoBarViewModel
        {
            Title = CoreTools.Translate("Skip administrator prompts for updates?"),
            Message = CoreTools.Translate("Devolutions Agent can update apps that are already installed without asking for administrator approval each time. Turning this on asks for approval once."),
            Severity = InfoBarSeverity.Informational,
            IsClosable = true,
            IsOpen = true,
            ActionButtonText = CoreTools.Translate("Turn on"),
        };
        toast.ActionButtonCommand = new AsyncRelayCommand(async () =>
        {
            toast.IsOpen = false;
            await TurnOnAsync(setting, main);
        });
        toast.OnClosed = () => main.DismissToast(toast);
        main.ShowToast(toast);
        return true;
    }

    private static async Task TurnOnAsync(ElevatedUpdatesSetting setting, MainWindowViewModel main)
    {
        ElevatedUpdatesChangeOutcome outcome;
        try
        {
            outcome = await setting.TurnOnAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.Error("[ElevatedUpdates] Could not turn on updates without prompts");
            Logger.Error(ex);
            outcome = new(ElevatedUpdatesChangeStatus.Failed, ex.Message);
        }

        if (outcome.Status == ElevatedUpdatesChangeStatus.Canceled)
            return;

        var result = new InfoBarViewModel
        {
            Title = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? CoreTools.Translate("Updates of installed apps no longer ask for administrator approval")
                : CoreTools.Translate("Updates without administrator prompts could not be turned on"),
            Message = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? CoreTools.Translate("You can turn this off in Settings, under Administrator rights.")
                : outcome.Message ?? "",
            Severity = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? InfoBarSeverity.Success
                : InfoBarSeverity.Error,
            IsClosable = true,
            IsOpen = true,
        };
        result.OnClosed = () => main.DismissToast(result);
        main.ShowToast(result);
    }
}
