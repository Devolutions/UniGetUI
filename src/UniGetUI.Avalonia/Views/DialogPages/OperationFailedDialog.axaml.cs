using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.LogPages;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Views.DialogPages;

public partial class OperationFailedDialog : UniGetUI.Avalonia.Views.DialogPages.ImmersiveDialog
{
    private readonly AbstractOperation _operation;

    public OperationFailedDialog(AbstractOperation operation)
    {
        _operation = operation;
        InitializeComponent();
        Title = operation.Metadata.FailureMessage.Split('\n')[0].TrimEnd(':', ' ');

        HeaderContent.Text =
            $"{operation.Metadata.FailureMessage}.\n"
            + CoreTools.Translate(
                "Please see the Command-line Output or refer to the Operation History for further information about the issue."
            );

        PopulateOutput();
        // Line brushes are baked per theme; recolor so they follow a live theme switch.
        ActualThemeVariantChanged += (_, _) => PopulateOutput();

        var closeButton = new Button
        {
            Content = CoreTools.Translate("Close"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "operation-dialog-action" },
        };
        closeButton.Click += (_, _) => Close();

        var primaryButton = operation is PackageOperation pkgOp
            && !PackageOperation.CanRetryClosingLockingApps(pkgOp)
            && PackageOperation.CanIgnoreUpdatesAfterFailure(pkgOp)
            ? BuildIgnoreUpdatesButton(pkgOp)
            : BuildRetryButton(operation);

        ButtonsLayout.Children.Add(primaryButton);
        ButtonsLayout.Children.Add(closeButton);
        Grid.SetColumn(primaryButton, 0);
        Grid.SetColumn(closeButton, 1);
    }

    private void PopulateOutput()
    {
        // Resolve against the actual theme variant; bare FindResource picks the light-theme
        // foreground (near-black) even in dark mode, making normal lines unreadable (#5032).
        var theme = Infrastructure.ThemeHelper.Variant;
        var errorBrush = new SolidColorBrush(Color.Parse("#FF6B6B"));
        var debugBrush = new SolidColorBrush(Color.Parse("#888888"));
        var normalBrush = LookupBrush("SystemControlForegroundBaseHighBrush", theme, Brushes.White);

        var lines = new List<LogLineItem>();
        foreach (var (text, type) in _operation.GetOutput())
        {
            IBrush brush = AbstractOperation.IsErrorLine(type, operationFailed: true)
                ? errorBrush
                : type is AbstractOperation.LineType.VerboseDetails ? debugBrush : normalBrush;
            lines.Add(new LogLineItem(text, brush));
        }
        OutputText.SetLines(lines);
    }

    private static IBrush LookupBrush(string key, ThemeVariant theme, IBrush fallback)
    {
        if (Application.Current?.TryGetResource(key, theme, out var resource) == true && resource is IBrush brush)
            return brush;
        return fallback;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(OutputText.ScrollToBottom, DispatcherPriority.Background);
    }

    private Control BuildIgnoreUpdatesButton(PackageOperation operation)
    {
        var button = new SplitButton
        {
            Content = CoreTools.Translate("Ignore updates for this package"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "operation-dialog-action" },
        };
        button.Click += async (_, _) =>
        {
            Close();
            await UpgradablePackagesLoader.Instance.IgnoreUpdatesAsync(operation.Package);
        };

        var flyout = new MenuFlyout();
        flyout.Items.Add(MenuItem(CoreTools.Translate("Retry"),
            () => { operation.Retry(AbstractOperation.RetryMode.Retry); Close(); }));
        foreach (var item in CollectRetryMenuItems(operation))
            flyout.Items.Add(item);
        button.Flyout = flyout;
        return button;
    }

    private Control BuildRetryButton(AbstractOperation operation)
    {
        if (operation is PackageOperation pkgOp && PackageOperation.CanRetryClosingLockingApps(pkgOp))
        {
            var otherOptions = CollectRetryMenuItems(operation, includeCloseLockingApps: false);
            otherOptions.Insert(0, MenuItem(CoreTools.Translate("Retry"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry); Close(); }));
            return SplitRetryButton(
                operation,
                otherOptions,
                AbstractOperation.RetryMode.Retry_CloseLockingApps,
                CoreTools.Translate("Close them and retry")
            );
        }

        var retryOptions = CollectRetryMenuItems(operation);
        string defaultRetryMode = AbstractOperation.RetryMode.Retry;
        string defaultRetryLabel = CoreTools.Translate("Retry");

        if (retryOptions.Count == 0)
            return SimpleRetryButton(operation, defaultRetryMode, defaultRetryLabel);

        return SplitRetryButton(operation, retryOptions, defaultRetryMode, defaultRetryLabel);
    }

    private List<MenuItem> CollectRetryMenuItems(AbstractOperation operation, bool includeCloseLockingApps = true)
    {
        var retryOptions = new List<MenuItem>();
        if (operation is PackageOperation pkgOp)
        {
            if (includeCloseLockingApps && PackageOperation.CanRetryClosingLockingApps(pkgOp))
                retryOptions.Add(MenuItem(CoreTools.Translate("Close the programs using its files and retry"),
                    () => { operation.Retry(AbstractOperation.RetryMode.Retry_CloseLockingApps); Close(); }));
            AddPackageRetryOptions(retryOptions, operation, pkgOp);
            return retryOptions;
        }

        if (OperatingSystem.IsWindows() && operation is SourceOperation srcOp && !srcOp.ForceAsAdministrator)
        {
            retryOptions.Add(MenuItem(CoreTools.Translate("Retry as administrator"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry_AsAdmin); Close(); }));
        }

        return retryOptions;
    }

    private void AddPackageRetryOptions(
        List<MenuItem> retryOptions,
        AbstractOperation operation,
        PackageOperation pkgOp
    )
    {
        var caps = pkgOp.Package.Manager.Capabilities;

        if (OperatingSystem.IsWindows() && !pkgOp.Options.RunAsAdministrator && caps.CanRunAsAdmin)
            retryOptions.Add(MenuItem(CoreTools.Translate("Retry as administrator"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry_AsAdmin); Close(); }));

        if (!pkgOp.Options.InteractiveInstallation && caps.CanRunInteractively)
            retryOptions.Add(MenuItem(CoreTools.Translate("Retry interactively"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry_Interactive); Close(); }));

        if (PackageOperation.CanRetrySkippingIntegrityChecks(
                pkgOp.Package.Manager, pkgOp.Options, pkgOp.Role, pkgOp.WillRunElevated))
            retryOptions.Add(MenuItem(CoreTools.Translate("Retry skipping integrity checks"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry_SkipIntegrity); Close(); }));

        if (PackageOperation.CanRetryClosingRunningApp(pkgOp))
            retryOptions.Add(MenuItem(CoreTools.Translate("Force-close app and retry"),
                () => { operation.Retry(AbstractOperation.RetryMode.Retry_CloseRunningApp); Close(); }));

        if (RetryAfterRestartService.CanQueue(pkgOp))
            retryOptions.Add(MenuItem(CoreTools.Translate("Retry after the next restart"),
                () => { RetryAfterRestartService.Queue(pkgOp); Close(); }));
        else if (RetryAfterRestartService.IsQueued(pkgOp))
            retryOptions.Add(MenuItem(CoreTools.Translate("Don't retry after the restart"),
                () => { RetryAfterRestartService.Cancel(pkgOp); Close(); }));
    }

    private Control SimpleRetryButton(AbstractOperation operation, string retryMode, string label)
    {
        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "operation-dialog-action" },
        };
        button.Click += (_, _) =>
        {
            operation.Retry(retryMode);
            Close();
        };
        return button;
    }

    private Control SplitRetryButton(
        AbstractOperation operation,
        List<MenuItem> retryOptions,
        string retryMode,
        string label
    )
    {
        var splitButton = new SplitButton
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Classes = { "operation-dialog-action" },
        };
        splitButton.Click += (_, _) =>
        {
            operation.Retry(retryMode);
            Close();
        };
        var flyout = new MenuFlyout();
        foreach (var item in retryOptions)
            flyout.Items.Add(item);
        splitButton.Flyout = flyout;
        return splitButton;
    }

    private static MenuItem MenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }
}
