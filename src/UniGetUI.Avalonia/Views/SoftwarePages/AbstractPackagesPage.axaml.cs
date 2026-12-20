using System.ComponentModel;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniGetUI.Avalonia.Extensions;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.Avalonia.Views.Pages;

public abstract partial class AbstractPackagesPage : UserControl,
    IKeyboardShortcutListener, IEnterLeaveListener, ISearchBoxPage
{
    public PackagesPageViewModel ViewModel => (PackagesPageViewModel)DataContext!;
    private readonly ContextMenu? _contextMenu;
    private double _savedFilterPaneWidth = 220;
    private bool _isOverlayMode;
    private IDisposable? _inlineSidePanelBgBinding;
    private CancellationTokenSource? _inlineFilterPaneAnimCts;
    private CancellationTokenSource? _overlayFilterPaneAnimCts;
    private double? _overlayRestingOffsetX;
    private static readonly SplineEasing FluentEntranceEasing = new(0.1, 0.9, 0.2, 1.0);
    private static readonly TimeSpan FilterAnimationDuration = TimeSpan.FromMilliseconds(300);
    private readonly MenuFlyout _toolbarOverflowFlyout = new();

    protected AbstractPackagesPage(PackagesPageData data, Action<PackagesPageViewModel>? configureToolbar = null)
    {
        // InitializeComponent BEFORE setting DataContext so that the svg:Svg
        // Path binding has no context during XamlIlPopulate — Skia crashes if
        // it tries to load an SVG synchronously mid-init on macOS.
        InitializeComponent();
        DataContext = new PackagesPageViewModel(data);

        // Wire ViewModel events that need UI access
        ViewModel.FocusListRequested += OnFocusListRequested;
        ViewModel.HelpRequested += () => GetMainWindow()?.Navigate(PageType.Help);
        ViewModel.ManageIgnoredRequested += async () =>
        {
            if (GetMainWindow() is { } win)
                await win.ShowManageIgnoredUpdatesAsync();
        };
        ViewModel.ManageAutoUpdatesRequested += async () =>
        {
            if (GetMainWindow() is { } win)
                await win.ShowManageAutoUpdatesAsync();
        };

        // "New version" sort option is only relevant on the updates page
        OrderByNewVersion_Menu.IsVisible = ViewModel.RoleIsUpdateLike;
        OrderByDownloadSize_Menu.IsVisible = ViewModel.DownloadSizeColumnVisible;
        OrderByReleaseDate_Menu.IsVisible = ViewModel.ReleaseDateColumnVisible;
        OrderByInstallerHost_Menu.IsVisible = ViewModel.InstallerHostColumnVisible;
        OrderByPrice_Menu.IsVisible = ViewModel.PriceColumnVisible;
        PopulateColumnsSubmenu();
        if (OrderByButton.Flyout is MenuFlyout orderByFlyout)
            orderByFlyout.Opening += (_, _) => PopulateColumnsSubmenu();

        // Stamp initial checkmarks, then keep them in sync with sort-property changes
        UpdateSortMenuChecks();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(PackagesPageViewModel.SortFieldIndex)
                                  or nameof(PackagesPageViewModel.SortAscending))
            {
                UpdateSortMenuChecks();
                SyncOrderByButtonName();
                UpdateSortArrows();
            }
            if (args.PropertyName is nameof(PackagesPageViewModel.DownloadSizeColumnVisible))
                OrderByDownloadSize_Menu.IsVisible = ViewModel.DownloadSizeColumnVisible;
            if (args.PropertyName is nameof(PackagesPageViewModel.ReleaseDateColumnVisible))
                OrderByReleaseDate_Menu.IsVisible = ViewModel.ReleaseDateColumnVisible;
            if (args.PropertyName is nameof(PackagesPageViewModel.InstallerHostColumnVisible))
                OrderByInstallerHost_Menu.IsVisible = ViewModel.InstallerHostColumnVisible;
            if (args.PropertyName is nameof(PackagesPageViewModel.PriceColumnVisible))
                OrderByPrice_Menu.IsVisible = ViewModel.PriceColumnVisible;
            if (args.PropertyName is nameof(PackagesPageViewModel.InstallerHostColumnVisible)
                                  or nameof(PackagesPageViewModel.DownloadSizeColumnVisible)
                                  or nameof(PackagesPageViewModel.ReleaseDateColumnVisible))
                LoadRealizedRowValues();
            if (args.PropertyName is nameof(PackagesPageViewModel.ColumnsFitToWindow))
                ApplyColumnSizing();
            if (args.PropertyName is nameof(PackagesPageViewModel.IsFilterPaneOpen))
            {
                SyncFiltersButtonName();
                UpdateFilterPaneColumn(ViewModel.IsFilterPaneOpen, animate: true);
                UpdateDetailsPaneLayout();
            }
            // Set last by UpdateSubtitle, so the segments and the detail are both current by then
            if (args.PropertyName is nameof(PackagesPageViewModel.SubtitleAccessibleText))
            {
                UpdateSubtitleInlines();
            }
        };
        UpdateSubtitleInlines();
        SyncFiltersButtonName();
        SyncOrderByButtonName();

        // Reload button added before subclass toolbar items (mirrors WinUI AbstractPackagesPage)
        if (!ViewModel.DisableReload)
        {
            var reloadBtn = ViewModel.AddToolbarButton("reload", CoreTools.Translate("Reload"),
                ViewModel.TriggerReload);
            UpdateReloadButtonTooltip(reloadBtn);
        }

        // Build the toolbar now that both AXAML controls and the ViewModel are ready
        GenerateToolBar(ViewModel);
        configureToolbar?.Invoke(ViewModel);
        InitializeToolbarOverflow();
        ViewModel.FilteredPackages.SelectionStateChanged += (_, _) => ScheduleSelectionGatesRefresh();
        PackageList.SelectionChanged += (_, _) => ScheduleSelectionGatesRefresh();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PackagesPageViewModel.IsMainActionEnabled)
                or nameof(PackagesPageViewModel.IsRemoteHostSelected))
            {
                ScheduleSelectionGatesRefresh();
            }
        };
        ViewModel.FilteredPackagesRebuilding += SaveListSelection;
        ViewModel.FilteredPackagesRebuilt += RestoreListSelection;
        // Posted, so subclass predicates only run once their constructor has finished
        ScheduleSelectionGatesRefresh();

        // Double-click a package row → show details. DataGrid-level gestures also receive
        // header double-clicks, so require an actual row ancestor rather than blacklisting headers.
        PackageList.DoubleTapped += (_, e) =>
        {
            if (e.Source is not Visual source)
                return;

            var ancestors = source.GetVisualAncestors().ToList();
            if ((source is CheckBox || ancestors.Any(control => control is CheckBox))
                || (source is not DataGridRow && !ancestors.Any(control => control is DataGridRow)))
            {
                return;
            }

            _ = ShowDetailsForPackage(SelectedItem);
        };

        // The default SortMemberPath path resolves the property by reflection, which full-trim
        // NativeAOT release builds strip away — so CanUserSort reports false and header clicks are
        // silently dropped (issue #5103). CanUserSort is therefore set explicitly.
        foreach (var col in PackageList.Columns)
        {
            if (PackagesPageViewModel.SortIndexForColumn(col.Tag as string) is not null)
                col.CanUserSort = true;
        }
        PackageList.Sorting += (_, e) =>
        {
            e.Handled = true;
            if (PackagesPageViewModel.SortIndexForColumn(e.Column.Tag as string) is { } index)
                ViewModel.ToggleSort(index);
        };
        PackageList.AttachedToVisualTree += (_, _) => UpdateSortArrows();
        PackageList.PropertyChanged += (_, e) =>
        {
            if (e.Property == DataGrid.ItemsSourceProperty) UpdateSortArrows();
        };
        UpdateSortArrows();
        PackageListColumnLayout.TrackShownColumns(PackageList);
        ApplyColumnSizing();
        AttachedToVisualTree += (_, _) =>
        {
            ViewModel.LoadColumnLayout();
            if (!ViewModel.ColumnsFitToWindow) ApplyColumnSizing();
        };
        PackageListColumnLayout.WidthsSaved += () =>
        {
            if (!ViewModel.ColumnsFitToWindow) ApplyColumnSizing();
        };
        PackageList.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (!ViewModel.ColumnsFitToWindow
                && e.Source is Visual source
                && (source is DataGridColumnHeader || source.FindAncestorOfType<DataGridColumnHeader>() is not null))
                Dispatcher.UIThread.Post(() => PackageListColumnLayout.SaveFrom(PackageList), DispatcherPriority.Background);
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        // Keyboard shortcuts on the package list. Handled on the tunnel route (and even when
        // already handled) because the DataGrid swallows Enter on the bubble route otherwise.
        PackageList.AddHandler(KeyDownEvent, PackageList_KeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        // Type-to-search: printable characters typed while the list is focused
        // redirect focus + the typed character to the global search box.
        PackageList.TextInput += PackageList_TextInput;

        // Snap-close when splitter is dragged below the minimum (inline mode only).
        // Using ColumnDefinition.WidthProperty fires every drag step, not just on release.
        FilteringPanel.ColumnDefinitions[0]
            .GetObservable(ColumnDefinition.WidthProperty)
            .SubscribeValue(width =>
            {
                if (_isOverlayMode || !ViewModel.IsFilterPaneOpen) return;
                if (width.IsAbsolute && width.Value >= 100)
                {
                    _savedFilterPaneWidth = width.Value;
                    ViewModel.TrackedFilterPaneWidth = width.Value;
                    Settings.SetDictionaryItem(Settings.K.SidepanelWidths, ViewModel.PageName, (int)width.Value);
                }
                else if (width.IsAbsolute && width.Value < 100)
                {
                    _savedFilterPaneWidth = 220;
                    ViewModel.TrackedFilterPaneWidth = 220;
                    ViewModel.IsFilterPaneOpen = false;
                }
            });

        // Responsive: switch between inline and overlay modes based on content width.
        FilteringPanel.GetObservable(BoundsProperty)
            .SubscribeValue(bounds => OnFilteringPanelWidthChanged(bounds.Width));

        // Grid/icons views: stretch cards to fill each row then reflow (mirrors WinUI's
        // UniformGridLayout) instead of leaving wasted space to the right.
        GridViewItems.GetObservable(BoundsProperty)
            .SubscribeValue(bounds => UpdateGridCardWidth(bounds.Width));
        IconsViewItems.GetObservable(BoundsProperty)
            .SubscribeValue(bounds => UpdateIconCardWidth(bounds.Width));

        // Overlay backdrop dismisses the filter pane when tapped.
        FilterOverlayBackdrop.PointerPressed += (_, _) => ViewModel.IsFilterPaneOpen = false;

        PackageList.AddHandler(ContextRequestedEvent, PackageList_ContextRequested, RoutingStrategies.Tunnel);

        // Wire context menu (built by subclass)
        _contextMenu = GenerateContextMenu();
        if (_contextMenu is not null)
        {
            PackageList.ContextMenu = _contextMenu;
            _contextMenu.Opening += (_, _) =>
            {
                var pkg = SelectedItem;
                if (pkg is not null) WhenShowingContextMenu(pkg);
            };
        }

        // Restore per-page filter pane width from settings.
        var savedWidth = Settings.GetDictionaryItem<string, int>(Settings.K.SidepanelWidths, ViewModel.PageName);
        if (savedWidth >= 100) _savedFilterPaneWidth = savedWidth;
        ViewModel.TrackedFilterPaneWidth = _savedFilterPaneWidth;

        // Apply the initial filter-pane state (AXAML defaults to 220px open).
        UpdateFilterPaneColumn(ViewModel.IsFilterPaneOpen);
        InitializeDetailsPane();

        // Attach inline transitions AFTER the initial state so launch doesn't animate. The inline
        // pane uses Avalonia's RenderTransform while the separate compact pane uses the compositor.
        InlineSidePanel.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = FilterAnimationDuration,
                Easing = new SplineEasing(0.1, 0.9, 0.2, 1.0),
            },
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = FilterAnimationDuration,
                Easing = new SplineEasing(0.1, 0.9, 0.2, 1.0),
            },
        };
    }

    // Recompute the grid-view card slot width: fit as many >=275px columns as possible,
    // then divide the row evenly among them so cards stretch to fill (WinUI parity).
    private void UpdateGridCardWidth(double availableWidth)
    {
        if (availableWidth <= 0) return;
        const double minSlotWidth = 275 + 8; // 275px card + 4px margin per side
        int columns = Math.Max(1, (int)(availableWidth / minSlotWidth));
        ViewModel.GridCardWidth = Math.Floor(availableWidth / columns);
    }

    // Same as UpdateGridCardWidth, for the smaller icon tiles (>=128px columns).
    private void UpdateIconCardWidth(double availableWidth)
    {
        if (availableWidth <= 0) return;
        const double minSlotWidth = 128 + 8; // 128px tile + 4px margin per side
        int columns = Math.Max(1, (int)(availableWidth / minSlotWidth));
        ViewModel.IconCardWidth = Math.Floor(availableWidth / columns);
    }

    private void InitializeToolbarOverflow()
    {
        ToolBar.OverflowControl = ToolbarOverflowButton;
        ToolBar.LabelCollapseRequested = ViewModel.SetToolbarLabelsCollapsed;

        ToolBar.Children.Remove(ToolbarOverflowButton);
        foreach (var entry in ViewModel.ToolbarEntries)
            ToolBar.Children.Add(entry.Control);
        ToolBar.Children.Add(ToolbarOverflowButton);

        _toolbarOverflowFlyout.Opening += (_, _) => PopulateToolbarOverflowFlyout();
        ToolbarOverflowButton.Flyout = _toolbarOverflowFlyout;
    }

    private void PopulateToolbarOverflowFlyout()
    {
        var items = new List<object>();
        foreach (var control in ToolBar.OverflowedItems)
        {
            var entry = ViewModel.ToolbarEntries.FirstOrDefault(e => ReferenceEquals(e.Control, control));
            if (entry is null) continue;

            if (entry.Invoke is null && entry.InvokeAt is null)
            {
                if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator());
                continue;
            }

            var item = new MenuItem
            {
                Header = entry.Label,
                Icon = LoadMenuIcon(entry.IconName),
                IsEnabled = control.IsEnabled,
            };
            if (entry.InvokeAt is { } invokeAt)
                item.Click += (_, _) => Dispatcher.UIThread.Post(() => invokeAt(ToolbarOverflowButton));
            else if (entry.Invoke is { } invoke) item.Click += (_, _) => invoke();
            items.Add(item);
        }

        while (items.Count > 0 && items[^1] is Separator) items.RemoveAt(items.Count - 1);

        _toolbarOverflowFlyout.Items.Clear();
        foreach (var item in items) _toolbarOverflowFlyout.Items.Add(item);
    }

    // ─── UI-only: focus the package list ─────────────────────────────────────
    private void OnFocusListRequested() => PackageList.Focus();

    private void UpdateReloadButtonTooltip(Button reloadButton)
    {
        ToolTip.SetTip(reloadButton, ViewModel.ReloadButtonTooltip);
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(PackagesPageViewModel.ReloadButtonTooltip))
                ToolTip.SetTip(reloadButton, ViewModel.ReloadButtonTooltip);
        };
    }

    public void FocusPackageList()
    {
        if (ViewModel.MegaQueryBoxEnabled)
            Dispatcher.UIThread.Post(() =>
            {
                if (!ViewModel.MegaQueryVisible) return;
                MegaQueryBlock.Focus();
            }, DispatcherPriority.ApplicationIdle);
        else
            ViewModel.RequestFocusList();
    }
    public void FilterPackages() => ViewModel.FilterPackages();

    // ─── Abstract: let concrete pages add toolbar items ───────────────────────
    protected abstract void GenerateToolBar(PackagesPageViewModel vm);

    // ─── Abstract: per-page actions invoked by base class keyboard/mouse handlers ─
    /// <summary>Performs the page's primary action (install / uninstall / update) on the package.</summary>
    protected abstract void PerformMainPackageAction(IPackage? package);
    /// <summary>Opens the details dialog for the package.</summary>
    protected abstract Task ShowDetailsForPackage(IPackage? package);
    /// <summary>Opens the installation-options dialog for the package.</summary>
    protected abstract Task ShowInstallationOptionsForPackage(IPackage? package);

    // ─── Virtual: let concrete pages supply a context menu ────────────────────
    protected virtual ContextMenu? GenerateContextMenu() => null;
    protected virtual void WhenShowingContextMenu(IPackage package) { }

    // ─── Helper: create a 16×16 SvgIcon for use as a menu item icon ───────────
    protected static SvgIcon LoadMenuIcon(string svgName) => new()
    {
        Path = $"avares://UniGetUI/Assets/Symbols/{svgName}.svg",
        Width = 16,
        Height = 16,
    };

    /// <summary>"Copy link": puts a unigetui://package link to the selected package on the clipboard.</summary>
    protected MenuItem CreateCopyLinkMenuItem()
    {
        var item = new MenuItem { Header = CoreTools.Translate("Copy link"), Icon = LoadMenuIcon("share") };
        item.Click += (_, _) => _ = CopyPackageLinkAsync(SelectedItem);
        return item;
    }

    private static async Task CopyPackageLinkAsync(IPackage? package)
    {
        if (package is null || !PackageLink.CanLinkTo(package)
            || GetMainWindow() is not { } win || win.Clipboard is not { } clipboard) return;

        await clipboard.SetTextAsync(PackageLink.FromPackage(package).ToUri());

        if (win.DataContext is not MainWindowViewModel main) return;
        var toast = new InfoBarViewModel
        {
            Title = CoreTools.Translate("A link to {0} was copied to the clipboard", package.Name),
            Severity = InfoBarSeverity.Success,
            IsClosable = true,
            IsOpen = true,
        };
        toast.OnClosed = () => main.DismissToast(toast);
        main.ShowToast(toast);
    }

    // ─── Protected access to main toolbar controls for subclasses ─────────────
    /// <summary>Sets the icon and text of the primary action button.</summary>
    protected void SetMainButton(string svgName, string label, Action onClick)
    {
        MainToolbarButtonIcon.Path = $"avares://UniGetUI/Assets/Symbols/{svgName}.svg";
        MainToolbarButtonText.Text = label;
        AutomationProperties.SetName(MainToolbarButton, label);
        MainToolbarButton.Click += (_, _) => onClick();
    }

    /// <summary>Sets the dropdown flyout of the primary action button.</summary>
    protected void SetMainButtonDropdown(MenuFlyout flyout)
    {
        MainToolbarButtonDropdown.Flyout = flyout;
    }

    protected void SetPageOptions(Control control) => PageOptions.Content = control;

    protected void SetMainButtonState(bool enabled, bool showDropdown = true)
    {
        MainToolbarButton.IsEnabled = enabled;
        MainToolbarButtonDropdown.IsVisible = showDropdown;
        // Without its dropdown half, the main button must round its trailing corners too.
        MainToolbarButton.CornerRadius = showDropdown ? new CornerRadius(4, 0, 0, 4) : new CornerRadius(4);
        MainToolbarButton.Classes.Set("standalone", !showDropdown);
    }

    // ─── Package selection ────────────────────────────────────────────────────
    /// <summary>
    /// Returns the focused row's package, or the single checked package if
    /// nothing is focused. Mirrors the WinUI SelectedItem pattern.
    /// </summary>
    protected IPackage? SelectedItem
    {
        get
        {
            if (PackageList.SelectedItem is PackageWrapper w)
                return w.Package;

            var checked_ = ViewModel.FilteredPackages.GetCheckedPackages();
            if (checked_.Count == 1)
                return checked_.First();

            return null;
        }
    }

    protected bool HasSelectedItem => SelectedItem is not null;
    protected bool HasCheckedPackages => ViewModel.FilteredPackages.Any(w => w.IsChecked);

    // ─── Selection-dependent toolbar state ────────────────────────────────────
    private readonly List<(Control Control, Func<bool> CanExecute)> _selectionGates = [];
    private bool _selectionGatesRefreshPending;

    /// <summary>Keeps the control enabled only while canExecute holds, rechecked whenever
    /// packages are focused or checked.</summary>
    protected T EnableWhen<T>(T control, Func<bool> canExecute) where T : Control
    {
        _selectionGates.Add((control, canExecute));
        return control;
    }

    /// <summary>Gates the main button and its dropdown on at least one checked package.</summary>
    protected void EnableMainButtonWhenPackagesChecked()
    {
        EnableWhen(MainToolbarButton, () => ViewModel.IsMainActionEnabled && HasCheckedPackages);
        EnableWhen(MainToolbarButtonDropdown, () => ViewModel.IsMainActionEnabled && HasCheckedPackages);
    }

    protected void RefreshSelectionGates()
    {
        foreach (var (control, canExecute) in _selectionGates)
            control.IsEnabled = canExecute();
    }

    // Select all checks every row one by one; coalesce those into a single refresh
    private void ScheduleSelectionGatesRefresh()
    {
        if (_selectionGatesRefreshPending) return;
        _selectionGatesRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _selectionGatesRefreshPending = false;
            RefreshSelectionGates();
        });
    }

    // ─── Operation launchers (delegated to ViewModel) ─────────────────────────
    protected static Task LaunchInstall(
        IEnumerable<IPackage> packages,
        bool? elevated = null,
        bool? interactive = null,
        bool? no_integrity = null)
        => PackagesPageViewModel.LaunchInstall(packages, elevated, interactive, no_integrity);

    // ─── Sort menu checkmarks (UI reacts to ViewModel sort changes) ───────────
    private static TextBlock? Check(bool show) =>
        show ? new TextBlock { Text = "✓", FontSize = 12 } : null;

    private void SyncFiltersButtonName()
    {
        bool open = ViewModel.IsFilterPaneOpen;
        string state = open ? CoreTools.Translate("Open") : CoreTools.Translate("Closed");
        string label = CoreTools.Translate("Filters");
        AutomationProperties.SetName(ToggleFiltersButton, $"{label}, {state}");
    }

    private void SyncOrderByButtonName()
    {
        string direction = ViewModel.SortAscending
            ? CoreTools.Translate("Ascending")
            : CoreTools.Translate("Descending");
        AutomationProperties.SetName(
            OrderByButton,
            CoreTools.Translate("{0}: {1}, {2}", CoreTools.Translate("Order by"), ViewModel.SortFieldName, direction));
    }

    // The numbers are the information that changes: semibold in the body text colour, the words keep the secondary tone
    private void UpdateSubtitleInlines()
    {
        var inlines = new InlineCollection();
        foreach (SubtitleSegment segment in ViewModel.SubtitleSegments)
        {
            var run = new Run(segment.Text);
            if (segment.IsValue)
            {
                run.FontWeight = FontWeight.SemiBold;
                run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("TextFillColorPrimaryBrush"));
            }
            inlines.Add(run);
        }

        if (ViewModel.SubtitleDetail.Length > 0)
            inlines.Add(new Run(ViewModel.SubtitleDetail));

        MainSubtitle.Inlines = inlines;
        AutomationProperties.SetName(MainSubtitle, ViewModel.SubtitleAccessibleText);
    }

    private void UpdateSortMenuChecks()
    {
        OrderByName_Menu.Icon = Check(ViewModel.SortFieldIndex == 0);
        OrderById_Menu.Icon = Check(ViewModel.SortFieldIndex == 1);
        OrderByVersion_Menu.Icon = Check(ViewModel.SortFieldIndex == 2);
        OrderByNewVersion_Menu.Icon = Check(ViewModel.SortFieldIndex == 3);
        OrderBySource_Menu.Icon = Check(ViewModel.SortFieldIndex == 4);
        OrderByDownloadSize_Menu.Icon = Check(ViewModel.SortFieldIndex == 5);
        OrderByReleaseDate_Menu.Icon = Check(ViewModel.SortFieldIndex == 6);
        OrderByInstallerHost_Menu.Icon = Check(ViewModel.SortFieldIndex == 7);
        OrderByPrice_Menu.Icon = Check(ViewModel.SortFieldIndex == 8);
        OrderByAscending_Menu.Icon = Check(ViewModel.SortAscending);
        OrderByDescending_Menu.Icon = Check(!ViewModel.SortAscending);
    }

    private object? _selectedItemBeforeRebuild;
    private List<object>? _selectedItemsBeforeRebuild;

    private void SaveListSelection()
    {
        _selectedItemBeforeRebuild = PackageList.SelectedItem;
        _selectedItemsBeforeRebuild = PackageList.SelectedItems.Cast<object>().ToList();
    }

    private void RestoreListSelection()
    {
        object? primary = _selectedItemBeforeRebuild;
        List<object>? items = _selectedItemsBeforeRebuild;
        _selectedItemBeforeRebuild = null;
        _selectedItemsBeforeRebuild = null;
        if (primary is null || items is null) return;

        var present = new HashSet<object>(ViewModel.FilteredPackages, ReferenceEqualityComparer.Instance);
        if (present.Contains(primary)) PackageList.SelectedItem = primary;
        foreach (object item in items)
        {
            if (!ReferenceEquals(item, primary) && present.Contains(item))
                PackageList.SelectedItems.Add(item);
        }
    }

    private void UpdateSortArrows()
    {
        var view = PackageList.CollectionView;
        if (view is null) return;
        bool ascending = ViewModel.SortAscending;
        var direction = ascending ? ListSortDirection.Ascending : ListSortDirection.Descending;
        int sortIndex = ViewModel.SortFieldIndex;
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            foreach (var col in PackageList.Columns)
            {
                if (PackagesPageViewModel.SortIndexForColumn(col.Tag as string) != sortIndex)
                {
                    col.CustomSortComparer = null;
                    continue;
                }

                var comparer = ObservablePackageCollection.GetColumnComparer(
                    PackagesPageViewModel.SorterForIndex(sortIndex), ascending);
                col.CustomSortComparer = comparer;
                view.SortDescriptions.Add(DataGridSortDescription.FromComparer(comparer, direction));
            }
        }
    }

    // ─── IKeyboardShortcutListener ────────────────────────────────────────────
    public void SearchTriggered() => GetMainWindow()?.FocusGlobalSearch();

    public void ReloadTriggered() => ViewModel.TriggerReload();
    public void SelectAllTriggered() => ViewModel.ToggleSelectAll();
    public void DetailsTriggered() { if (SelectedItem is { } pkg) _ = ShowDetailsForPackage(pkg); }

    // ─── IEnterLeaveListener ──────────────────────────────────────────────────
    public virtual void OnEnter() => ViewModel.ReloadIfManagerBecameReady();
    public virtual void OnLeave() { }

    // ─── ISearchBoxPage ───────────────────────────────────────────────────────
    public string QueryBackup
    {
        get => ViewModel.QueryBackup;
        set => ViewModel.QueryBackup = value;
    }

    public string SearchBoxPlaceholder => ViewModel.SearchBoxPlaceholder;

    public void SearchBox_QuerySubmitted(object? sender, EventArgs? e) => ViewModel.HandleSearchSubmitted();

    private void MegaQueryBlock_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Return)
            ViewModel.SubmitSearch();
    }

    // Accelerator hints shown in package context menus; handling lives in PackageList_KeyDown below.
    // Rendered manually (not via MenuItem.InputGesture) because Avalonia's Key enum aliases
    // Enter→Return and would display "Return" instead of WinUI's "Enter".
    protected const string MainActionShortcut = "Ctrl+Enter";
    protected const string OptionsShortcut = "Alt+Enter";
    protected const string DetailsShortcut = "Enter";

    /// <summary>Builds a menu header with the label on the left and a dimmed, right-aligned shortcut hint.</summary>
    protected static Control ShortcutHeader(string label, string shortcut)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var hint = new TextBlock
        {
            Text = shortcut,
            Opacity = 0.6,
            Margin = new Thickness(24, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(hint, 1);
        grid.Children.Add(hint);
        return grid;
    }

    private void PackageList_KeyDown(object? sender, KeyEventArgs e)
    {
        var pkg = SelectedItem;
        if (pkg is null) return;

        bool ctrl = PlatformShortcuts.HasPrimary(e.KeyModifiers);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (e.Key is Key.Enter or Key.Return)
        {
            if (alt)
                _ = ShowInstallationOptionsForPackage(pkg);
            else if (ctrl)
                PerformMainPackageAction(pkg);
            else
                _ = ShowDetailsForPackage(pkg);
            e.Handled = true;
        }
    }

    private void PackageList_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Visual source
            || (source is not DataGridColumnHeader && source.FindAncestorOfType<DataGridColumnHeader>() is null))
            return;

        e.Handled = true;
        var menu = new ContextMenu();
        foreach (Control item in BuildColumnMenuItems()) menu.Items.Add(item);
        menu.Open(PackageList);
    }

    private void PopulateColumnsSubmenu()
    {
        Columns_Menu.Items.Clear();
        foreach (Control item in BuildColumnMenuItems()) Columns_Menu.Items.Add(item);
    }

    private List<Control> BuildColumnMenuItems()
    {
        var vm = ViewModel;
        var items = new List<Control>
        {
            ColumnMenuItem(CoreTools.Translate("Package Name"), PackagesPageViewModel.NameColumn, vm.NameColumnVisible),
            ColumnMenuItem(CoreTools.Translate("Package ID"), PackagesPageViewModel.IdColumn, vm.IdColumnVisible),
            ColumnMenuItem(CoreTools.Translate("Version"), PackagesPageViewModel.VersionColumn, vm.VersionColumnVisible),
        };
        if (vm.RoleIsUpdateLike)
            items.Add(ColumnMenuItem(CoreTools.Translate("New version"), PackagesPageViewModel.NewVersionColumn, vm.NewVersionHeaderVisible));
        items.Add(ColumnMenuItem(CoreTools.Translate("Source"), PackagesPageViewModel.SourceColumn, vm.SourceColumnVisible));
        if (vm.OptionalColumnsAvailable)
        {
            items.Add(new Separator());
            items.Add(ColumnMenuItem(CoreTools.Translate("Installer host"), PackagesPageViewModel.InstallerHostColumn, vm.InstallerHostColumnVisible));
            items.Add(ColumnMenuItem(CoreTools.Translate("Download size"), PackagesPageViewModel.DownloadSizeColumn, vm.DownloadSizeColumnVisible));
            items.Add(ColumnMenuItem(CoreTools.Translate("Release date"), PackagesPageViewModel.ReleaseDateColumn, vm.ReleaseDateColumnVisible));
        }
        if (vm.PriceColumnAvailable)
            items.Add(ColumnMenuItem(CoreTools.Translate("Price"), PackagesPageViewModel.PriceColumn, vm.PriceColumnVisible));

        var shown = items.OfType<MenuItem>().Where(item => item.IsChecked).ToList();
        if (shown.Count == 1) shown[0].IsEnabled = false;

        bool fit = vm.ColumnsFitToWindow;
        var fitItem = new MenuItem
        {
            Header = CoreTools.Translate("Fit columns to the window"),
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = fit,
        };
        fitItem.Click += (_, _) =>
        {
            if (fit) PackageListColumnLayout.SeedFrom(PackageList);
            PackagesPageViewModel.SetColumnsFitToWindow(!fit);
        };
        items.Add(new Separator());
        items.Add(fitItem);
        return items;
    }

    private void ApplyColumnSizing() => PackageListColumnLayout.Apply(PackageList, ViewModel.ColumnsFitToWindow);

    private static MenuItem ColumnMenuItem(string label, string column, bool isChecked)
    {
        var item = new MenuItem
        {
            Header = label,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = isChecked,
        };
        item.Click += (_, _) => PackagesPageViewModel.SetColumnVisible(column, !isChecked);
        return item;
    }

    private void LoadRealizedRowValues()
    {
        foreach (DataGridRow row in PackageList.GetVisualDescendants().OfType<DataGridRow>())
        {
            if (row.DataContext is not PackageWrapper wrapper) continue;
            wrapper.EnsureInstallerHostLoaded();
            wrapper.EnsureDownloadSizeLoaded();
            wrapper.EnsureReleaseDateLoaded();
        }
    }

    private void PackageList_TextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;

        // Append the typed character to the current query and move focus to the search box
        GetMainWindow()?.FocusGlobalSearch(ViewModel.GlobalQueryText + e.Text);
        e.Handled = true;
    }

    // ─── Filter pane column width management ─────────────────────────────────

    private void OnFilteringPanelWidthChanged(double width)
    {
        if (width <= 0) return; // layout not complete yet
        bool shouldBeOverlay = width < 1000;
        if (shouldBeOverlay == _isOverlayMode)
        {
            UpdateDetailsPaneLayout();
            return;
        }

        _isOverlayMode = shouldBeOverlay;
        ViewModel.FilterPaneOverlaysContent = _isOverlayMode;

        // Presentation changes must not alter the user's logical open/closed choice. Each mode
        // owns a separate visual, so switching modes only activates the appropriate instance.
        UpdateFilterPaneColumn(ViewModel.IsFilterPaneOpen);
        UpdateDetailsPaneLayout();
    }

    private void UpdateFilterPaneColumn(bool open, bool animate = false)
    {
        if (FilteringPanel.ColumnDefinitions.Count < 2) return;

        if (_isOverlayMode)
        {
            DeactivateInlineFilterPane();

            // Package list fills full width; filter pane and splitter take no space.
            FilteringPanel.ColumnDefinitions[0].Width = new GridLength(0);
            FilteringPanel.ColumnDefinitions[1].Width = new GridLength(0);
            OverlaySidePanel.Width = _savedFilterPaneWidth;

            if (animate && !MotionPreference.ReducedMotion)
                AnimateOverlayFilterPane(open);
            else
                SetOverlayFilterPaneInstant(open);
        }
        else
        {
            DeactivateOverlayFilterPane();
            RestoreInlineSidePanelLayout();

            if (animate && !MotionPreference.ReducedMotion)
            {
                AnimateInlineFilterPane(open);
            }
            else
            {
                InlineSidePanel.IsVisible = open;
                SetInlineSidePanelTransformInstant(open ? 0 : -_savedFilterPaneWidth);
                FilteringPanel.ColumnDefinitions[0].Width = open ? new GridLength(_savedFilterPaneWidth) : new GridLength(0);
                FilteringPanel.ColumnDefinitions[1].Width = open ? new GridLength(12) : new GridLength(0);
            }
        }
    }

    private async void AnimateOverlayFilterPane(bool open)
    {
        _overlayFilterPaneAnimCts?.Cancel();
        var cts = new CancellationTokenSource();
        _overlayFilterPaneAnimCts = cts;

        var paneVisual = ElementComposition.GetElementVisual(OverlaySidePanel);
        var backdropVisual = ElementComposition.GetElementVisual(FilterOverlayBackdrop);
        if (paneVisual is null || backdropVisual is null)
        {
            SetOverlayFilterPaneInstant(open);
            return;
        }

        paneVisual.StopAnimation("Offset");
        paneVisual.StopAnimation("Opacity");
        backdropVisual.StopAnimation("Opacity");
        double restingOffsetX = _overlayRestingOffsetX ??= paneVisual.Offset.X;
        paneVisual.Offset = new Vector3D(restingOffsetX, paneVisual.Offset.Y, paneVisual.Offset.Z);

        if (open)
        {
            OverlaySidePanel.IsVisible = true;
            FilterOverlayBackdrop.IsVisible = true;
            StartCompositionOffsetAnimation(paneVisual, restingOffsetX, -_savedFilterPaneWidth, 0);
            StartCompositionOpacityAnimation(paneVisual, 0, 1);
            StartCompositionOpacityAnimation(backdropVisual, 0, 1);
            return;
        }

        StartCompositionOffsetAnimation(paneVisual, restingOffsetX, 0, -_savedFilterPaneWidth);
        StartCompositionOpacityAnimation(paneVisual, 1, 0);
        StartCompositionOpacityAnimation(backdropVisual, 1, 0);
        try { await Task.Delay(FilterAnimationDuration, cts.Token); }
        catch (TaskCanceledException) { return; }
        if (!ReferenceEquals(_overlayFilterPaneAnimCts, cts) || cts.IsCancellationRequested) return;
        paneVisual.StopAnimation("Offset");
        paneVisual.StopAnimation("Opacity");
        backdropVisual.StopAnimation("Opacity");
        paneVisual.Offset = new Vector3D(restingOffsetX, paneVisual.Offset.Y, paneVisual.Offset.Z);
        paneVisual.Opacity = 1;
        backdropVisual.Opacity = 1;
        OverlaySidePanel.IsVisible = false;
        FilterOverlayBackdrop.IsVisible = false;
    }

    private static void StartCompositionOffsetAnimation(
        CompositionVisual visual,
        double restingOffsetX,
        double fromX,
        double toX)
    {
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.Duration = FilterAnimationDuration;
        Vector3D restingOffset = new(restingOffsetX, visual.Offset.Y, visual.Offset.Z);
        for (int step = 0; step <= 20; step++)
        {
            float progress = step / 20f;
            double eased = FluentEntranceEasing.Ease(progress);
            double x = fromX + ((toX - fromX) * eased);
            animation.InsertKeyFrame(progress,
                new Vector3D(restingOffset.X + x, restingOffset.Y, restingOffset.Z));
        }
        visual.StartAnimation("Offset", animation);
    }

    private static void StartCompositionOpacityAnimation(CompositionVisual visual, double from, double to)
    {
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = FilterAnimationDuration;
        for (int step = 0; step <= 20; step++)
        {
            float progress = step / 20f;
            double eased = FluentEntranceEasing.Ease(progress);
            animation.InsertKeyFrame(progress, (float)(from + ((to - from) * eased)));
        }
        visual.StartAnimation("Opacity", animation);
    }

    private void SetOverlayFilterPaneInstant(bool open)
    {
        _overlayFilterPaneAnimCts?.Cancel();
        OverlaySidePanel.IsVisible = open;
        FilterOverlayBackdrop.IsVisible = open;

        if (ElementComposition.GetElementVisual(OverlaySidePanel) is not { } paneVisual ||
            ElementComposition.GetElementVisual(FilterOverlayBackdrop) is not { } backdropVisual)
            return;

        paneVisual.StopAnimation("Offset");
        paneVisual.StopAnimation("Opacity");
        backdropVisual.StopAnimation("Opacity");
        double restingOffsetX = _overlayRestingOffsetX ??= paneVisual.Offset.X;
        paneVisual.Offset = new Vector3D(
            restingOffsetX + (open ? 0 : -_savedFilterPaneWidth),
            paneVisual.Offset.Y,
            paneVisual.Offset.Z);
        paneVisual.Opacity = open ? 1 : 0;
        backdropVisual.Opacity = open ? 1 : 0;
    }

    private void DeactivateOverlayFilterPane()
    {
        SetOverlayFilterPaneInstant(false);
        OverlaySidePanel.IsVisible = false;
        FilterOverlayBackdrop.IsVisible = false;
    }

    private void DeactivateInlineFilterPane()
    {
        _inlineFilterPaneAnimCts?.Cancel();
        RestoreInlineSidePanelLayout();
        SetInlineSidePanelTransformInstant(0);
        InlineSidePanel.IsVisible = false;
    }

    // Reserve/release the inline pane's column in one step (a single reflow, not a per-frame tween),
    // and slide the pane itself in/out via its Avalonia RenderTransform (clipped by FilteringPanel) —
    // tweening the column width reflowed the package list every frame and felt laggy. The toolbar
    // buttons still slide via their MinWidth transition.
    private async void AnimateInlineFilterPane(bool open)
    {
        _inlineFilterPaneAnimCts?.Cancel();
        var cts = new CancellationTokenSource();
        _inlineFilterPaneAnimCts = cts;

        var col0 = FilteringPanel.ColumnDefinitions[0];
        var col1 = FilteringPanel.ColumnDefinitions[1];

        if (open)
        {
            // Reserve the column (one reflow), then slide the pane in from -width to 0.
            col0.Width = new GridLength(_savedFilterPaneWidth);
            col1.Width = new GridLength(12);
            InlineSidePanel.IsVisible = true;
            InlineSidePanel.RenderTransform = TranslateX(0);
        }
        else
        {
            // Reclaim the list width in one reflow NOW and float the pane over the list, then slide
            // the floating pane out — otherwise the list sits beside an empty gap and only snaps to
            // full width when the slide ends. Inline positioning is restored on the next open by
            // UpdateFilterPaneColumn.
            double w = _savedFilterPaneWidth;
            Grid.SetColumnSpan(InlineSidePanel, 3);
            InlineSidePanel.ZIndex = 10;
            InlineSidePanel.Width = w;
            InlineSidePanel.HorizontalAlignment = HorizontalAlignment.Left;
            InlineSidePanel.CornerRadius = new CornerRadius(0, 8, 8, 0);
            InlineSidePanel.BorderThickness = new Thickness(0, 1, 1, 1);
            _inlineSidePanelBgBinding ??= InlineSidePanel.Bind(
                Border.BackgroundProperty,
                this.GetResourceObservable("AppWindowBackground"));
            col0.Width = new GridLength(0);
            col1.Width = new GridLength(0);

            InlineSidePanel.RenderTransform = TranslateX(-w);
            try { await Task.Delay(FilterAnimationDuration, cts.Token); }
            catch (TaskCanceledException) { return; }
            if (!ReferenceEquals(_inlineFilterPaneAnimCts, cts) || cts.IsCancellationRequested) return;
            InlineSidePanel.IsVisible = false;
            RestoreInlineSidePanelLayout();
        }
    }

    private static ITransform TranslateX(double x)
        => TransformOperations.Parse(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"translateX({x}px)"));

    // Set the pane transform without triggering the slide transition (for initial/mode-change states).
    private void SetInlineSidePanelTransformInstant(double translateX)
    {
        var transitions = InlineSidePanel.Transitions;
        InlineSidePanel.Transitions = null;
        InlineSidePanel.RenderTransform = TranslateX(translateX);
        InlineSidePanel.Transitions = transitions;
    }

    private void RestoreInlineSidePanelLayout()
    {
        Grid.SetColumnSpan(InlineSidePanel, 1);
        InlineSidePanel.ZIndex = 0;
        InlineSidePanel.Width = double.NaN;
        InlineSidePanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        InlineSidePanel.CornerRadius = new CornerRadius(8);
        InlineSidePanel.BorderThickness = new Thickness(0);
        _inlineSidePanelBgBinding?.Dispose();
        _inlineSidePanelBgBinding = null;
        InlineSidePanel.Background = null;
    }

    // ─── Card overflow button (Grid / Icons view) ─────────────────────────────
    private void CardOverflowButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PackageWrapper wrapper } button) return;
        PackageList.SelectedItem = wrapper;
        if (_contextMenu is null) return;
        WhenShowingContextMenu(wrapper.Package);
        _contextMenu.PlacementTarget = button;
        _contextMenu.Open();
        e.Handled = true;
    }

    // ─── Shared cross-page helpers ────────────────────────────────────────────
    protected static MainWindow? GetMainWindow()
        => Application.Current?.ApplicationLifetime
            is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow w } ? w : null;

    // ─── CSV export ───────────────────────────────────────────────────────────
    // Exports the checked packages, or the whole filtered list when nothing is checked.
    protected async Task ExportPackagesToCsvAsync()
    {
        if (GetMainWindow() is not { } win) return;

        var vm = ViewModel;
        var packages = vm.FilteredPackages.GetCheckedPackages();
        if (packages.Count == 0) packages = vm.FilteredPackages.GetPackages();

        if (packages.Count == 0)
        {
            MainWindow.Instance?.ShowBanner(
                CoreTools.Translate("Nothing to export"),
                CoreTools.Translate("There are no packages to export."),
                MainWindow.RuntimeNotificationLevel.Error);
            return;
        }

        var file = await NativePickerTracker.Track(win.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = CoreTools.MakeValidFileName(vm.PageTitle) + ".csv",
            FileTypeChoices =
            [
                new FilePickerFileType(CoreTools.Translate("CSV file")) { Patterns = ["*.csv"] },
            ],
        }));

        var path = file?.TryGetLocalPath();
        if (path is null) return;

        try
        {
            // UTF-8 BOM so Excel renders accented package names correctly
            await File.WriteAllTextAsync(path, BuildCsv(packages, vm.RoleIsUpdateLike), new UTF8Encoding(true));

            MainWindow.Instance?.ShowBanner(
                CoreTools.Translate("Success!"),
                CoreTools.Translate("The file was saved to {0}", path),
                MainWindow.RuntimeNotificationLevel.Success);

            await CoreTools.ShowFileOnExplorer(path);
        }
        catch (Exception ex)
        {
            Logger.Error("An error occurred while exporting packages to CSV");
            Logger.Error(ex);
            MainWindow.Instance?.ShowBanner(
                CoreTools.Translate("An error occurred"),
                CoreTools.Translate("The file could not be saved:") + " " + ex.Message,
                MainWindow.RuntimeNotificationLevel.Error);
        }
    }

    private static string BuildCsv(IReadOnlyList<IPackage> packages, bool includeNewVersion)
    {
        var sb = new StringBuilder();

        var header = new List<string> { CoreTools.Translate("Package Name"), CoreTools.Translate("Package ID"), CoreTools.Translate("Version") };
        if (includeNewVersion) header.Add(CoreTools.Translate("New version"));
        header.Add(CoreTools.Translate("Source"));
        sb.AppendLine(string.Join(",", header.Select(CsvEscape)));

        foreach (var p in packages)
        {
            var row = new List<string> { p.Name, p.Id, p.VersionString };
            if (includeNewVersion) row.Add(p.NewVersionString);
            row.Add(p.Source.AsString_DisplayName);
            sb.AppendLine(string.Join(",", row.Select(CsvEscape)));
        }

        return sb.ToString();
    }

    private static string CsvEscape(string? field)
    {
        field ??= "";

        // Guard against spreadsheet formula injection (CWE-1236): package metadata is
        // external, and a value starting with one of these executes as a formula in Excel/Sheets.
        if (field.Length > 0 && "=+-@\t\r".IndexOf(field[0]) >= 0)
            field = "'" + field;

        if (field.IndexOfAny(['"', ',', '\n', '\r']) >= 0)
            return "\"" + field.Replace("\"", "\"\"") + "\"";
        return field;
    }
}
