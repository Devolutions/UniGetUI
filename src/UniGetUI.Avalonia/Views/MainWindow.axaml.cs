using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniGetUI.Avalonia.Extensions;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Avalonia.Views.DialogPages;
using UniGetUI.Avalonia.Views.Pages;
using UniGetUI.Core.Classes;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.Avalonia.Views;

public enum PageType
{
    Discover,
    Updates,
    Installed,
    Bundles,
    Settings,
    Managers,
    OwnLog,
    ManagerLog,
    OperationHistory,
    Help,
    ReleaseNotes,
    About,
    Quit,
    Null, // Used for initializers
    Catalog,
    CatalogEditor,
    GitRepositories,
    ManagerHealth,
    AgentSkills,
    Xcode,
    Drivers,
    More,
}

public partial class MainWindow : Window
{
    private const string FORCE_NATIVE_LINUX_DECORATIONS_ENVIRONMENT_VARIABLE = "UNIGETUI_FORCE_NATIVE_LINUX_DECORATIONS";

    // Back/toggle button size on macOS. The native title bar is ~28 px tall and the traffic lights are
    // centred in it, so a button sharing that centre line has to fit inside those 28 px — the 32 px
    // AXAML size would overflow past the top of the window (see SetupTitleBar).
    private const double MAC_TITLE_BAR_CONTROL_SIZE = 24;

    // Gap between the window edge and the floating glass sidebar panel on macOS.
    private const double MAC_GLASS_INSET = 8;

    // Trailing title-bar search field on macOS: its full width, and how far it may shrink.
    private const double MAC_SEARCH_MAX_WIDTH = 358;
    private const double MAC_SEARCH_MIN_WIDTH = 140;
    private const double MAC_SEARCH_TRAILING_INSET = 12;

    private const double TITLE_BAR_SEARCH_MIN_WIDTH = 200;
    private double _titleBarTextWidth = -1;
    private string? _titleBarTextMeasured;

    // Round close button on the leading edge of macOS sheets (in-window dialogs).
    private const double MAC_SHEET_CLOSE_SIZE = 28;
    private const double MAC_SHEET_CLOSE_INSET = 14;

    // Centre line of the macOS traffic lights, measured from the top of the window: they sit centred in
    // the native 28 px NSTitlebarContainerView. This can't be read back from WindowDecorationMargin,
    // because ExtendClientAreaTitleBarHeightHint makes that report our requested 44 px instead.
    private const double MAC_TRAFFIC_LIGHT_CENTER_Y = 14;

    // Left inset for the title-bar row on macOS. The close/minimise/zoom cluster ends ~59 px in, and
    // the row's first glyph starts 4 px past this inset (the button's padding), so this leaves a ~21 px
    // gap — enough for the row to read as separate from the window buttons rather than crowding them.
    private const double MAC_TRAFFIC_LIGHT_INSET = 76;

    // Space between the glass sidebar panel's edge and the close (red) button.
    private const double MAC_TRAFFIC_LIGHT_PANEL_PADDING = 12;

    // Space between the zoom (green) button and the first title-bar control, when its frame can be read.
    private const double MAC_TRAFFIC_LIGHT_GAP = 14;

    // Last zoom button frame read on macOS; logged when it changes, to diagnose title-bar alignment.
    private Rect? _lastMacZoomButtonFrame;

    // Last known macOS title-bar height; seeded with the requested height for the window's first layout
    // pass and while fullscreen reports a collapsed decoration margin.
    private double _macTitleBarHeight = 44;

    // Workaround for Avalonia 12 issue #21160 / #21212: BorderOnly + ExtendClientArea
    // strips WS_CAPTION / WS_THICKFRAME, which makes DWM disable Aero Snap drag-to-top,
    // Win+Up, and the maximize/minimize/restore animations. Re-add those bits on every
    // style change. WM_GETMINMAXINFO is also overridden because Avalonia's default values
    // on the primary monitor make Aero Snap maximize to the current window size (no-op).
    // Targeted upstream fix in Avalonia 12.1.
    private const uint WM_STYLECHANGING = 0x007C;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint WM_NCCALCSIZE = 0x0083;
    private const uint WM_NCPAINT = 0x0085;
    // Snap Layouts: DWM shows the maximize flyout only when WM_NCHITTEST reports HTMAXBUTTON
    // over the button. That routes the button's input through non-client messages, so the
    // click and hover/press visuals are driven from the WndProc below (the Avalonia Button
    // no longer sees pointer events there).
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_NCMOUSEMOVE = 0x00A0;
    private const uint WM_NCMOUSELEAVE = 0x02A2;
    private const uint WM_NCLBUTTONDOWN = 0x00A1;
    private const uint WM_NCLBUTTONUP = 0x00A2;
    private const uint WM_NCLBUTTONDBLCLK = 0x00A3;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_SHOWWINDOW = 0x0018;
    private const nint SIZE_RESTORED = 0;
    private const nint SIZE_MAXIMIZED = 2;
    private const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;
    private const nint SC_MAXIMIZE = 0xF030;
    private const nint SC_RESTORE = 0xF120;
    private const int HTNOWHERE = 0;
    private const int HTCLIENT = 1;
    private const int HTMAXBUTTON = 9;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const uint TME_LEAVE = 0x0002;
    private const uint TME_NONCLIENT = 0x0010;
    private const int GWL_STYLE = -16;
    private const uint WS_CAPTION = 0x00C00000;
    private const uint WS_THICKFRAME = 0x00040000;
    private const uint WS_MINIMIZEBOX = 0x00020000;
    private const uint WS_MAXIMIZEBOX = 0x00010000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    // DWM attributes for the native Windows 11 Mica look: rounded corners and an
    // accent-colored window border that tracks focus.
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWCP_ROUND = 2;
    private const int WINDOW_BORDER_COLOR_LIGHT = 0x00B9B9B9;
    private const int WINDOW_BORDER_COLOR_DARK = 0x004A4A4A;

    private bool _focusSidebarSelectionOnNextPageChange;
    private bool _maxButtonHover;
    private bool _maxButtonPressed;
    private TrayService? _trayService;
    private bool _allowClose;
    private bool _showingHiddenTrayIconNotice;
    private readonly ApplicationShutdownCoordinator _shutdownCoordinator = new();

    // Saved outer size (DIPs) awaiting a native, exact restore in OnOpened on Windows.
    private double _pendingRestoreWidth;
    private double _pendingRestoreHeight;
    private const double DefaultWindowWidth = 1450;
    private const double DefaultWindowHeight = 900;
    private WindowPlacementResult? _unsavedPlacement;
    private bool _unsavedPlacementIsMaximized;
    private WindowPlacementResult? _normalPlacement;
    private bool _hasOpened;

    // Last user-chosen height (px) of the operations panel; restored when re-expanded.
    private double _operationsPanelHeight = 240;
    private bool _userResizedPanel;
    private readonly HashSet<OperationViewModel> _badgeSubscriptions = new();
    private readonly SemaphoreSlim _modalTransitionSemaphore = new(1, 1);
    private readonly List<ImmersiveDialog> _modalStack = new();
    private readonly Dictionary<ImmersiveDialog, Control?> _modalFocusHistory = new();
    private readonly Dictionary<ImmersiveDialog, (double MinWidth, double MinHeight)> _modalMinimumSizeHistory = new();
    private readonly List<UniGetUiWebView> _webViewsHiddenForModal = new();
    private IDisposable? _modalTitleSubscription;
    private Control? _focusBeforeModal;
    private bool _modalBackdropPressed;

    public enum RuntimeNotificationLevel
    {
        Progress,
        Success,
        Error,
    }

    public static MainWindow? Instance { get; private set; }

    // True while the window is on screen (visible and not minimized). Read from any thread by
    // the notification bridge to suppress OS toasts while the user is looking at the app.
    private static volatile bool _isOnScreen;
    public static bool IsWindowOnScreen => _isOnScreen;

    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext!;

    internal void RefreshOperationsBoard() => ViewModel.RefreshOperationsBoardMode();
    public PageType CurrentPage => ViewModel.CurrentPage_t;
    public bool SoftwareCatalogEnabled => ViewModel.Sidebar.SoftwareCatalogEnabled;
    public bool CatalogEditorEnabled => ViewModel.Sidebar.CatalogEditorEnabled;
    public bool GitRepositoriesEnabled => ViewModel.Sidebar.GitRepositoriesEnabled;
    public GitRepositoriesViewModel? GitRepositories => ViewModel.GitRepositories;
    public DriversViewModel? Drivers => ViewModel.Drivers;
    public void SetGitRepositoriesEnabled(bool enabled) => ViewModel.SetGitRepositoriesEnabled(enabled);
    public void SetExtensionEnabled(PageType page, bool enabled) => ViewModel.SetExtensionEnabled(page, enabled);
#if UNIGETUI_XCODE_EXTENSION
    public bool XcodeEnabled => ViewModel.Sidebar.XcodeEnabled;
    public XcodeViewModel? Xcode => ViewModel.Xcode;
    public XcodeAccountViewModel XcodeAccount => ViewModel.XcodeAccount;
    public void SetXcodeEnabled(bool enabled) => ViewModel.SetXcodeEnabled(enabled);
#endif

    public MainWindow()
    {
        UiAutomationGuard.Attach(this);
        Instance = this;
        DataContext = new MainWindowViewModel();
        InitializeComponent();
        OperationsBoard.CardTapped += (_, operation) => operation.ShowDetailsCommand.Execute(null);
        if (OperatingSystem.IsWindows())
        {
            // WinUI's caption button uses ChromeRestore (U+E923). Windows 11 supplies it
            // through Segoe Fluent Icons; Windows 10 exposes the same symbol in MDL2 Assets.
            RestoreIcon.FontFamily = new FontFamily(
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                    ? "Segoe Fluent Icons"
                    : "Segoe MDL2 Assets");
        }
        SetupTitleBar();
        SetupTitleBarFocusOpacity();
        PlatformShortcuts.AdaptAcceleratorKeys(this);
        SetupMacMenuBar();
        SetupResponsiveRail();

        RestoreGeometry();

        KeyDown += Window_KeyDown;
        AddHandler(KeyDownEvent, Window_KeyDownTunnel, RoutingStrategies.Tunnel);
        ViewModel.CurrentPageChanged += OnCurrentPageChanged;
        // Title-bar back button: visible whenever there's somewhere to go back to (mirrors WinUI's TitleBar.IsBackButtonVisible).
        ViewModel.CanGoBackChanged += (_, canGoBack) => BackButton.IsVisible = canGoBack;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Operations.CollectionChanged += OnOperationsCollectionChanged;
        OperationsSplitter.DragCompleted += OnOperationsSplitterDragCompleted;
        SyncBadgeSubscriptions();
        UpdateOperationsPanelRow();

        Resized += (_, _) => _ = SaveGeometryAsync();
        ModalLayer.SizeChanged += (_, _) => UpdateModalSurfaceSize();
        PositionChanged += (_, _) => _ = SaveGeometryAsync();
        IdleMemoryTrimmer.IsAppInBackground = static () => !_isOnScreen;
        Activated += (_, _) =>
        {
            SetFocusedCaretVisible(true);
            ViewModel.RefreshOperationsBoardMode();
        };
        Deactivated += (_, _) => SetFocusedCaretVisible(false);
        this.GetObservable(WindowStateProperty).SubscribeValue(state => { SyncShowWindowState(state); UpdateOnScreenState(); _ = SaveGeometryAsync(); });
        this.GetObservable(IsVisibleProperty).SubscribeValue(_ => UpdateOnScreenState());

        _trayService = new TrayService(this);
        _trayService.UpdateStatus();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _hasOpened = true;
        if (!OperatingSystem.IsWindows())
            return;

        // Install the hook so future style-change attempts by Avalonia can't re-strip our bits.
        Win32Properties.AddWndProcHookCallback(this, OnWindowsWndProc);

        // The initial strip already happened during Show() (before this hook could catch it),
        // so manually OR our bits back into the current style. DWM picks them up immediately
        // and starts honouring Aero Snap / Win+Up / native maximize animations again.
        if (TryGetPlatformHandle()?.Handle is { } handle && handle != 0)
        {
            nint current = NativeMethods.GetWindowLongPtr(handle, GWL_STYLE);
            nint updated = (nint)((nuint)current | WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
            if (updated != current)
            {
                NativeMethods.SetWindowLongPtr(handle, GWL_STYLE, updated);
                // Trigger WM_NCCALCSIZE so our hook runs against the new style.
                NativeMethods.SetWindowPos(handle, 0, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }

        SetupMicaAndAccentBorder();
        UpdateDwmFrame();

        ActualThemeVariantChanged += (_, _) =>
        {
            if (MicaWindowHelper.IsMicaEnabled()
                && TryGetPlatformHandle()?.Handle is { } themeHandle && themeHandle != 0)
                ApplyWindowBorderColor(themeHandle);
        };

        // Restore the saved size as an exact outer rect in physical pixels. Because our
        // WM_NCCALCSIZE keeps client == window rect, this round-trips with SaveGeometry with no
        // frame drift, unlike Avalonia's Width/Height setter (see RestoreGeometry).
        if (_pendingRestoreWidth > 0 && _pendingRestoreHeight > 0
            && WindowState is WindowState.Normal or WindowState.Maximized
            && TryGetPlatformHandle()?.Handle is { } sizeHandle && sizeHandle != 0)
        {
            uint dpi = NativeMethods.GetDpiForWindow(sizeHandle);
            if (dpi == 0) dpi = 96;
            double scale = dpi / 96.0;
            int widthPx = (int)Math.Round(_pendingRestoreWidth * scale);
            int heightPx = (int)Math.Round(_pendingRestoreHeight * scale);
            if (WindowState == WindowState.Normal)
            {
                NativeMethods.SetWindowPos(sizeHandle, 0, 0, 0, widthPx, heightPx,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else
            {
                var placement = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
                if (NativeMethods.GetWindowPlacement(sizeHandle, ref placement))
                {
                    placement.rcNormalPosition.Right = placement.rcNormalPosition.Left + widthPx;
                    placement.rcNormalPosition.Bottom = placement.rcNormalPosition.Top + heightPx;
                    NativeMethods.SetWindowPlacement(sizeHandle, ref placement);
                }
            }
        }
        _pendingRestoreWidth = _pendingRestoreHeight = 0;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The lifetime only closes the window for a session end that App let through, and cancelling
        // here would still make Avalonia abort the logout.
        if (e.CloseReason == WindowCloseReason.OSShutdown)
        {
            _allowClose = true;
            ReleaseWindowResources();
            base.OnClosing(e);
            return;
        }

        if (!_allowClose && (OperatingSystem.IsMacOS() || !Settings.Get(Settings.K.DisableSystemTray)))
        {
            e.Cancel = true;
            if (_showingHiddenTrayIconNotice)
                return;

            // Without a tray icon nothing on screen shows that UniGetUI is still running, so say it once.
            // macOS keeps the app in the Dock, which already makes that visible.
            if (!OperatingSystem.IsMacOS()
                && !Settings.IsSystemTrayIconVisible()
                && !Settings.Get(Settings.K.ShownHiddenTrayIconNotice))
            {
                _ = ShowHiddenTrayIconNoticeThenHideAsync();
                return;
            }

            ViewModel.ClearAllSearchQueries();
            Hide();
            return;
        }

        e.Cancel = true;
        QuitApplication();
    }

    private async Task ShowHiddenTrayIconNoticeThenHideAsync()
    {
        _showingHiddenTrayIconNotice = true;
        try
        {
            Settings.Set(Settings.K.ShownHiddenTrayIconNotice, true);
            var dialog = new ImmersiveConfirmationDialog(
                CoreTools.Translate("UniGetUI is still running"),
                new TextBlock
                {
                    Text = CoreTools.Translate("UniGetUI keeps running in the background and checking for updates, without a system tray icon. To reopen it, launch UniGetUI again. To exit, use More > Quit UniGetUI in the navigation menu. You can change this in Settings > User interface preferences."),
                    FontSize = 14,
                    LineHeight = 20,
                    TextWrapping = TextWrapping.Wrap,
                },
                CoreTools.Translate("OK"),
                CoreTools.Translate("Quit UniGetUI"));
            await dialog.ShowDialog(this);

            if (dialog.Result is false)
            {
                QuitApplication();
                return;
            }

            ViewModel.ClearAllSearchQueries();
            Hide();
        }
        catch (Exception ex)
        {
            Logger.Error("Could not show the background notice:");
            Logger.Error(ex);
            Hide();
        }
        finally
        {
            _showingHiddenTrayIconNotice = false;
        }
    }

    private void ReleaseWindowResources()
    {
        ViewModel.StopExtensions();
        SaveGeometryNow();
        AvaloniaAutoUpdater.ReleaseLockForAutoupdate_Window = true;
        _trayService?.Dispose();
        _trayService = null;
    }

    private void Window_KeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Tab || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || ModalLayer.IsVisible)
            return;

        _focusSidebarSelectionOnNextPageChange = true;
        ViewModel.NavigateTo(e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            ? MainWindowViewModel.GetPreviousPage(ViewModel.CurrentPage_t, ViewModel.ShortcutPages)
            : MainWindowViewModel.GetNextPage(ViewModel.CurrentPage_t, ViewModel.ShortcutPages));
        e.Handled = true;
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        // A WinUI ContentDialog is a true modal scope: background navigation and package-page
        // shortcuts must not run while keyboard focus is inside the dialog.
        if (ModalLayer.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                (ModalContent.Content as ImmersiveDialog)?.Close();
                e.Handled = true;
            }
            return;
        }

        // ⌘ on macOS, Ctrl elsewhere. Handled keys are marked so the macOS menu bar's key
        // equivalents for the same actions don't run them a second time.
        bool isCtrl = PlatformShortcuts.HasPrimary(e.KeyModifiers);
        bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (!isCtrl && !isShift && e.Key == Key.F1)
        {
            ViewModel.NavigateTo(PageType.Help);
            e.Handled = true;
        }
        // On macOS ⌘Q is the application menu's Quit; only ⌘W closes the window here.
        else if (isCtrl && (e.Key == Key.W || (e.Key == Key.Q && !OperatingSystem.IsMacOS())))
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (e.Key == Key.R && isCtrl))
        {
            TriggerPageReload();
            e.Handled = true;
        }
        else if (e.Key == Key.F && isCtrl)
        {
            TriggerPageSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.A && isCtrl)
        {
            TriggerPageSelectAll();
            e.Handled = true;
        }
        else if (isCtrl && !isShift && e.Key is >= Key.D1 and <= Key.D9
                 && e.Key - Key.D1 <= ViewModel.ShortcutPages.Length)
        {
            var pages = ViewModel.ShortcutPages;
            int index = e.Key - Key.D1;
            _focusSidebarSelectionOnNextPageChange = true;
            ViewModel.NavigateTo(index == pages.Length ? PageType.More : pages[index]);
            e.Handled = true;
        }
        else if (isCtrl && !isShift && (e.Key == Key.D || (OperatingSystem.IsMacOS() && e.Key == Key.I)))
        {
            TriggerPageDetails();
            e.Handled = true;
        }
        else if (isCtrl && isShift && (e.Key == Key.D || (OperatingSystem.IsMacOS() && e.Key == Key.I)))
        {
            TriggerPageDetailsPane();
            e.Handled = true;
        }
    }

    // The page that receives Reload/Find/Select All/Details, or null while a dialog is open; shared
    // by the keyboard shortcuts and the macOS menu bar so both apply the same rule.
    private IKeyboardShortcutListener? PageShortcutListener
        => ModalLayer.IsVisible ? null : ViewModel.CurrentPageContent as IKeyboardShortcutListener;

    private void TriggerPageReload() => PageShortcutListener?.ReloadTriggered();

    private void TriggerPageSearch() => PageShortcutListener?.SearchTriggered();

    private void TriggerPageSelectAll() => PageShortcutListener?.SelectAllTriggered();

    private void TriggerPageDetails() => PageShortcutListener?.DetailsTriggered();

    private IDetailsPaneHost? PageDetailsPaneHost
        => PageShortcutListener is IDetailsPaneHost { CanToggleDetailsPane: true } host ? host : null;

    private void TriggerPageDetailsPane() => PageDetailsPaneHost?.ToggleDetailsPane();

    private void OnCurrentPageChanged(object? sender, PageType pageType)
    {
        // Like WinUI's NavigationView: picking a page collapses the sliding flyout back to the rail.
        // A docked pane stays put (it's a persistent inline pane, not a transient overlay).
        if (!ViewModel.Sidebar.Docked)
            ViewModel.Sidebar.IsPaneOpen = false;

        if (!_focusSidebarSelectionOnNextPageChange)
            return;

        _focusSidebarSelectionOnNextPageChange = false;
        Dispatcher.UIThread.Post(() => ActiveSidebar()?.FocusSelectedItem(), DispatcherPriority.Background);
    }

    private SidebarView? ActiveSidebar()
    {
        Control host = ViewModel.Sidebar.OverlayActive ? NavFlyout
            : ViewModel.Sidebar.NavDockVisible ? NavDock
            : NavRail;

        return host.GetVisualDescendants().OfType<SidebarView>().FirstOrDefault();
    }

    private void BackButton_Click(object? sender, RoutedEventArgs e) => ViewModel.NavigateBack();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.OperationsPanelExpanded)
                           or nameof(MainWindowViewModel.OperationsPanelVisible)
                           or nameof(MainWindowViewModel.OperationsBoardVisible))
        {
            UpdateOperationsPanelRow();
            ScheduleOperationsAutoSize();
        }

        // Expanding the panel while an operation has failed jumps to that op (the failure
        // badge on the chevron is what drew the user here).
        if (e.PropertyName is nameof(MainWindowViewModel.OperationsPanelExpanded)
            && ViewModel.OperationsPanelExpanded)
            ScrollToFirstFailedOperation();
    }

    private void ScrollToFirstFailedOperation()
    {
        if (ViewModel.FirstFailedOperation is not { } failed)
            return;

        // Defer until the just-shown list has laid out its containers.
        Dispatcher.UIThread.Post(() =>
        {
            if (OperationsList.ContainerFromItem(failed) is Control container)
                container.BringIntoView();
        }, DispatcherPriority.Background);
    }

    private void UpdateOperationsPanelRow()
    {
        if (ContentRoot.RowDefinitions.Count < 3)
            return;

        ContentRoot.RowDefinitions[1].Height = ViewModel.OperationsSplitterVisible
            ? new GridLength(12, GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);

        RowDefinition row = ContentRoot.RowDefinitions[2];
        if (ViewModel.OperationsPanelVisible && ViewModel.OperationsPanelExpanded)
        {
            row.MinHeight = 48;
            double height = _userResizedPanel ? _operationsPanelHeight : ComputeOperationsAutoHeight();
            if (height <= 0)
                height = _operationsPanelHeight;
            row.Height = new GridLength(height, GridUnitType.Pixel);
        }
        else
        {
            if (_userResizedPanel && row.Height.IsAbsolute && row.Height.Value > 0)
                _operationsPanelHeight = row.Height.Value;
            row.MinHeight = 0;
            row.Height = GridLength.Auto;
        }
    }

    private double ComputeOperationsAutoHeight()
    {
        int count = ViewModel.Operations.Count;
        if (count == 0)
            return 0;

        if (ViewModel.OperationsBoardVisible)
            return 300;

        const double chrome = 42;
        const double fallbackRow = 56;

        double rows = 0;
        int visible = Math.Min(count, 3);
        for (int i = 0; i < visible; i++)
            rows += (OperationsList.ContainerFromIndex(i) as Control)?.Bounds.Height ?? fallbackRow;

        return chrome + rows;
    }

    private void ScheduleOperationsAutoSize()
    {
        if (_userResizedPanel)
            return;
        Dispatcher.UIThread.Post(UpdateOperationsPanelRow, DispatcherPriority.Loaded);
    }

    private void OnOperationsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ViewModel.Operations.Count == 0)
            _userResizedPanel = false;
        SyncBadgeSubscriptions();
        ScheduleOperationsAutoSize();
    }

    private void SyncBadgeSubscriptions()
    {
        _badgeSubscriptions.RemoveWhere(vm =>
        {
            if (ViewModel.Operations.Contains(vm))
                return false;
            vm.Badges.CollectionChanged -= OnOperationBadgesChanged;
            return true;
        });

        foreach (OperationViewModel vm in ViewModel.Operations)
            if (_badgeSubscriptions.Add(vm))
                vm.Badges.CollectionChanged += OnOperationBadgesChanged;
    }

    private void OnOperationBadgesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => ScheduleOperationsAutoSize();

    private void OnOperationsSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (!ViewModel.OperationsPanelVisible || !ViewModel.OperationsPanelExpanded)
            return;

        if (ContentRoot.RowDefinitions.Count >= 3)
        {
            RowDefinition row = ContentRoot.RowDefinitions[2];
            if (row.Height.IsAbsolute && row.Height.Value > 0)
                _operationsPanelHeight = row.Height.Value;
        }
        _userResizedPanel = true;
    }

    // ─── Navigation rail / docked pane (responsive) ────────────────────────────
    // Feed the live window width to the sidebar, which resolves the layout mode and drives
    // the NavRail / NavDock / overlay visibility bindings.
    private void SetupResponsiveRail()
        => MainContentRoot.GetObservable(BoundsProperty)
            .SubscribeValue(b =>
            {
                if (b.Width <= 0) return;
                ViewModel.Sidebar.WindowWidth = b.Width;
            });

    // Re-reads the NavMenuMode setting so the layout switch applies live from the settings page.
    public void RefreshNavigationMode()
        => ViewModel.Sidebar.Mode = SidebarViewModel.ParseMode(Settings.GetValue(Settings.K.NavMenuMode));

    public void ResetNavigationOrder() => ViewModel.Sidebar.ResetNavigationPages();

    // Let the splitter hover surface replace the separator visually without changing its layout thickness.
    private void OperationsSplitter_PointerEntered(object? sender, PointerEventArgs e)
        => OperationsPanelBorder.Classes.Set("splitter-active", true);

    private void OperationsSplitter_PointerExited(object? sender, PointerEventArgs e)
        => OperationsPanelBorder.Classes.Set("splitter-active", false);

    // Light-dismiss: clicking outside the open flyout closes it (no darkening — the layer is transparent).
    private void FlyoutDismiss_PointerPressed(object? sender, PointerPressedEventArgs e)
        => ViewModel.Sidebar.IsPaneOpen = false;

    // Title-bar caption follows window focus (WinUI behaviour): full opacity — white title — when active, dimmed when not.
    private void SetupTitleBarFocusOpacity()
        => this.GetObservable(IsActiveProperty).SubscribeValue(active =>
        {
            HamburgerPanel.Opacity = active ? 1.0 : 0.6;
            WindowButtons.Opacity = active ? 1.0 : 0.55;

            // WinUI replaces inactive Mica with SolidBackgroundFillColorBase rather than leaving
            // a partially wallpaper-tinted backdrop. AppWindowBackground is that token
            // (#F3F3F3 light / #202020 dark), so make the fallback fully opaque while inactive.
            InactiveMicaFallback.Opacity =
                MicaWindowHelper.IsMicaEnabled() && !active ? 1.0 : 0.0;
        });

    private void SetupTitleBar()
    {
        if (OperatingSystem.IsMacOS())
        {
            // macOS: extend into the native title bar area. Request a 44 px bar (matching
            // Windows/Linux) so the centred search pill keeps its size and position.
            //
            // The bar height alone can't align the left-hand row, though: macOS keeps the traffic
            // lights centred in the real ~28 px NSTitlebarContainerView, and Avalonia's height hint
            // only stretches its own title-bar material/underline — it never repositions the buttons.
            // Centring the row in the 44 px band therefore put it at y=22 while the traffic lights
            // stayed at y=14, so back/toggle/title sat 8 px below the window buttons.
            //
            // So the bar stays 44 px for the search pill, and only the left-hand row is pinned to the
            // traffic lights' centre line (see ApplyMacTitleBarLayout / MAC_TRAFFIC_LIGHT_*).
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 44;
            MacGlassWindowHelper.Apply(this);
            ApplyMacTitleBarControlSizes();
            ApplyMacTitleBarChrome();

            // Drive height/inset from code rather than the AXAML bindings: in fullscreen the native
            // title bar is hidden and WindowDecorationMargin collapses to 0, which would clip the
            // search box and hamburger. Track the window state and the live decoration margin
            // directly rather than via string-based Bindings: reflection bindings are trim-unsafe
            // (IL2026).
            TitleBarGrid.ClearValue(HeightProperty);

            void ApplyMacTitleBarLayout()
            {
                bool fullScreen = WindowState == WindowState.FullScreen;

                // Keep the last good decoration height so entering/leaving fullscreen (where the
                // margin collapses to 0) doesn't shift the content.
                if (!fullScreen && WindowDecorationMargin.Top > 0)
                {
                    _macTitleBarHeight = WindowDecorationMargin.Top;
                }

                TitleBarGrid.Height = _macTitleBarHeight;
                ApplyMacSidebarLayout();

                if (fullScreen)
                {
                    // No traffic lights in fullscreen: drop their horizontal reservation and just
                    // centre the row in the bar.
                    HamburgerPanel.VerticalAlignment = VerticalAlignment.Center;
                    HamburgerPanel.Margin = new Thickness(10, 0, 8, 0);
                }
                else
                {
                    // Inset the window buttons inside the floating glass sidebar, on the bar's centre line (the
                    // search field's), as System Settings does; macOS resets them on every layout pass.
                    MacGlassWindowHelper.SetWindowButtonsPosition(
                        this, MAC_GLASS_INSET + MAC_TRAFFIC_LIGHT_PANEL_PADDING, _macTitleBarHeight / 2);

                    // Pin the row to the traffic lights where macOS actually placed them: their position
                    // changes with the macOS version and the window state, so the constants are only a fallback.
                    Rect? zoom = MacGlassWindowHelper.GetZoomButtonFrame(this);
                    if (zoom != _lastMacZoomButtonFrame)
                    {
                        _lastMacZoomButtonFrame = zoom;
                        Logger.Info($"macOS title bar: zoom button at {zoom?.ToString() ?? "unknown"}, window {WindowState}");
                    }

                    double inset = zoom is { } z ? z.Right + MAC_TRAFFIC_LIGHT_GAP : MAC_TRAFFIC_LIGHT_INSET;
                    double centerY = zoom is { } c ? c.Center.Y : MAC_TRAFFIC_LIGHT_CENTER_Y;
                    HamburgerPanel.VerticalAlignment = VerticalAlignment.Top;
                    HamburgerPanel.Margin = new Thickness(inset, centerY - (MAC_TITLE_BAR_CONTROL_SIZE / 2), 8, 0);
                }
            }

            this.GetObservable(WindowStateProperty).SubscribeValue(_ => ApplyMacTitleBarLayout());
            this.GetObservable(WindowDecorationMarginProperty).SubscribeValue(_ => ApplyMacTitleBarLayout());
            // macOS lays the window buttons out again on resize and zoom; follow them.
            this.GetObservable(ClientSizeProperty).SubscribeValue(_ => ApplyMacTitleBarLayout());
            Opened += (_, _) => Dispatcher.UIThread.Post(ApplyMacTitleBarLayout, DispatcherPriority.Background);
            NavRail.GetObservable(IsVisibleProperty).SubscribeValue(_ => ApplyMacSidebarLayout());
            NavDock.GetObservable(IsVisibleProperty).SubscribeValue(_ => ApplyMacSidebarLayout());
            SidebarGlass.GetObservable(BoundsProperty).SubscribeValue(_ => UpdateMacWindowSurfaceClip());
            NavFlyout.GetObservable(BoundsProperty).SubscribeValue(_ => UpdateMacWindowSurfaceClip());
            NavFlyout.GetObservable(OpacityProperty).SubscribeValue(_ => UpdateMacWindowSurfaceClip());
            ViewModel.Sidebar.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SidebarViewModel.OverlayActive))
                    UpdateMacWindowSurfaceClip();
            };
            MacWindowSurface.GetObservable(BoundsProperty).SubscribeValue(_ => UpdateMacWindowSurfaceClip());
        }
        else if (OperatingSystem.IsWindows())
        {
            WindowDecorations = WindowDecorations.BorderOnly;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = -1;
            // Request the Win11 Mica backdrop only when it should actually be used
            // (Windows 11 + "Transparency effects" enabled). Otherwise leave the default
            // so the window stays solid. The transparent-background switch happens in
            // SetupMicaAndAccentBorder() once the native handle exists.
            if (MicaWindowHelper.IsMicaEnabled())
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Mica };
            TitleBarGrid.ClearValue(HeightProperty);
            TitleBarGrid.Height = 50;
            HamburgerPanel.Margin = new Thickness(10, 0, 8, 0);
            WindowButtons.IsVisible = true;
            MainContentRoot.Margin = new Thickness(0, 50, 0, 0);
            SetupTitleBarSearchLayout();
            this.GetObservable(WindowStateProperty).SubscribeValue(state =>
            {
                UpdateMaximizeButtonState(state == WindowState.Maximized);
            });
        }
        else if (OperatingSystem.IsLinux())
        {
            // WSLg and SSH-forwarded X11 can report incorrect maximize/input bounds
            // with frameless windows. Keep native decorations for those environments.
            bool useNativeDecorations = ShouldUseNativeLinuxWindowDecorations(out string decorationReason);
            Logger.Info($"Linux window decorations: {(useNativeDecorations ? "native" : "custom")} ({decorationReason})");
            WindowDecorations = useNativeDecorations ? WindowDecorations.Full : WindowDecorations.None;
            TitleBarGrid.ClearValue(HeightProperty);
            TitleBarGrid.Height = 44;
            HamburgerPanel.Margin = new Thickness(10, 0, 8, 0);
            WindowButtons.IsVisible = !useNativeDecorations;
            MainContentRoot.Margin = new Thickness(0, 44, 0, 0);
            SetupTitleBarSearchLayout();
            // Keep maximize icon in sync with window state
            this.GetObservable(WindowStateProperty).SubscribeValue(state =>
            {
                UpdateMaximizeButtonState(state == WindowState.Maximized);
            });

            // Avalonia's X11 backend treats BorderOnly as None (no decorations at all).
            // Add invisible resize grips so the user can still resize by dragging edges.
            if (!useNativeDecorations)
            {
                CreateResizeGrips();
            }
        }
    }

    /// <summary>
    /// Shrinks the back/toggle buttons so they fit inside macOS' native (~28 px) title bar band, which
    /// is where the traffic lights live. The AXAML size targets the taller Windows/Linux bars; at 32 px
    /// a button centred on the traffic lights' centre line would overflow past the top of the window.
    /// The centred search pill is unaffected — it stays centred in the full 44 px bar.
    /// </summary>
    // With the glass look the sidebar floats as an inset panel: the labelled dock runs full height
    // around the traffic lights, while the narrow rail (and the overlay aligned to it) starts below them.
    private void ApplyMacSidebarLayout()
    {
        double bar = _macTitleBarHeight;
        var railMargin = new Thickness(MAC_GLASS_INSET, bar, MAC_GLASS_INSET, MAC_GLASS_INSET);
        var dockMargin = new Thickness(MAC_GLASS_INSET);

        MainContentRoot.Margin = default;
        ContentRoot.Margin = new Thickness(0, bar, 0, 0);
        NavRail.Margin = railMargin;
        NavDock.Margin = dockMargin;
        NavDock.Padding = new Thickness(0, bar - MAC_GLASS_INSET, 0, 0);
        NavFlyout.Margin = new Thickness(MAC_GLASS_INSET, bar, 0, MAC_GLASS_INSET);

        SidebarGlass.IsVisible = NavRail.IsVisible || NavDock.IsVisible;
        SidebarGlass.Margin = NavDock.IsVisible ? dockMargin : railMargin;
        MacWindowSurface.IsVisible = true;
        UpdateMacWindowSurfaceClip();
    }

    // Punches the sidebar panel's rounded rect out of the opaque window surface, so the native
    // vibrancy only shows through the panel (System Settings look) and the content stays solid.
    // While the expanded overlay shows (including its fade-out) it is the hole, and the content
    // beneath it is clipped away too, so the overlay shows the same glass instead of the page.
    private void UpdateMacWindowSurfaceClip()
    {
        if (!MacWindowSurface.IsVisible)
            return;

        bool overlay = ViewModel.Sidebar.OverlayActive || NavFlyout.Opacity > 0;
        Border? panel = overlay ? NavFlyout : SidebarGlass.IsVisible ? SidebarGlass : null;

        foreach (var child in MainContentRoot.Children)
        {
            if (child != NavFlyout && child != FlyoutDismiss)
                child.Clip = overlay ? ExcludePanel(child, NavFlyout) : null;
        }

        MacWindowSurface.Clip = panel is null ? null : ExcludePanel(MacWindowSurface, panel);
    }

    // The control's own bounds minus the panel's rounded rect, in the control's coordinates.
    private static Geometry? ExcludePanel(Visual target, Border panel)
    {
        if (panel.TranslatePoint(default, target) is not { } origin)
            return null;

        double radius = panel.CornerRadius.TopLeft;
        return new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(target.Bounds.Size)),
            new RectangleGeometry(new Rect(origin, panel.Bounds.Size), radius, radius));
    }

    private void SetupTitleBarSearchLayout()
    {
        double naturalTextWidth = GlobalSearchGrid.ColumnDefinitions[0].Width.Value;
        double searchChrome = GlobalSearchGrid.ColumnDefinitions[1].Width.Value
                              + GlobalSearchContainer.BorderThickness.Left
                              + GlobalSearchContainer.BorderThickness.Right;
        double naturalWidth = naturalTextWidth + searchChrome;
        double centreOffset = GlobalSearchContainer.Margin.Right;

        Grid.SetColumn(GlobalSearchContainer, 0);
        Grid.SetColumnSpan(GlobalSearchContainer, 3);
        GlobalSearchContainer.HorizontalAlignment = HorizontalAlignment.Left;

        void Apply()
        {
            double width = TitleBarGrid.Bounds.Width;
            if (width <= 0)
                return;

            double spacing = HamburgerPanel.Spacing;
            double gap = HamburgerPanel.Margin.Right;
            double leadingControls = HamburgerPanel.Margin.Left + SidebarToggleButton.Width + spacing
                                     + (BackButton.IsVisible ? BackButton.Width + spacing : 0);
            double trailingEdge = width - (WindowButtons.IsVisible ? WindowButtons.Bounds.Width : 0) - gap;
            double titleWidth = TitleBarTextBlock.IsVisible ? GetTitleBarTextWidth() : 0;

            if (!GlobalSearchContainer.IsVisible)
            {
                TitleBarTextBlock.MaxWidth = Math.Max(0, trailingEdge - leadingControls);
                return;
            }

            double left = Math.Max((width - centreOffset - naturalWidth) / 2, leadingControls + titleWidth + gap);
            double searchWidth = Math.Clamp(trailingEdge - left, TITLE_BAR_SEARCH_MIN_WIDTH, naturalWidth);
            left = Math.Max(0, Math.Min(left, trailingEdge - searchWidth));

            TitleBarTextBlock.MaxWidth = Math.Max(0, left - gap - leadingControls);
            GlobalSearchContainer.Margin = new Thickness(left, 0, 0, 0);
            GlobalSearchContainer.Width = searchWidth;
            GlobalSearchGrid.ColumnDefinitions[0].Width = new GridLength(searchWidth - searchChrome);
        }

        TitleBarGrid.GetObservable(BoundsProperty).SubscribeValue(_ => Apply());
        WindowButtons.GetObservable(BoundsProperty).SubscribeValue(_ => Apply());
        BackButton.GetObservable(IsVisibleProperty).SubscribeValue(_ => Apply());
        GlobalSearchContainer.GetObservable(IsVisibleProperty).SubscribeValue(_ => Apply());
        TitleBarTextBlock.GetObservable(TextBlock.TextProperty).SubscribeValue(_ => Apply());
    }

    private double GetTitleBarTextWidth()
    {
        string text = TitleBarTextBlock.Text ?? "";
        if (_titleBarTextWidth < 0 || _titleBarTextMeasured != text)
        {
            var typeface = new Typeface(
                TitleBarTextBlock.FontFamily,
                TitleBarTextBlock.FontStyle,
                TitleBarTextBlock.FontWeight,
                TitleBarTextBlock.FontStretch);
            using var layout = new TextLayout(text, typeface, TitleBarTextBlock.FontSize, null);
            _titleBarTextWidth = Math.Ceiling(layout.WidthIncludingTrailingWhitespace) + 1;
            _titleBarTextMeasured = text;
        }

        return _titleBarTextWidth;
    }

    // macOS title-bar idioms: the sidebar.left toggle and a back chevron instead of the hamburger and
    // arrow, and search at the trailing end of the bar, as in Finder.
    private void ApplyMacTitleBarChrome()
    {
        if (SidebarToggleButton.Content is global::Avalonia.Controls.Shapes.Path toggle)
            toggle.Data = Geometry.Parse("M2.5,0.75 H13.5 A1.75,1.75 0 0 1 15.25,2.5 V11.5 A1.75,1.75 0 0 1 13.5,13.25 "
                                         + "H2.5 A1.75,1.75 0 0 1 0.75,11.5 V2.5 A1.75,1.75 0 0 1 2.5,0.75 Z M5.75,0.75 V13.25");
        if (BackButton.Content is global::Avalonia.Controls.Shapes.Path back)
            back.Data = Geometry.Parse("M10,1 L4,7 L10,13");

        // Back is a round glass button, like the back/forward capsule in System Settings.
        BackButton.Bind(BackgroundProperty, this.GetResourceObservable("MacGlassControlBackground"));
        BackButton.Bind(BorderBrushProperty, this.GetResourceObservable("MacGlassPanelBorderBrush"));
        BackButton.BorderThickness = new Thickness(1);
        BackButton.CornerRadius = new CornerRadius(MAC_TITLE_BAR_CONTROL_SIZE / 2);

        // Apple: don't title windows with the app name; the page header already names the view.
        TitleBarTextBlock.IsVisible = Settings.Get(Settings.K.ShowVersionNumberOnTitlebar);

        Grid.SetColumn(GlobalSearchContainer, 2);
        GlobalSearchContainer.HorizontalAlignment = HorizontalAlignment.Right;
        GlobalSearchContainer.Margin = new Thickness(0, 0, MAC_SEARCH_TRAILING_INSET, 0);

        // At the trailing end the field has only its column's width, so it shrinks on narrow windows.
        GlobalSearchGrid.ColumnDefinitions[0].Width = GridLength.Star;
        TitleBarGrid.GetObservable(BoundsProperty).SubscribeValue(_ =>
        {
            double available = TitleBarGrid.ColumnDefinitions[2].ActualWidth - MAC_SEARCH_TRAILING_INSET;
            GlobalSearchContainer.Width = Math.Clamp(available, MAC_SEARCH_MIN_WIDTH, MAC_SEARCH_MAX_WIDTH);
        });

        // Dialogs already render as in-window sheets; give them the rounder macOS 26 sheet shape.
        ModalSurface.CornerRadius = new CornerRadius(20);
        ModalOutline.CornerRadius = new CornerRadius(20);
        ModalOutline.Bind(Border.BorderBrushProperty, this.GetResourceObservable("MacGlassPanelBorderBrush"));

        // Sheet close: a round glass ✕ on the leading edge, not the red Windows caption button.
        ModalCloseButton.Classes.Remove("caption");
        ModalCloseButton.Classes.Remove("caption-close");
        Grid.SetColumn(ModalCloseButton, 0);
        ModalCloseButton.HorizontalAlignment = HorizontalAlignment.Left;
        ModalCloseButton.VerticalAlignment = VerticalAlignment.Center;
        ModalCloseButton.Margin = new Thickness(MAC_SHEET_CLOSE_INSET, 0, 0, 0);
        ModalCloseButton.Width = MAC_SHEET_CLOSE_SIZE;
        ModalCloseButton.Height = MAC_SHEET_CLOSE_SIZE;
        ModalCloseButton.Padding = new Thickness(0);
        ModalCloseButton.CornerRadius = new CornerRadius(MAC_SHEET_CLOSE_SIZE / 2);
        ModalCloseButton.BorderThickness = new Thickness(1);
        ModalCloseButton.Bind(BackgroundProperty, this.GetResourceObservable("MacGlassControlBackground"));
        ModalCloseButton.Bind(BorderBrushProperty, this.GetResourceObservable("MacGlassPanelBorderBrush"));
        if (ModalCloseButton.Content is SvgIcon glyph)
        {
            glyph.Width = 10;
            glyph.Height = 10;
        }
    }

    private void ApplyMacTitleBarControlSizes()
    {
        foreach (Button button in new[] { BackButton, SidebarToggleButton })
        {
            button.Width = MAC_TITLE_BAR_CONTROL_SIZE;
            button.Height = MAC_TITLE_BAR_CONTROL_SIZE;
        }
    }

    private static bool ShouldUseNativeLinuxWindowDecorations(out string reason)
    {
        if (TryGetNativeLinuxDecorationsOverride(out bool forceNativeDecorations))
        {
            reason = $"{FORCE_NATIVE_LINUX_DECORATIONS_ENVIRONMENT_VARIABLE}={(forceNativeDecorations ? "true" : "false")}";
            return forceNativeDecorations;
        }

        if (IsRunningUnderWsl())
        {
            reason = "WSL environment";
            return true;
        }

        if (IsRunningUnderSshX11Forwarding())
        {
            reason = "SSH X11 forwarding";
            return true;
        }

        reason = "default Linux desktop";
        return false;
    }

    private static bool TryGetNativeLinuxDecorationsOverride(out bool forceNativeDecorations)
    {
        forceNativeDecorations = false;

        string? overrideValue = Environment.GetEnvironmentVariable(FORCE_NATIVE_LINUX_DECORATIONS_ENVIRONMENT_VARIABLE);
        if (string.IsNullOrWhiteSpace(overrideValue))
        {
            return false;
        }

        switch (overrideValue.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
            case "on":
            case "yes":
            case "enabled":
                forceNativeDecorations = true;
                return true;

            case "0":
            case "false":
            case "off":
            case "no":
            case "disabled":
                forceNativeDecorations = false;
                return true;

            default:
                Logger.Warn($"Ignoring invalid {FORCE_NATIVE_LINUX_DECORATIONS_ENVIRONMENT_VARIABLE} value '{overrideValue}'. Use true/false.");
                return false;
        }
    }

    private static bool IsRunningUnderWsl()
    {
        string? wslDistro = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME");
        string? wslInterop = Environment.GetEnvironmentVariable("WSL_INTEROP");
        return !string.IsNullOrWhiteSpace(wslDistro) || !string.IsNullOrWhiteSpace(wslInterop);
    }

    private static bool IsRunningUnderSshX11Forwarding()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        string? display = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrWhiteSpace(display))
        {
            return false;
        }

        bool hasSshSession =
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_CLIENT"));
        if (!hasSshSession)
        {
            return false;
        }

        string normalizedDisplay = display.Trim();
        if (normalizedDisplay.StartsWith(":", StringComparison.Ordinal) ||
            normalizedDisplay.StartsWith("unix/", StringComparison.OrdinalIgnoreCase) ||
            normalizedDisplay.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalizedDisplay.Contains(':');
    }

    /// <summary>
    /// Creates invisible resize-grip borders at the edges and corners of the window,
    /// enabling mouse-driven resize on platforms where native decorations are absent
    /// (e.g. Linux with WindowDecorations.None).
    /// </summary>
    private void CreateResizeGrips()
    {
        if (this.Content is not Panel panel)
        {
            return;
        }

        const int edgeThickness = 5;
        const int cornerSize = 8;

        // Edge strips
        panel.Children.Add(MakeGrip(this, double.NaN, edgeThickness,
            HorizontalAlignment.Stretch, VerticalAlignment.Top,
            StandardCursorType.SizeNorthSouth, WindowEdge.North));

        panel.Children.Add(MakeGrip(this, double.NaN, edgeThickness,
            HorizontalAlignment.Stretch, VerticalAlignment.Bottom,
            StandardCursorType.SizeNorthSouth, WindowEdge.South));

        panel.Children.Add(MakeGrip(this, edgeThickness, double.NaN,
            HorizontalAlignment.Left, VerticalAlignment.Stretch,
            StandardCursorType.SizeWestEast, WindowEdge.West));

        panel.Children.Add(MakeGrip(this, edgeThickness, double.NaN,
            HorizontalAlignment.Right, VerticalAlignment.Stretch,
            StandardCursorType.SizeWestEast, WindowEdge.East));

        // Corner squares
        panel.Children.Add(MakeGrip(this, cornerSize, cornerSize,
            HorizontalAlignment.Left, VerticalAlignment.Top,
            StandardCursorType.TopLeftCorner, WindowEdge.NorthWest));

        panel.Children.Add(MakeGrip(this, cornerSize, cornerSize,
            HorizontalAlignment.Right, VerticalAlignment.Top,
            StandardCursorType.TopRightCorner, WindowEdge.NorthEast));

        panel.Children.Add(MakeGrip(this, cornerSize, cornerSize,
            HorizontalAlignment.Left, VerticalAlignment.Bottom,
            StandardCursorType.BottomLeftCorner, WindowEdge.SouthWest));

        panel.Children.Add(MakeGrip(this, cornerSize, cornerSize,
            HorizontalAlignment.Right, VerticalAlignment.Bottom,
            StandardCursorType.BottomRightCorner, WindowEdge.SouthEast));
        return;

        static Border MakeGrip(MainWindow window, double width, double height,
            HorizontalAlignment hAlign, VerticalAlignment vAlign,
            StandardCursorType cursorType, WindowEdge edge)
        {
            var grip = new Border
            {
                Width = width,
                Height = height,
                HorizontalAlignment = hAlign,
                VerticalAlignment = vAlign,
                Background = Brushes.Transparent,
                Cursor = new Cursor(cursorType),
                IsHitTestVisible = true,
            };
            grip.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
                {
                    window.BeginResizeDrag(edge, e);
                    e.Handled = true;
                }
            };
            return grip;
        }
    }

    private async Task SaveGeometryAsync()
    {
        try
        {
            int oldWidth = (int)Width;
            int oldHeight = (int)Height;
            PixelPoint oldPosition = Position;
            WindowState oldState = WindowState;
            await Task.Delay(100);

            if (oldWidth != (int)Width || oldHeight != (int)Height
                || oldPosition != Position || oldState != WindowState)
                return;

            SaveGeometryNow();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private void SaveGeometryNow()
    {
        try
        {
            // Width/Height stay NaN until the window has been laid out, which never happens on a
            // daemon launch the user has not opened yet. Saving then would persist a 0x0 size.
            if (!_hasOpened || double.IsNaN(Width) || double.IsNaN(Height)
                || WindowState == WindowState.Minimized)
                return;

            bool maximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
                _normalPlacement = new WindowPlacementResult(Position, Width, Height);
            else if (maximized && TryGetNativeNormalPlacement() is { } native)
                _normalPlacement = native;

            WindowPlacementResult? compared = maximized
                ? _normalPlacement
                : new WindowPlacementResult(Position, Width, Height);
            if (_unsavedPlacement is { } unsaved && _unsavedPlacementIsMaximized == maximized
                && compared is { } current
                && WindowPlacement.IsSamePlacement(unsaved, current.Position, current.Width, current.Height))
                return;

            _unsavedPlacement = null;
            if (maximized && _normalPlacement is { } normal)
                Settings.SetValue(Settings.K.WindowNormalGeometry,
                    $"{normal.Position.X},{normal.Position.Y},{(int)Math.Round(normal.Width)},{(int)Math.Round(normal.Height)}");
            Settings.SetValue(Settings.K.WindowGeometry,
                $"v2,{Position.X},{Position.Y},{(int)Math.Round(Width)},{(int)Math.Round(Height)},{(maximized ? 1 : 0)}");
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private void RestoreGeometry()
    {
        string geometry = Settings.GetValue(Settings.K.WindowGeometry);
        if (string.IsNullOrEmpty(geometry))
        {
            ApplyDefaultGeometry();
            return;
        }

        string[] items = geometry.Split(',');
        if (items.Length is not (5 or 6))
        {
            Logger.Warn($"The restored geometry did not have a supported item count (found length was {items.Length})");
            ApplyDefaultGeometry();
            return;
        }

        int x, y, width, height, state;
        try
        {
            if (items.Length == 6 && items[0] == "v2")
            {
                x = int.Parse(items[1]);
                y = int.Parse(items[2]);
                width = int.Parse(items[3]);
                height = int.Parse(items[4]);
                state = int.Parse(items[5]);
            }
            else
            {
                x = int.Parse(items[0]);
                y = int.Parse(items[1]);
                width = int.Parse(items[2]);
                height = int.Parse(items[3]);
                state = int.Parse(items[4]);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Could not parse window geometry integers");
            Logger.Error(ex);
            ApplyDefaultGeometry();
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;

        if (state == 1)
        {
            if (ParseNormalGeometry() is not { } normal)
            {
                WindowState = WindowState.Maximized;
                return;
            }
            (x, y, width, height) = normal;
        }

        var screens = GetPlacementScreens();
        var placement = new WindowPlacementResult(new PixelPoint(x, y), width, height);
        if (!WindowPlacement.IsFullyVisible(screens, placement.Position, width, height))
        {
            placement = WindowPlacement.FitSaved(screens, placement.Position, width, height, MinWidth, MinHeight);
            _unsavedPlacement = placement;
            _unsavedPlacementIsMaximized = state == 1;
            Logger.Warn($"Restored geometry was outside of desktop bounds, fitted it to {placement}");
        }

        ApplyPlacement(placement);
        if (state == 1)
            WindowState = WindowState.Maximized;
    }

    private static (int X, int Y, int Width, int Height)? ParseNormalGeometry()
    {
        string[] items = Settings.GetValue(Settings.K.WindowNormalGeometry).Split(',');
        if (items.Length == 4
            && int.TryParse(items[0], out int x) && int.TryParse(items[1], out int y)
            && int.TryParse(items[2], out int width) && int.TryParse(items[3], out int height)
            && width > 0 && height > 0)
            return (x, y, width, height);
        return null;
    }

    private WindowPlacementResult? TryGetNativeNormalPlacement()
    {
        if (!OperatingSystem.IsWindows() || TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
            return null;

        var placement = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(handle, ref placement))
            return null;

        var rect = placement.rcNormalPosition;
        nint monitor = NativeMethods.MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor == 0 || !NativeMethods.GetMonitorInfo(monitor, ref info))
            return null;

        uint dpi = NativeMethods.GetDpiForWindow(handle);
        if (dpi == 0) dpi = 96;
        double scale = dpi / 96.0;
        var position = new PixelPoint(
            rect.Left + info.rcWork.Left - info.rcMonitor.Left,
            rect.Top + info.rcWork.Top - info.rcMonitor.Top);
        return new WindowPlacementResult(position, (rect.Right - rect.Left) / scale, (rect.Bottom - rect.Top) / scale);
    }

    private void ApplyDefaultGeometry()
    {
        var screens = GetPlacementScreens();
        if (screens.Count == 0)
            return;

        int primary = Math.Max(0, screens.FindIndex(screen => screen.IsPrimary));
        var placement = WindowPlacement.ForDefault(screens[primary], DefaultWindowWidth, DefaultWindowHeight, MinWidth, MinHeight);
        _unsavedPlacement = placement;
        _unsavedPlacementIsMaximized = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ApplyPlacement(placement);
    }

    private void ApplyPlacement(WindowPlacementResult placement)
    {
        Width = placement.Width;
        Height = placement.Height;
        Position = placement.Position;
        _normalPlacement = placement;
        // On Windows our WM_NCCALCSIZE makes the client rect equal the full window rect, so the
        // saved size is the outer size. Avalonia's Width/Height setter re-adds WS_THICKFRAME via
        // AdjustWindowRectEx, inflating the window a little on every restart; OnOpened restores
        // the exact outer rect natively to cancel that drift.
        if (OperatingSystem.IsWindows())
        {
            _pendingRestoreWidth = placement.Width;
            _pendingRestoreHeight = placement.Height;
        }
    }

    private List<PlacementScreen> GetPlacementScreens()
    {
        var result = new List<PlacementScreen>();
        var screens = Screens;
        if (screens is null)
            return result;

        foreach (var screen in screens.All)
            result.Add(new PlacementScreen(screen.Bounds, screen.WorkingArea, screen.Scaling, screen.IsPrimary));
        return result;
    }

    private void MinimizeButton_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void UpdateMaximizeButtonState(bool isMaximized)
    {
        MaximizeIcon.IsVisible = !isMaximized;
        RestoreIcon.IsVisible = isMaximized && OperatingSystem.IsWindows();
        RestoreFallbackIcon.IsVisible = isMaximized && !OperatingSystem.IsWindows();

        string label = CoreTools.Translate(isMaximized ? "Restore" : "Maximize");
        ToolTip.SetTip(MaximizeButton, label);
        AutomationProperties.SetName(MaximizeButton, label);
    }

    // True when the WM_NCHITTEST screen point (physical px in lParam) falls within the maximize
    // button's bounds — the area for which we claim HTMAXBUTTON so Snap Layouts can attach.
    private bool HitTestMaximizeButton(nint lParam)
    {
        if (!MaximizeButton.IsVisible || !MaximizeButton.IsEnabled)
            return false;
        try
        {
            var (x, y) = ScreenPointFromLParam(lParam);
            PixelPoint topLeft = MaximizeButton.PointToScreen(new Point(0, 0));
            PixelPoint bottomRight = MaximizeButton.PointToScreen(
                new Point(MaximizeButton.Bounds.Width, MaximizeButton.Bounds.Height));
            return x >= topLeft.X && x < bottomRight.X && y >= topLeft.Y && y < bottomRight.Y;
        }
        catch
        {
            return false;
        }
    }

    private bool HitTestCaptionButtons(nint lParam)
    {
        if (!WindowButtons.IsVisible)
            return false;
        try
        {
            var (x, y) = ScreenPointFromLParam(lParam);
            PixelPoint topLeft = WindowButtons.PointToScreen(new Point(0, 0));
            PixelPoint bottomRight = WindowButtons.PointToScreen(
                new Point(WindowButtons.Bounds.Width, WindowButtons.Bounds.Height));
            return x >= topLeft.X && x < bottomRight.X && y >= topLeft.Y && y < bottomRight.Y;
        }
        catch
        {
            return false;
        }
    }

    private static (int X, int Y) ScreenPointFromLParam(nint lParam)
    {
        long packed = lParam.ToInt64();
        return (unchecked((short)(packed & 0xFFFF)), unchecked((short)((packed >> 16) & 0xFFFF)));
    }

    private static int HitTestResizeBorder(nint hWnd, nint lParam)
    {
        if (NativeMethods.IsZoomed(hWnd))
            return HTNOWHERE;

        uint style = (uint)NativeMethods.GetWindowLongPtr(hWnd, GWL_STYLE).ToInt64();
        if ((style & WS_THICKFRAME) == 0)
            return HTNOWHERE;

        if (!NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT window))
            return HTNOWHERE;

        uint dpi = NativeMethods.GetDpiForWindow(hWnd);
        if (dpi == 0) dpi = 96;

        var frame = default(NativeMethods.RECT);
        var border = default(NativeMethods.RECT);
        if (!NativeMethods.AdjustWindowRectExForDpi(ref frame, style, false, 0, dpi)
            || !NativeMethods.AdjustWindowRectExForDpi(ref border, style & ~WS_CAPTION, false, 0, dpi))
            return HTNOWHERE;

        var (x, y) = ScreenPointFromLParam(lParam);

        int column = 1;
        if (x >= window.Left && x < window.Left - frame.Left)
            column = 0;
        else if (x < window.Right && x >= window.Right - frame.Right)
            column = 2;

        int row = 1;
        if (y >= window.Top && y < window.Top - frame.Top)
        {
            if (y < window.Top - border.Top)
                row = 0;
        }
        else if (y < window.Bottom && y >= window.Bottom - frame.Bottom)
        {
            row = 2;
        }

        return ((row * 3) + column) switch
        {
            0 => HTTOPLEFT,
            1 => HTTOP,
            2 => HTTOPRIGHT,
            3 => HTLEFT,
            5 => HTRIGHT,
            6 => HTBOTTOMLEFT,
            7 => HTBOTTOM,
            8 => HTBOTTOMRIGHT,
            _ => HTNOWHERE,
        };
    }

    // Emulates the button's pointer-over/pressed fill (lost once input is non-client) using the
    // same Fluent brushes the neighbouring min/close buttons use, so the row stays consistent.
    private void SetMaximizeButtonVisual(bool hover, bool pressed)
    {
        _maxButtonHover = hover;
        _maxButtonPressed = pressed;

        string? key = pressed ? "ButtonBackgroundPressed" : hover ? "ButtonBackgroundPointerOver" : null;
        if (key is not null && this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush brush)
            MaximizeButton.Background = brush;
        else
            MaximizeButton.ClearValue(BackgroundProperty);
    }

    private static void TrackNonClientMouseLeave(nint hWnd)
    {
        var tme = new NativeMethods.TRACKMOUSEEVENT
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
            dwFlags = TME_LEAVE | TME_NONCLIENT,
            hwndTrack = hWnd,
            dwHoverTime = 0,
        };
        NativeMethods.TrackMouseEvent(ref tme);
    }

    // Applies the Windows 11 Mica look when it's actually usable (Win11 + transparency on):
    // a transparent window so the backdrop shows, native rounded corners, and no accent
    // border (it reads as out of place on the large main window). Otherwise the window keeps
    // its solid background. Must run after the native handle exists (OnOpened); Windows-only.
    private void SetupMicaAndAccentBorder()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
            return;

        if (!MicaWindowHelper.IsMicaEnabled())
        {
            // No Mica (Windows 10, transparency off, etc.): keep the solid window background.
            // Styles.WindowsMica is not merged in this case, so the surfaces stay opaque too.
            if (this.TryFindResource("AppWindowBackground", ActualThemeVariant, out var bg) && bg is IBrush brush)
                Background = brush;
            return;
        }

        // Mica was requested; None means DWM granted no backdrop, so the transparent window would
        // render pure black (#5111). Latch Mica off and keep a solid background instead.
        if (ActualTransparencyLevel == WindowTransparencyLevel.None)
        {
            MicaWindowHelper.NotifyMicaUnavailable();
            if (this.TryFindResource("AppWindowBackground", ActualThemeVariant, out var solidBg) && solidBg is IBrush solidBrush)
                Background = solidBrush;
            return;
        }

        // Transparent window + transparent MicaPageBackground (from Styles.WindowsMica) let
        // the backdrop show through the chrome and page area.
        Background = Brushes.Transparent;

        ApplyWindowBorderColor(handle);
    }

    private void UpdateDwmFrame()
    {
        if (TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
            return;

        int frame = WindowState == WindowState.Normal ? 1 : 0;
        var margins = new NativeMethods.MARGINS
        {
            cxLeftWidth = frame,
            cxRightWidth = frame,
            cyTopHeight = frame,
            cyBottomHeight = frame,
        };
        NativeMethods.DwmExtendFrameIntoClientArea(handle, ref margins);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        int corner = WindowState == WindowState.Normal ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
        NativeMethods.DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
    }

    private void ApplyWindowBorderColor(nint handle)
    {
        int color;
        if (TryReadDwmDword("ColorPrevalence", out int prevalence) && prevalence != 0
            && TryReadDwmDword("AccentColor", out int accent))
            color = accent & 0x00FFFFFF; // stored 0xAABBGGRR -> COLORREF 0x00BBGGRR
        else
            color = ActualThemeVariant == ThemeVariant.Dark ? WINDOW_BORDER_COLOR_DARK : WINDOW_BORDER_COLOR_LIGHT;

        NativeMethods.DwmSetWindowAttribute(handle, DWMWA_BORDER_COLOR, ref color, sizeof(int));
    }

    private static bool TryReadDwmDword(string valueName, out int value)
    {
        value = 0;
        try
        {
            var data = new byte[4];
            int size = data.Length;
            int rc = NativeMethods.RegGetValueW(NativeMethods.HKEY_CURRENT_USER,
                @"Software\Microsoft\Windows\DWM", valueName,
                NativeMethods.RRF_RT_REG_DWORD, out _, data, ref size);
            if (rc == 0)
            {
                value = BitConverter.ToInt32(data, 0);
                return true;
            }
        }
        catch { /* ignore */ }
        return false;
    }

    private static nint OnWindowsWndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if ((msg == WM_DWMCOLORIZATIONCOLORCHANGED || msg == WM_SETTINGCHANGE)
            && Instance is { } borderOwner && MicaWindowHelper.IsMicaEnabled())
        {
            borderOwner.ApplyWindowBorderColor(hWnd);
        }

        if ((msg == WM_SHOWWINDOW || (msg == WM_SIZE && (wParam == SIZE_RESTORED || wParam == SIZE_MAXIMIZED)))
            && Instance is { } cornerOwner)
        {
            Dispatcher.UIThread.Post(cornerOwner.UpdateDwmFrame);
        }

        if (msg == WM_NCPAINT)
        {
            handled = true;
            return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        if (msg == WM_SETTINGCHANGE && Instance is { } trayOwner)
        {
            trayOwner.UpdateSystemTrayStatus();
        }

        int borderEdge = msg == WM_NCHITTEST ? HitTestResizeBorder(hWnd, lParam) : HTNOWHERE;

        // ── Snap Layouts: report HTMAXBUTTON over the custom maximize button so Win11 shows the
        // layout flyout, and emulate hover/press/click since input now arrives as NC messages. ──
        if (Instance is { } self && self.WindowButtons.IsVisible)
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                    if (borderEdge is not HTNOWHERE and not HTTOP)
                    {
                        handled = true;
                        return borderEdge;
                    }
                    if (self.HitTestMaximizeButton(lParam))
                    {
                        handled = true;
                        return HTMAXBUTTON;
                    }
                    if (self.HitTestCaptionButtons(lParam))
                    {
                        handled = true;
                        return HTCLIENT;
                    }
                    break;

                case WM_NCMOUSEMOVE:
                    if (wParam == HTMAXBUTTON)
                    {
                        self.SetMaximizeButtonVisual(hover: true, self._maxButtonPressed);
                        TrackNonClientMouseLeave(hWnd);
                        handled = true;
                        return 0;
                    }
                    self.SetMaximizeButtonVisual(hover: false, pressed: false);
                    break;

                case WM_MOUSEMOVE:
                    if (self._maxButtonHover)
                        self.SetMaximizeButtonVisual(hover: false, pressed: false);
                    break;

                case WM_NCMOUSELEAVE:
                    self.SetMaximizeButtonVisual(hover: false, pressed: false);
                    break;

                case WM_NCLBUTTONDOWN when wParam == HTMAXBUTTON:
                    self.SetMaximizeButtonVisual(hover: true, pressed: true);
                    handled = true;
                    return 0;

                case WM_NCLBUTTONUP when wParam == HTMAXBUTTON:
                    bool wasPressed = self._maxButtonPressed;
                    self.SetMaximizeButtonVisual(hover: true, pressed: false);
                    if (wasPressed)
                        NativeMethods.PostMessage(hWnd, WM_SYSCOMMAND,
                            self.WindowState == WindowState.Maximized ? SC_RESTORE : SC_MAXIMIZE, 0);
                    handled = true;
                    return 0;

                case WM_NCLBUTTONDBLCLK when wParam == HTMAXBUTTON:
                    handled = true;   // the down/up pair already toggled; swallow the follow-up dblclk
                    return 0;
            }
        }

        if (borderEdge != HTNOWHERE)
        {
            handled = true;
            return borderEdge;
        }

        // Force client = full window rect. Avalonia's ExtendClientArea handler only overrides
        // the top inset, leaving the WS_THICKFRAME left/right/bottom resize border as glass.
        if (msg == WM_NCCALCSIZE && wParam.ToInt64() != 0)
        {
            // Maximized: client = work area (the window already equals it), not a phantom frame inset (#5117/#5013).
            if (NativeMethods.IsZoomed(hWnd))
            {
                nint monitor = NativeMethods.MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                if (monitor != 0)
                {
                    var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                    if (NativeMethods.GetMonitorInfo(monitor, ref mi))
                    {
                        var p = Marshal.PtrToStructure<NativeMethods.NCCALCSIZE_PARAMS>(lParam);
                        p.rgrc0 = mi.rcWork;
                        Marshal.StructureToPtr(p, lParam, false);
                    }
                }
            }
            handled = true;
            return 0;
        }

        // Intercept SetWindowLong(GWL_STYLE, ...) attempts and OR our required bits back into
        // the new style before Windows accepts the change. lParam points to a STYLESTRUCT
        // whose styleNew member is the proposed new style. We modify it in place and let the
        // chain continue (no handled=true) so Avalonia / DefWindowProc still process the
        // (now-corrected) message.
        if (msg == WM_STYLECHANGING && wParam.ToInt64() == GWL_STYLE)
        {
            var ss = Marshal.PtrToStructure<NativeMethods.STYLESTRUCT>(lParam);
            uint preserved = ss.styleNew | WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
            if (preserved != ss.styleNew)
            {
                ss.styleNew = preserved;
                Marshal.StructureToPtr(ss, lParam, false);
            }
        }

        // Override the max-size / max-position Avalonia would otherwise provide. On the
        // primary monitor (where the taskbar lives) Avalonia's defaults can leave ptMaxSize
        // equal to the current window size, so Aero Snap drag-to-top "maximizes" to the same
        // bounds and the window appears not to resize. We always report the current monitor's
        // work area, which is what Windows actually uses for native maximize.
        // handled = true so Avalonia's own WM_GETMINMAXINFO handler can't run after us and
        // overwrite the values we just set.
        if (msg == WM_GETMINMAXINFO)
        {
            nint monitor = NativeMethods.MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != 0)
            {
                var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (NativeMethods.GetMonitorInfo(monitor, ref mi))
                {
                    var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    mmi.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
                    mmi.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
                    mmi.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
                    mmi.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;
                    if (mmi.ptMaxTrackSize.X < mmi.ptMaxSize.X) mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                    if (mmi.ptMaxTrackSize.Y < mmi.ptMaxSize.Y) mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;
                    // Set ptMinTrackSize to MinWidth/MinHeight in DIPs plus the real
                    // WS_THICKFRAME inset. Avalonia's own handler would omit the inset for
                    // BorderOnly (BorderThickness returns 0), letting the outer window shrink
                    // below the client minimum — Avalonia then grows it back via SetWindowPos
                    // pinning x, pushing the right edge → the window slides past MinWidth.
                    if (Instance is { } w)
                    {
                        uint dpi = NativeMethods.GetDpiForWindow(hWnd);
                        if (dpi == 0) dpi = 96;
                        double scale = dpi / 96.0;
                        uint style = (uint)NativeMethods.GetWindowLongPtr(hWnd, GWL_STYLE).ToInt64();

                        var frame = default(NativeMethods.RECT);
                        int frameW = 0, frameH = 0;
                        if (NativeMethods.AdjustWindowRectExForDpi(ref frame, style, false, 0, dpi))
                        {
                            frameW = (-frame.Left) + frame.Right;
                            frameH = (-frame.Top) + frame.Bottom;
                        }

                        int minX = (int)Math.Ceiling(w.MinWidth * scale) + frameW;
                        int minY = (int)Math.Ceiling(w.MinHeight * scale) + frameH;
                        if (mmi.ptMinTrackSize.X < minX) mmi.ptMinTrackSize.X = minX;
                        if (mmi.ptMinTrackSize.Y < minY) mmi.ptMinTrackSize.Y = minY;
                    }

                    Marshal.StructureToPtr(mmi, lParam, false);
                    handled = true;
                    return 0;
                }
            }
        }
        return 0;
    }

    // P/Invokes compile on any platform; they are only called from code paths guarded by
    // OperatingSystem.IsWindows(), so non-Windows targets never invoke user32.dll at runtime.
    private static partial class NativeMethods
    {
        [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
        public static partial nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

        public static readonly nint HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
        public const int RRF_RT_REG_DWORD = 0x00000010;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int RegGetValueW(nint hkey, string lpSubKey, string lpValue, int dwFlags,
            out int pdwType, byte[] pvData, ref int pcbData);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(nint hWnd, uint Msg, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AdjustWindowRectExForDpi(ref RECT lpRect, uint dwStyle, [MarshalAs(UnmanagedType.Bool)] bool bMenu, uint dwExStyle, uint dpi);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsZoomed(nint hWnd);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool SetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

        [LibraryImport("dwmapi.dll")]
        public static partial int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS pMarInset);

        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STYLESTRUCT
        {
            public uint styleOld;
            public uint styleNew;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public uint cbSize;
            public uint dwFlags;
            public nint hwndTrack;
            public uint dwHoverTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public POINT ptMinPosition;
            public POINT ptMaxPosition;
            public RECT rcNormalPosition;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        // rgrc is a RECT[3] laid out inline; only rgrc[0] (the proposed client rect) is needed here.
        [StructLayout(LayoutKind.Sequential)]
        public struct NCCALCSIZE_PARAMS
        {
            public RECT rgrc0;
            public RECT rgrc1;
            public RECT rgrc2;
            public nint lppos;
        }
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e)
        => Close();

    // Manual title-bar drag state. Only used for touch/pen on Windows (see TitleBar_PointerPressed),
    // where Avalonia's BeginMoveDrag drives an OS modal loop the finger can't feed. Bound to the
    // owning pointer so a second contact can't hijack or end an in-progress drag.
    private IPointer? _titleBarDragPointer;
    private Point _titleBarDragOrigin;
    private bool _restoreThenDrag;   // press began while maximized → restore on first real move

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Manual drag only on Windows + touch/pen. Mouse keeps the OS move (Aero Snap), and on
        // macOS/Linux the native BeginMoveDrag already handles touch (and Wayland forbids self-positioning).
        bool manualDrag = OperatingSystem.IsWindows() && e.Pointer.Type != PointerType.Mouse;

        if (!manualDrag && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (!manualDrag)
        {
            BeginMoveDrag(e);
            return;
        }

        // Touch/pen on Windows: move the window manually (issue #4866).
        if (_titleBarDragPointer is not null)
            return;

        _titleBarDragPointer = e.Pointer;
        _titleBarDragOrigin = e.GetPosition(this);
        // Dragging a maximized window restores it first (matches the native mouse gesture).
        _restoreThenDrag = WindowState == WindowState.Maximized;
        e.Pointer.Capture(TitleBarDragArea);
        e.Handled = true;
    }

    private void TitleBar_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _titleBarDragPointer)
            return;

        Vector delta = e.GetPosition(this) - _titleBarDragOrigin;

        // Started on a maximized window: ignore tiny jitter (so a tap doesn't restore), then
        // restore-and-reposition under the finger before the normal drag takes over.
        if (_restoreThenDrag)
        {
            if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4)
                return;
            RestoreForTouchDrag(e.GetPosition(this));
            e.Handled = true;
            return;
        }

        if (delta.X == 0 && delta.Y == 0)
            return;

        // GetPosition is window-relative and Position is in screen pixels; scale converts between
        // them. Closed loop: the origin stays fixed and delta is re-measured against the moved
        // window each event, so the sub-pixel remainder is held in the geometry and re-applied
        // rather than accumulating. Round (not truncate) to keep the residual symmetric and <0.5px.
        double scale = RenderScaling;
        Position += new PixelVector((int)Math.Round(delta.X * scale), (int)Math.Round(delta.Y * scale));
        e.Handled = true;
    }

    // Restores a maximized window mid-drag and re-anchors it under the finger, matching the native
    // mouse gesture. The finger's screen point and its horizontal fraction of the title bar are
    // captured while still maximized; after WindowState.Normal the window is placed so that same
    // fraction of the (now restored) width sits under the finger. On Win32 the restore is
    // synchronous — ShowWindow sends WM_SIZE inline, so Bounds already reflects the restored size.
    private void RestoreForTouchDrag(Point grab)
    {
        double fraction = Bounds.Width > 0 ? Math.Clamp(grab.X / Bounds.Width, 0, 1) : 0.5;
        double titleY = grab.Y;
        PixelPoint fingerScreen = this.PointToScreen(grab);

        _restoreThenDrag = false;
        WindowState = WindowState.Normal;

        double scale = RenderScaling;
        var origin = new Point(fraction * Bounds.Width, titleY);
        Position = fingerScreen - new PixelVector(
            (int)Math.Round(origin.X * scale),
            (int)Math.Round(origin.Y * scale));
        _titleBarDragOrigin = origin;
    }

    private void TitleBar_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _titleBarDragPointer)
            return;

        _titleBarDragPointer = null;
        _restoreThenDrag = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void TitleBar_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _titleBarDragPointer)
        {
            _titleBarDragPointer = null;
            _restoreThenDrag = false;
        }
    }

    private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        // While the settings-search dropdown is open, drive it from the box: arrows move the
        // highlight, Enter jumps to it, Escape dismisses.
        if (ViewModel.IsSuggestionsOpen)
        {
            switch (e.Key)
            {
                case Key.Down: ViewModel.MoveSuggestionSelection(1); e.Handled = true; return;
                case Key.Up: ViewModel.MoveSuggestionSelection(-1); e.Handled = true; return;
                case Key.Escape: ViewModel.CloseSuggestions(); e.Handled = true; return;
                case Key.Enter: ViewModel.SubmitGlobalSearch(); e.Handled = true; return;
            }
        }
        else if (e.Key == Key.Enter)
        {
            ViewModel.SubmitGlobalSearch();
        }
    }

    private void ClearSearchBox_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.GlobalSearchText = "";
        GlobalSearchBox.Focus();
    }

    private void SuggestionsList_Tapped(object? sender, TappedEventArgs e)
    {
        if (SuggestionsList.SelectedItem is SettingsSearchResult result)
            ViewModel.SelectSuggestion(result);
    }

    private void OperationCard_Tapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        if ((sender as Control)?.DataContext is OperationViewModel op)
            op.ShowDetailsCommand.Execute(null);
    }

    // ─── Public navigation API ────────────────────────────────────────────────
    public void Navigate(PageType type) => ViewModel.NavigateTo(type);
    public void OpenManagerLogs(IPackageManager? manager = null) => ViewModel.OpenManagerLogs(manager);
    public void OpenManagerSettings(IPackageManager? manager = null) =>
        ViewModel.OpenManagerSettings(manager);
    public void ShowHelp(string uriAttachment = "") => ViewModel.ShowHelp(uriAttachment);

    /// <summary>
    /// Shows the ignored-updates editor as a modal surface inside this window. Keeping the
    /// surface in the owner's visual tree makes it resize with the app and avoids a second
    /// task-switcher/window-management target.
    /// </summary>
    public async Task ShowManageIgnoredUpdatesAsync()
    {
        var dialog = new ManageIgnoredUpdatesWindow();
        await ShowImmersiveDialogAsync(dialog);
    }

    public async Task ShowManageAutoUpdatesAsync()
    {
        var dialog = new ManageAutoUpdatesWindow();
        await ShowImmersiveDialogAsync(dialog);
    }

    // Immersive dialogs are hosted inside this window, so they are unreachable — and never complete —
    // while it is off screen (daemon launch). Bring it up for the dialog and put it back after.
    public async Task ShowDialogAndRestoreVisibilityAsync(ImmersiveDialog dialog)
    {
        bool reshide = !IsVisible;
        if (reshide)
            Show();

        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            if (reshide)
                Hide();
        }
    }

    public async Task ShowImmersiveDialogAsync(ImmersiveDialog dialog)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void CloseDialog(object? sender, EventArgs args) => completion.TrySetResult();
        bool opened = false;
        bool added = false;
        dialog.CloseRequested += CloseDialog;

        try
        {
            await _modalTransitionSemaphore.WaitAsync();
            try
            {
                if (_modalStack.Contains(dialog))
                    throw new InvalidOperationException("The immersive dialog is already open.");

                if (_modalStack.Count == 0)
                {
                    _focusBeforeModal = FocusManager?.GetFocusedElement() as Control;
                    HideNativeWebViewsForModal();
                    // Block pointer input without putting every underlying control into Avalonia's
                    // disabled visual state. The modal layer owns focus while it is visible.
                    MainContentRoot.IsHitTestVisible = false;
                    TitleBarGrid.IsHitTestVisible = false;
                }
                else
                {
                    _modalFocusHistory[_modalStack[^1]] =
                        FocusManager?.GetFocusedElement() as Control;
                }

                ModalContent.Content = null;
                _modalStack.Add(dialog);
                added = true;
                PresentModal(dialog);
                dialog.NotifyOpened();
                opened = true;
                await AnimateModalAsync(opening: true);
                dialog.NotifyPresented();
                FocusModalIfNeeded(dialog);
            }
            finally
            {
                _modalTransitionSemaphore.Release();
            }

            await completion.Task;
        }
        finally
        {
            dialog.CloseRequested -= CloseDialog;
            await _modalTransitionSemaphore.WaitAsync();
            try
            {
                int index = added ? _modalStack.IndexOf(dialog) : -1;
                bool isTopmost = index >= 0 && index == _modalStack.Count - 1;
                if (isTopmost)
                {
                    try
                    {
                        await AnimateModalAsync(opening: false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }
                    ModalContent.Content = null;
                }

                if (index >= 0)
                    _modalStack.RemoveAt(index);
                _modalFocusHistory.Remove(dialog);
                if (_modalMinimumSizeHistory.Remove(dialog, out var minimumSize))
                {
                    dialog.MinWidth = minimumSize.MinWidth;
                    dialog.MinHeight = minimumSize.MinHeight;
                }

                if (opened)
                {
                    try
                    {
                        dialog.NotifyClosed();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }
                }

                if (_modalStack.Count > 0)
                {
                    PresentModal(_modalStack[^1]);
                    ModalLayer.Opacity = 1;
                    ModalSurface.Opacity = 1;
                    ModalSurface.RenderTransform = null;
                    _modalStack[^1].NotifyPresented();
                    RestoreModalFocus(_modalStack[^1]);
                }
                else
                {
                    _modalTitleSubscription?.Dispose();
                    _modalTitleSubscription = null;
                    ModalLayer.IsVisible = false;
                    ModalContent.Content = null;
                    ModalTitle.Text = "";
                    ModalHeaderContent.Content = null;
                    MainContentRoot.IsHitTestVisible = true;
                    TitleBarGrid.IsHitTestVisible = true;
                    RestoreNativeWebViewsAfterModal();
                    Dispatcher.UIThread.Post(
                        () => _focusBeforeModal?.Focus(),
                        DispatcherPriority.Background);
                    _focusBeforeModal = null;
                }
            }
            finally
            {
                _modalTransitionSemaphore.Release();
            }
        }
    }

    private void PresentModal(ImmersiveDialog dialog)
    {
        _modalMinimumSizeHistory.TryAdd(dialog, (dialog.MinWidth, dialog.MinHeight));
        _modalTitleSubscription?.Dispose();
        _modalTitleSubscription = dialog.GetObservable(ImmersiveDialog.TitleProperty)
            .SubscribeValue(title => ModalTitle.Text = title ?? "");
        ModalCloseButton.IsVisible = dialog.IsCloseButtonVisible;
        // On macOS the close button sits on the leading edge, so the title starts after it.
        ModalTitle.Margin = OperatingSystem.IsMacOS() && dialog.IsCloseButtonVisible
            ? new Thickness(MAC_SHEET_CLOSE_INSET + MAC_SHEET_CLOSE_SIZE + 12, dialog.TitleMargin.Top,
                dialog.TitleMargin.Right, dialog.TitleMargin.Bottom)
            : dialog.TitleMargin;
        ModalHeaderContent.Margin = ModalTitle.Margin;
        ModalHeaderContent.Content = dialog.HeaderContent;
        ModalHeaderContent.IsVisible = dialog.HeaderContent is not null;
        ModalTitle.IsVisible = dialog.HeaderContent is null;
        ModalContent.Content = dialog;
        ModalLayer.IsVisible = true;
        UpdateModalSurfaceSize();
    }

    private void HideNativeWebViewsForModal()
    {
        _webViewsHiddenForModal.Clear();
        foreach (UniGetUiWebView webView in MainContentRoot.GetVisualDescendants().OfType<UniGetUiWebView>())
        {
            if (!webView.IsVisible)
                continue;

            _webViewsHiddenForModal.Add(webView);
            webView.IsVisible = false;
        }
    }

    private void RestoreNativeWebViewsAfterModal()
    {
        foreach (UniGetUiWebView webView in _webViewsHiddenForModal)
            webView.IsVisible = true;
        _webViewsHiddenForModal.Clear();
    }

    private void FocusModalIfNeeded(ImmersiveDialog dialog)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (ReferenceEquals(ModalContent.Content, dialog) && !dialog.IsKeyboardFocusWithin)
                    ModalCloseButton.Focus();
            },
            DispatcherPriority.Background);
    }

    private void RestoreModalFocus(ImmersiveDialog dialog)
    {
        _modalFocusHistory.Remove(dialog, out Control? previousFocus);
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!ReferenceEquals(ModalContent.Content, dialog))
                    return;
                if (previousFocus?.Focus() != true && !dialog.IsKeyboardFocusWithin)
                    ModalCloseButton.Focus();
            },
            DispatcherPriority.Background);
    }

    private void ModalCloseButton_Click(object? sender, RoutedEventArgs e) =>
        (ModalContent.Content as ImmersiveDialog)?.Close();

    private void ModalLayer_PointerPressed(object? sender, PointerPressedEventArgs e) =>
        _modalBackdropPressed = ReferenceEquals(e.Source, ModalLayer)
            && e.GetCurrentPoint(ModalLayer).Properties.IsLeftButtonPressed;

    private void ModalLayer_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        bool pressedOnBackdrop = _modalBackdropPressed;
        _modalBackdropPressed = false;
        if (!pressedOnBackdrop
            || e.InitialPressMouseButton != MouseButton.Left
            || ModalSurface.Bounds.Contains(e.GetPosition(ModalLayer)))
            return;

        if (ModalContent.Content is ImmersiveDialog dialog)
        {
            e.Handled = true;
            dialog.Close();
        }
    }

    private void ModalLayer_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _modalBackdropPressed = false;

    private void UpdateModalSurfaceSize()
    {
        if (ModalContent.Content is not ImmersiveDialog dialog)
            return;

        const double maximumSurfaceWidth = 1200;
        const double maximumSurfaceHeight = 900;
        double layerWidth = ModalLayer.Bounds.Width > 0 ? ModalLayer.Bounds.Width : Bounds.Width;
        double layerHeight = ModalLayer.Bounds.Height > 0 ? ModalLayer.Bounds.Height : Bounds.Height;
        double availableWidth = Math.Max(0, layerWidth - 96);
        double availableHeight = Math.Max(0, layerHeight - 96);

        ModalSurface.MaxWidth = Math.Min(maximumSurfaceWidth, availableWidth);
        ModalSurface.MaxHeight = Math.Min(maximumSurfaceHeight, availableHeight);
        ModalSurface.Width = double.IsFinite(dialog.MaxWidth)
            ? Math.Min(dialog.MaxWidth, ModalSurface.MaxWidth)
            : double.NaN;
        ModalSurface.Height = double.IsFinite(dialog.MaxHeight)
            ? Math.Min(dialog.MaxHeight, ModalSurface.MaxHeight)
            : double.NaN;

        if (_modalMinimumSizeHistory.TryGetValue(dialog, out var minimumSize))
        {
            dialog.MinWidth = Math.Min(minimumSize.MinWidth, ModalSurface.MaxWidth);
            double headerWidth = double.IsFinite(ModalSurface.Width) ? ModalSurface.Width : ModalSurface.MaxWidth;
            ModalHeader.Measure(new Size(headerWidth, double.PositiveInfinity));
            double headerHeight = Math.Max(ModalHeader.MinHeight, ModalHeader.DesiredSize.Height);
            double availableContentHeight = Math.Max(0, ModalSurface.MaxHeight - headerHeight);
            dialog.MinHeight = Math.Min(minimumSize.MinHeight, availableContentHeight);
        }
    }

    private async Task AnimateModalAsync(bool opening)
    {
        if (MotionPreference.ReducedMotion)
        {
            ModalLayer.Opacity = opening ? 1 : 0;
            ModalSurface.Opacity = opening ? 1 : 0;
            ModalSurface.RenderTransform = null;
            return;
        }

        var scale = new ScaleTransform();
        ModalSurface.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
        ModalSurface.RenderTransform = scale;

        double fromOpacity = opening ? 0 : 1;
        double toOpacity = opening ? 1 : 0;
        double fromScale = opening ? 1.06 : 1;
        double toScale = opening ? 1 : 1.06;
        var duration = TimeSpan.FromMilliseconds(opening ? 180 : 120);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            double progress = Math.Clamp(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds / duration.TotalMilliseconds,
                0,
                1);
            double eased = 1 - Math.Pow(1 - progress, 3);
            double opacity = fromOpacity + ((toOpacity - fromOpacity) * eased);
            double currentScale = fromScale + ((toScale - fromScale) * eased);

            ModalLayer.Opacity = opacity;
            ModalSurface.Opacity = opacity;
            scale.ScaleX = currentScale;
            scale.ScaleY = currentScale;

            if (progress >= 1)
                break;
            await Task.Delay(16);
        }

        ModalLayer.Opacity = toOpacity;
        ModalSurface.Opacity = toOpacity;
        scale.ScaleX = toScale;
        scale.ScaleY = toScale;
    }

    /// <summary>
    /// Focuses the global search box and optionally pre-fills a character typed
    /// while the package list had focus (type-to-search).
    /// </summary>
    public void FocusGlobalSearch(string prefill = "")
    {
        if (!string.IsNullOrEmpty(prefill))
        {
            ViewModel.GlobalSearchText = prefill;
            // Place cursor at end so the user can keep typing
            GlobalSearchBox.CaretIndex = prefill.Length;
        }
        GlobalSearchBox.Focus();
    }

    // ─── Public API (legacy compat) ───────────────────────────────────────────
    // Surfaces a fresh, auto-dismissing toast per call (name kept for pre-toast callers).
    public void ShowBanner(string title, string message, RuntimeNotificationLevel level, string? launchAction = null)
    {
        if (level == RuntimeNotificationLevel.Progress) return;

        var severity = level switch
        {
            RuntimeNotificationLevel.Error => InfoBarSeverity.Error,
            RuntimeNotificationLevel.Success => InfoBarSeverity.Success,
            _ => InfoBarSeverity.Informational,
        };

        var toast = new InfoBarViewModel
        {
            Title = title,
            Message = message,
            Severity = severity,
            IsClosable = true,
            IsOpen = true,
        };
        toast.OnClosed = () => ViewModel.DismissToast(toast);

        if (launchAction == UniGetUI.Interface.Enums.NotificationArguments.ShowOnUpdatesTab)
        {
            toast.BodyCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
            {
                ViewModel.NavigateTo(PageType.Updates);
                ViewModel.DismissToast(toast);
            });
        }

        ViewModel.ShowToast(toast);
    }

    // Pause/resume a toast's auto-dismiss countdown while the pointer is over it.
    private void Toast_PointerEntered(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is InfoBarViewModel vm)
            ViewModel.PauseToast(vm);
    }

    private void Toast_PointerExited(object? sender, PointerEventArgs e)
    {
        if ((sender as Control)?.DataContext is InfoBarViewModel vm)
            ViewModel.ResumeToast(vm);
    }

    public void UpdateSystemTrayStatus() => _trayService?.UpdateStatus();

    // A blinking text caret keeps the whole render loop running (about 30 frames a second), and
    // UniGetUI opens with the caret in the search box, so a window left open behind other apps
    // never went idle. Nobody types in a window that is not the active one, so its caret is
    // hidden until the window is active again, as native Windows text boxes do.
    private void SetFocusedCaretVisible(bool visible)
    {
        if (FocusManager?.GetFocusedElement() is not TextBox box)
            return;

        var presenter = box.GetVisualDescendants().OfType<global::Avalonia.Controls.Presenters.TextPresenter>().FirstOrDefault();
        if (presenter is null)
            return;

        if (visible)
            presenter.ShowCaret();
        else
            presenter.HideCaret();
    }

    private void UpdateOnScreenState()
    {
        bool wasOnScreen = _isOnScreen;
        _isOnScreen = IsVisible && WindowState != WindowState.Minimized;
        BackgroundEfficiencyMode.Refresh();
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        // Stop the open page's periodic work while nobody can see it (see SuspendForBackground).
        // Suspending again is harmless, and lets a minimized window that is then hidden to the
        // tray release its web views too.
        if (!_isOnScreen)
            viewModel.SuspendForBackground(releaseWebViews: !IsVisible);
        else if (!wasOnScreen)
            viewModel.ResumeFromBackground();
    }

    private void SyncShowWindowState(WindowState state)
    {
        if (OperatingSystem.IsWindows() && state is WindowState.Normal or WindowState.Maximized)
            WindowState = state;
    }

    public void ShowRuntimeNotification(string title, string message, RuntimeNotificationLevel level, string? launchAction = null) =>
        ShowBanner(title, message, level, launchAction);

    public InfoBarViewModel ShowActionToast(
        string title,
        string message,
        string actionText,
        Action action,
        InfoBarSeverity severity = InfoBarSeverity.Error,
        string? secondaryActionText = null,
        Action? secondaryAction = null,
        Action? onClosed = null)
    {
        var toast = new InfoBarViewModel
        {
            Title = title,
            Message = message,
            Severity = severity,
            IsClosable = true,
            IsOpen = true,
            ActionButtonText = actionText,
        };
        toast.OnClosed = () =>
        {
            ViewModel.DismissToast(toast);
            onClosed?.Invoke();
        };
        toast.ActionButtonCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
        {
            ViewModel.DismissToast(toast);
            action();
        });
        if (!string.IsNullOrEmpty(secondaryActionText) && secondaryAction is not null)
        {
            toast.SecondaryActionButtonText = secondaryActionText;
            toast.SecondaryActionButtonCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
            {
                ViewModel.DismissToast(toast);
                secondaryAction();
            });
        }
        ViewModel.ShowToast(toast);
        return toast;
    }

    public void DismissToast(InfoBarViewModel toast) => ViewModel.DismissToast(toast);

    // ─── BackgroundAPI integration ────────────────────────────────────────────
    public void ShowFromTray()
    {
        // Show() restores a hidden window to its pre-maximize size, so re-apply Maximized if it was:
        // a native maximize (Snap Layouts / Win+Up) never updates Avalonia's _showWindowState.
        bool restoreMaximized = !IsVisible && WindowState == WindowState.Maximized;
        if (!IsVisible)
            Show();
        if (restoreMaximized)
            WindowState = WindowState.Maximized;
        else if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();

        AvaloniaOperationRegistry.PromptPendingShortcutsIfAny();
    }

    public bool IsQuitting => _shutdownCoordinator.IsQuitting;

    internal bool HasUnsavedWork => ViewModel.HasUnsavedWork;

    internal bool HasOpenDialog => _modalStack.Count > 0 || NativePickerTracker.IsOpen;

    internal bool CanQuitWithoutAsking => ViewModel.CanShutdownWithoutAsking;

    public void QuitApplication() => _ = RequestQuitApplicationAsync();

    internal Task<bool> RequestQuitApplicationAsync(Action? onAuthorized = null) =>
        _shutdownCoordinator.RequestAsync(
            () => ViewModel.CanShutdownAsync(),
            ShutdownApplicationAsync,
            onAuthorized);

    private async Task ShutdownApplicationAsync()
    {
        _allowClose = true;
        ReleaseWindowResources();

        if (IsVisible)
            Hide();

        await StopAndExitApplicationAsync();
    }

    private static async Task StopAndExitApplicationAsync()
    {
        Logger.Warn("Quitting UniGetUI");
        await AvaloniaAutoUpdater.WaitForInstallerHandoffAsync();
        bool ipcStopped = false;
        try
        {
            await AvaloniaBootstrapper.StopBackgroundServicesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            ipcStopped = true;
        }
        catch (TimeoutException ex)
        {
            Logger.Warn("Timed out while stopping the Agent registration and IPC API during shutdown");
            Logger.Warn(ex);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        await AvaloniaAppHost.StopAcceptingLaunchesAsync();
        if (ipcStopped)
            AvaloniaAppHost.ReleaseSingleInstance();

        if (!AvaloniaAutoUpdater.InstallerLaunched)
        {
            string executablePath = AppRestartHelper.ResolveRestartExecutablePath(AppContext.BaseDirectory);
            foreach (string[] launch in AvaloniaAppHost.TakeLaunchesWhileQuitting())
            {
                if (!CoreTools.TryScheduleRelaunchAfterExit(executablePath, launch))
                    StartDirectly(executablePath, launch);
            }
        }

        Environment.Exit(0);
    }

    private static void StartDirectly(string executablePath, string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = false };
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Logger.Error("Could not start UniGetUI again for a launch made while it was quitting");
            Logger.Error(ex);
        }
    }

    public static void ApplyProxyVariableToProcess()
    {
        try
        {
            var proxyUri = Settings.GetProxyUrl();
            if (proxyUri is null || !Settings.Get(Settings.K.EnableProxy))
            {
                Environment.SetEnvironmentVariable("HTTP_PROXY", "", EnvironmentVariableTarget.Process);
                return;
            }

            string content;
            if (!Settings.Get(Settings.K.EnableProxyAuth))
            {
                content = proxyUri.ToString();
            }
            else
            {
                var creds = Settings.GetProxyCredentials();
                if (creds is null)
                {
                    content = proxyUri.ToString();
                }
                else
                {
                    content = $"{proxyUri.Scheme}://{Uri.EscapeDataString(creds.UserName)}"
                            + $":{Uri.EscapeDataString(creds.Password)}"
                            + $"@{proxyUri.AbsoluteUri.Replace($"{proxyUri.Scheme}://", "")}";
                }
            }

            Environment.SetEnvironmentVariable("HTTP_PROXY", content, EnvironmentVariableTarget.Process);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to apply proxy settings:");
            Logger.Error(ex);
        }
    }
}
