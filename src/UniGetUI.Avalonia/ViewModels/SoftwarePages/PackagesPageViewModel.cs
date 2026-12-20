using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.Views;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Telemetry;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.RemoteHosts;

namespace UniGetUI.Avalonia.ViewModels.Pages;

public sealed record ToolbarEntry(
    Control Control,
    string IconName,
    string Label,
    Action? Invoke,
    Action<Control>? InvokeAt = null);

public enum SearchMode { Both, Name, Id, Exact, Similar }

public enum PackageViewMode { List = 0, Grid = 1, Icons = 2 }

public enum ReloadReason
{
    FirstRun,
    Automated,
    Manual,
    External,
}

public struct PackagesPageData
{
    public bool DisableAutomaticPackageLoadOnStart;
    public bool MegaQueryBlockEnabled;
    public bool PackagesAreCheckedByDefault;
    public bool ShowLastLoadTime;
    public bool DisableSuggestedResultsRadio;
    public bool DisableFilterOnQueryChange;
    public bool DisableReload;

    public OperationType PageRole;
    public bool SupportsRemoteHosts;
    // Discover sets it: a Price column is offered while an enabled manager reports prices.
    public bool ShowsPrices;
    public bool ShowsCustomOptions;
    public AbstractPackageLoader Loader;

    public string PageName;
    public string PageTitle;
    public string IconName;   // SVG filename without extension, e.g. "search"

    public string NoPackages_BackgroundText;
    public string NoPackages_ImagePath;   // optional avares:// illustration shown when no packages are present
    public string NoPackages_SourcesText;
    public string NoPackages_SubtitleText_Base;
    public string MainSubtitle_StillLoading;
    public string NoMatches_BackgroundText;
}

/// <summary>
/// Represents a node in the sources tree (replaces WinUI TreeViewNode).
/// </summary>
public class SourceTreeNode : INotifyPropertyChanged
{
    public string? PackageName { get; set; }
    public string? PackageID { get; init; }
    public string? Version { get; init; }
    public string? Source { get; init; }

    /// <summary>Identifies the manager or source across rebuilds of the tree, to keep its selection.</summary>
    public string? SelectionKey { get; init; }

    public AvaloniaList<SourceTreeNode> Children { get; }

    public bool HasChildren => Children.Count > 0;

    public SourceTreeNode()
    {
        Children = new AvaloniaList<SourceTreeNode>();
        Children.CollectionChanged += (_, _) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChildren)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); }
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded))); }
    }
}

public partial class PackagesPageViewModel : ViewModelBase
{
    private const int MaximumPreloadedIcons = 512;
    // Live width of the filter pane. Code-behind keeps this in sync with the GridSplitter
    // so the toolbar's main button (bound to FilterPaneColumnWidth) tracks resizes.
    private double _trackedFilterPaneWidth = 220.0;
    public double TrackedFilterPaneWidth
    {
        get => _trackedFilterPaneWidth;
        set
        {
            if (Math.Abs(_trackedFilterPaneWidth - value) < 0.5) return;
            _trackedFilterPaneWidth = value;
            if (IsFilterPaneOpen) OnPropertyChanged(nameof(FilterPaneColumnWidth));
        }
    }

    private bool _filterPaneOverlaysContent;
    public bool FilterPaneOverlaysContent
    {
        get => _filterPaneOverlaysContent;
        set
        {
            if (_filterPaneOverlaysContent == value) return;
            _filterPaneOverlaysContent = value;
            OnPropertyChanged(nameof(FilterPaneColumnWidth));
        }
    }

    public double FilterPaneColumnWidth =>
        IsFilterPaneOpen && !FilterPaneOverlaysContent ? _trackedFilterPaneWidth : 0.0;
    partial void OnIsFilterPaneOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(FilterPaneColumnWidth));
        Settings.SetDictionaryItem(Settings.K.HideToggleFilters, PageName, !value);
    }

    // ─── Static config (set once in constructor) ──────────────────────────────
    public readonly string PageName;
    public readonly bool MegaQueryBoxEnabled;
    public readonly bool DisableFilterOnQueryChange;
    public readonly bool DisableReload;
    public readonly bool LoadsOnStart;
    public readonly bool RoleIsUpdateLike;
    public bool SimilarSearchEnabled { get; private set; }
    public readonly bool OptionalColumnsAvailable;
    private readonly bool _showsPrices;
    public bool ShowsCustomOptions { get; }
    // Settable so a page can say why it is empty; takes effect on the next list update.
    public string NoPackagesText { get; set; }
    public readonly string NoMatchesText;
    public readonly string SearchBoxPlaceholder;
    private readonly string _noPackagesSubtitleBase;
    private readonly string _stillLoadingSubtitle;
    private readonly bool _showLastCheckedTime;
    private readonly bool _showPackageIllustrations;
    private DateTime _lastLoadTime = DateTime.Now;

    protected AbstractPackageLoader Loader;
    private readonly OperationType _pageRole;
    private readonly bool _supportsRemoteHosts;
    private bool _suppressHostPicker;

    // ─── Observable properties ────────────────────────────────────────────────
    [ObservableProperty] private string _pageTitle = "";
    [ObservableProperty] private string _pageIconPath = "";
    [ObservableProperty] private string _subtitle = "";

    // A page opened from another one (the Catalog Editor from the Software Catalog) links back to it above its title.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasParentPage))]
    [NotifyPropertyChangedFor(nameof(ParentPageLinkName))]
    private string _parentPageTitle = "";

    public bool HasParentPage => ParentPageTitle.Length > 0;
    public string ParentPageLinkName => CoreTools.Translate("Back to {0}", ParentPageTitle);
    public Action? ParentPageRequested { get; set; }

    [RelayCommand]
    private void GoToParentPage() => ParentPageRequested?.Invoke();

    // Shown after the subtitle in a secondary tone: when the list was last checked, then the page suffix.
    [ObservableProperty] private string _subtitleDetail = "";

    // The whole subtitle as one sentence, for screen readers.
    [ObservableProperty] private string _subtitleAccessibleText = "";

    /// <summary>The subtitle cut around its numbers, so the page can draw them stronger than the words.</summary>
    [ObservableProperty] private IReadOnlyList<SubtitleSegment> _subtitleSegments = [];

    // The sentence is formatted with the real integers, so ICU plural selectors keep working (ru, lt, et, sq);
    // the numbers are then found in the formatted text, wherever the translation placed them.
    private void SetSubtitle(string text, params int[] values)
    {
        var segments = new List<SubtitleSegment>();
        if (values.Length > 0)
        {
            string alternatives = string.Join('|', values
                .Select(v => v.ToString(CultureInfo.CurrentCulture))
                .Distinct()
                .OrderByDescending(v => v.Length)
                .Select(System.Text.RegularExpressions.Regex.Escape));
            int last = 0;
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(text, $@"(?<!\d)(?:{alternatives})(?!\d)"))
            {
                if (match.Index > last) segments.Add(new SubtitleSegment(text[last..match.Index], false));
                segments.Add(new SubtitleSegment(match.Value, true));
                last = match.Index + match.Length;
            }
            if (last < text.Length) segments.Add(new SubtitleSegment(text[last..], false));
        }
        else
        {
            segments.Add(new SubtitleSegment(text, false));
        }

        SubtitleSegments = segments;
        Subtitle = text;
    }
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _backgroundTextVisible;
    [ObservableProperty] private bool _loadingImageVisible;
    private static readonly Lazy<Bitmap?> _loadingImage =
        new(() => BitmapLoader.TryLoadAsset("avares://UniGetUI/Assets/Images/launcher.png"));
    public Bitmap? LoadingImage => _loadingImage.Value;
    [ObservableProperty] private Bitmap? _noPackagesImage;
    [ObservableProperty] private bool _noPackagesImageVisible;
    [ObservableProperty] private bool _noManagerReadyVisible;
    [ObservableProperty] private string _backgroundText = "";
    [ObservableProperty] private bool _sourcesPlaceholderVisible = true;
    [ObservableProperty] private bool _sourcesTreeVisible;
    [ObservableProperty] private bool _megaQueryVisible;
    [ObservableProperty] private string _megaQueryText = "";
    [ObservableProperty] private string _globalQueryText = "";
    [ObservableProperty] private bool _newVersionHeaderVisible;
    [ObservableProperty] private bool _nameColumnVisible;
    [ObservableProperty] private bool _idColumnVisible;
    [ObservableProperty] private bool _versionColumnVisible;
    [ObservableProperty] private bool _sourceColumnVisible;
    [ObservableProperty] private bool _installerHostColumnVisible;
    [ObservableProperty] private bool _downloadSizeColumnVisible;
    [ObservableProperty] private bool _releaseDateColumnVisible;
    [ObservableProperty] private bool _priceColumnVisible;
    [ObservableProperty] private bool _columnsFitToWindow;
    [ObservableProperty] private bool _reloadButtonVisible;
    [ObservableProperty] private string _reloadButtonTooltip = "";
    [ObservableProperty] private bool _isFilterPaneOpen;
    [ObservableProperty] private PackageViewMode _viewMode;
    [ObservableProperty] private int _sortFieldIndex;
    [ObservableProperty] private bool _sortAscending = true;
    [ObservableProperty] private bool _instantSearch = true;
    [ObservableProperty] private bool _upperLowerCase;
    [ObservableProperty] private bool _ignoreSpecialChars = true;
    [ObservableProperty] private SearchMode _searchMode = SearchMode.Both;
    [ObservableProperty] private bool? _allPackagesChecked;
    [ObservableProperty] private string _nameHeaderText = "";
    [ObservableProperty] private string _idHeaderText = "";
    [ObservableProperty] private string _versionHeaderText = "";
    [ObservableProperty] private string _newVersionHeaderText = "";
    [ObservableProperty] private string _sourceHeaderText = "";
    [ObservableProperty] private string _installerHostHeaderText = "";
    [ObservableProperty] private string _downloadSizeHeaderText = "";
    [ObservableProperty] private string _releaseDateHeaderText = "";
    [ObservableProperty] private string _priceHeaderText = "";
    [ObservableProperty] private bool _hostPickerVisible;
    [ObservableProperty] private RemoteHostPickerItem? _selectedHostItem;
    [ObservableProperty] private bool _remoteBannerVisible;
    [ObservableProperty] private string _remoteBannerText = "";
    [ObservableProperty] private bool _remoteBannerIsError;
    [ObservableProperty] private bool _isMainActionEnabled = true;
    [ObservableProperty] private bool _isRemoteHostSelected;

    // ─── Collections ──────────────────────────────────────────────────────────
    public ObservablePackageCollection FilteredPackages { get; } = new();
    public AvaloniaList<SourceTreeNode> SourceNodes { get; } = new();
    public List<ToolbarEntry> ToolbarEntries { get; } = new();
    public ObservableCollection<RemoteHostPickerItem> HostPickerItems { get; } = [];

    // Labels of toolbar buttons that can be hidden to collapse the menu bar to icon-only
    // on narrow windows (buttons created with showLabel: false are never tracked here).
    private readonly List<TextBlock> _collapsibleToolbarLabels = new();
    private bool _toolbarLabelsCollapsed;

    // ─── Internal state ───────────────────────────────────────────────────────
    private string _searchQuery = "";
    public string QueryBackup { get; set; } = "";

    private readonly ObservableCollection<PackageWrapper> _wrappedPackages = new();
    private CancellationTokenSource? _iconPreloadCts;
    private CancellationTokenSource? _rowValuePreloadCts;
    protected List<IPackageManager> UsedManagers = [];
    protected ConcurrentDictionary<IPackageManager, List<IManagerSource>> UsedSourcesForManager = new();
    protected ConcurrentDictionary<IPackageManager, SourceTreeNode> RootNodeForManager = new();
    protected ConcurrentDictionary<IManagerSource, SourceTreeNode> NodesForSources = new();
    private readonly SourceTreeNode _localPackagesNode = new() { PackageName = "local" };
    private bool _isSynchronizingSourceSelection;

    // Discover keeps source selections across searches, including empty-query searches.
    private bool _browsing;
    private readonly Dictionary<string, bool> _rememberedSourceSelection = new(StringComparer.Ordinal);
    private CancellationTokenSource? _remoteLoadCts;
    private RemoteHostSession? _subscribedRemoteSession;

    // ─── Events (replace abstract methods) ───────────────────────────────────
    public event Action<ReloadReason>? PackagesLoaded;
    public event Action<bool>? LocalPackagesLoaded;
    public event Action? PackageCountUpdated;
    public event Action? FocusListRequested;

    // ─── Events: view-side dialog/navigation requests ─────────────────────────
    /// <summary>Fired when the ViewModel wants to navigate to the Help page.</summary>
    public event Action? HelpRequested;
    /// <summary>Fired when the ViewModel wants to show the Manage-Ignored-Updates dialog.</summary>
    public event Action? ManageIgnoredRequested;
    public event Action? ManageAutoUpdatesRequested;

    // ─── Constructor ─────────────────────────────────────────────────────────
    public PackagesPageViewModel(PackagesPageData data)
    {
        PageName = data.PageName;
        PageTitle = data.PageTitle;
        PageIconPath = $"avares://UniGetUI/Assets/Symbols/{data.IconName}.svg";
        DisableFilterOnQueryChange = data.DisableFilterOnQueryChange;
        MegaQueryBoxEnabled = data.MegaQueryBlockEnabled;
        DisableReload = data.DisableReload;
        LoadsOnStart = !data.DisableAutomaticPackageLoadOnStart;
        _showLastCheckedTime = data.ShowLastLoadTime;
        _showPackageIllustrations = !Settings.Get(Settings.K.DisablePackageIllustrations);
        NoPackagesText = data.NoPackages_BackgroundText;
        NoMatchesText = data.NoMatches_BackgroundText;
        if (_showPackageIllustrations && !string.IsNullOrEmpty(data.NoPackages_ImagePath))
        {
            NoPackagesImage = BitmapLoader.TryLoadAsset(data.NoPackages_ImagePath);
        }
        _noPackagesSubtitleBase = data.NoPackages_SubtitleText_Base;
        _stillLoadingSubtitle = data.MainSubtitle_StillLoading;
        SimilarSearchEnabled = !data.DisableSuggestedResultsRadio;
        RoleIsUpdateLike = data.PageRole == OperationType.Update;
        OptionalColumnsAvailable = data.PageRole != OperationType.Uninstall;
        _showsPrices = data.ShowsPrices;
        ShowsCustomOptions = data.ShowsCustomOptions;
        if (ShowsCustomOptions)
            InstallOptionsFactory.OptionsSaved += InstallOptions_Saved;
        LoadColumnLayout();
        ColumnLayoutChanged += LoadColumnLayout;
        _pageRole = data.PageRole;
        _supportsRemoteHosts = data.SupportsRemoteHosts;
        ReloadButtonVisible = !DisableReload;
        SearchBoxPlaceholder = CoreTools.Translate("Search for packages");

        AllPackagesChecked = data.PackagesAreCheckedByDefault;
        FilteredPackages.SelectionStateChanged += (_, _) =>
        {
            if (_suppressSelectionRecompute) return;
            AllPackagesChecked = FilteredPackages.GetSelectionState();
        };

        Loader = data.Loader;
        Loader.StartedLoading += Loader_StartedLoading;
        Loader.FinishedLoading += Loader_FinishedLoading;
        Loader.PackagesChanged += Loader_PackagesChanged;

        _wrappedPackages.CollectionChanged += (_, _) => { /* invalidate query cache if needed */ };

        InstantSearch = !Settings.GetDictionaryItem<string, bool>(Settings.K.DisableInstantSearch, PageName);

        var savedMode = Settings.GetDictionaryItem<string, int>(Settings.K.PackageListViewMode, PageName);
        ViewMode = Enum.IsDefined(typeof(PackageViewMode), savedMode)
            ? (PackageViewMode)savedMode
            : PackageViewMode.List;

        // Restore per-page filter pane open/closed state (default: open).
        // Use backing field to avoid writing to settings during construction.
        _isFilterPaneOpen = !Settings.GetDictionaryItem<string, bool>(Settings.K.HideToggleFilters, PageName);

        // Restore per-page sort preferences (default: Name, ascending).
        int savedSortField = Settings.GetDictionaryItem<string, int>(Settings.K.PackageListSortFieldIndex, PageName);
        if (savedSortField is < 0 or > 8
            || (savedSortField is 3 && !RoleIsUpdateLike)
            || (savedSortField is 5 && !DownloadSizeColumnVisible)
            || (savedSortField is 6 && !ReleaseDateColumnVisible)
            || (savedSortField is 7 && !InstallerHostColumnVisible)
            || (savedSortField is 8 && !PriceColumnVisible))
            savedSortField = 0;
        SortFieldIndex = savedSortField;
        SortAscending = !Settings.GetDictionaryItem<string, bool>(Settings.K.PackageListSortDescending, PageName);

        _localPackagesNode.PackageName = CoreTools.Translate("Local");

        if (Loader.IsLoading)
            Loader_StartedLoading(this, EventArgs.Empty);
        else
        {
            Loader_FinishedLoading(this, PackageLoadFinishedEventArgs.For(Loader.LoadIsListingOnly));
            FilterPackages();
        }
        Loader_PackagesChanged(this, new(false, [], []));

        UpdateHeaderTexts();

        if (_supportsRemoteHosts)
        {
            RefreshHostPicker();
            RemoteHostService.Instance.HostsChanged += (_, _) =>
                Dispatcher.UIThread.Post(RefreshHostPicker);
            RemoteHostService.Instance.SelectedHostChanged += (_, _) =>
                Dispatcher.UIThread.Post(OnSelectedHostChanged);
        }

        if (MegaQueryBoxEnabled)
        {
            MegaQueryVisible = true;
            BackgroundTextVisible = false;
        }

        // Toolbar is generated by the View after construction (see AbstractPackagesPage ctor)
    }

    public Button AddToolbarButton(string svgName, string label, Action onClick, bool showLabel = true)
    {
        var icon = new SvgIcon
        {
            Path = $"avares://UniGetUI/Assets/Symbols/{svgName}.svg",
            Width = 20,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(icon);
        if (showLabel)
        {
            var labelBlock = new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = !_toolbarLabelsCollapsed,
            };
            content.Children.Add(labelBlock);
            _collapsibleToolbarLabels.Add(labelBlock);
        }

        var btn = new Button
        {
            Height = 40,
            Padding = new Thickness(10, 4),
            CornerRadius = new CornerRadius(4),
            Content = content,
        };
        ToolTip.SetTip(btn, label);
        AutomationProperties.SetName(btn, label);
        btn.Click += (_, _) => onClick();
        ToolbarEntries.Add(new ToolbarEntry(btn, svgName, label, onClick));
        return btn;
    }

    public void AddToolbarEntry(ToolbarEntry entry, int index = -1)
    {
        if (index < 0 || index > ToolbarEntries.Count) ToolbarEntries.Add(entry);
        else ToolbarEntries.Insert(index, entry);
    }

    public void RegisterCollapsibleToolbarLabel(TextBlock label)
    {
        label.IsVisible = !_toolbarLabelsCollapsed;
        _collapsibleToolbarLabels.Add(label);
    }

    /// <summary>
    /// Collapses the menu bar to icon-only (or restores labels) on narrow windows,
    /// mirroring the WinUI CommandBar's DefaultLabelPosition behavior.
    /// </summary>
    public void SetToolbarLabelsCollapsed(bool collapsed)
    {
        if (_toolbarLabelsCollapsed == collapsed) return;
        _toolbarLabelsCollapsed = collapsed;
        foreach (var label in _collapsibleToolbarLabels)
            label.IsVisible = !collapsed;
    }

    /// <summary>Adds a thin vertical separator to the toolbar.</summary>
    /// <param name="subgroup">Separates closely related actions; the macOS glass toolbar omits it so
    /// they share one capsule.</param>
    public void AddToolbarSeparator(int index = -1, bool subgroup = false)
    {
        if (subgroup && MacGlassWindowHelper.IsGlassEnabled())
            return;

        object? borderResource = null;
        Application.Current?.Resources.TryGetResource(
            "AppBorderBrush",
            Application.Current?.ActualThemeVariant,
            out borderResource);

        var sep = new Separator
        {
            Width = 1,
            Height = 32,
            Margin = new Thickness(4, 4),
            Background = borderResource as IBrush
                         ?? new SolidColorBrush(Color.FromArgb(80, 128, 128, 128)),
        };
        AutomationProperties.SetAccessibilityView(sep, AccessibilityView.Raw);
        AddToolbarEntry(new ToolbarEntry(sep, "", "", null), index);
    }

    public async Task ShowInfoDialog(Window owner, string title, string message)
    {
        object? bgResource = null;
        Application.Current?.Resources.TryGetResource("AppWindowBackground", Application.Current.ActualThemeVariant, out bgResource);
        var dialog = new UniGetUI.Avalonia.Views.DialogPages.ImmersiveDialog
        {
            MaxWidth = 460,
            MaxHeight = 180,
            Title = title,
            Background = bgResource as IBrush,
        };

        var okBtn = new Button
        {
            Content = CoreTools.Translate("OK"),
            MinWidth = 80,
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        okBtn.Classes.Add("accent");
        okBtn.Click += (_, _) => dialog.Close();

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12,
        };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
        };
        var msgBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
        };
        Grid.SetRow(titleBlock, 0);
        Grid.SetRow(msgBlock, 1);
        Grid.SetRow(okBtn, 2);
        root.Children.Add(titleBlock);
        root.Children.Add(msgBlock);
        root.Children.Add(okBtn);
        dialog.Content = root;

        await dialog.ShowDialog(owner);
    }

    // The installed loader keeps scope-distinct installations apart, so its rows must be matched the same way.
    private long RowIdentity(IPackage package) =>
        Loader is InstalledPackagesLoader ? package.GetInstalledIdentityHash() : package.GetVersionedHash();

    // ─── Loader events ────────────────────────────────────────────────────────
    private void Loader_PackagesChanged(object? sender, PackagesChangedEvent e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Loader_PackagesChanged(sender, e));
            return;
        }

        if (IsRemoteHostSelected)
            return;

        if (e.ProceduralChange)
        {
            var added = new List<PackageWrapper>();
            foreach (var pkg in e.AddedPackages)
            {
                if (_wrappedPackages.Any(w => RowIdentity(w.Package) == RowIdentity(pkg))) continue;
                var wrapper = new PackageWrapper(pkg, this);
                _wrappedPackages.Add(wrapper);
                added.Add(wrapper);
                AddPackageToSourcesList(pkg);
            }
            var toRemove = _wrappedPackages
                .Where(w => e.RemovedPackages.Any(r => RowIdentity(r) == RowIdentity(w.Package)))
                .ToList();
            foreach (var wrapper in toRemove) { wrapper.Dispose(); _wrappedPackages.Remove(wrapper); }

            var filter = BuildPackageFilter(out string query);
            FilteredPackages.ApplyChanges(toRemove, added.Where(filter));
            UpdateFilteredState(query);
            RefreshCustomOptions(added);
        }
        else
        {
            foreach (var w in _wrappedPackages) w.Dispose();
            _wrappedPackages.Clear();
            ClearSourcesList();
            foreach (var pkg in Loader.Packages)
            {
                _wrappedPackages.Add(new PackageWrapper(pkg, this));
                AddPackageToSourcesList(pkg);
            }
            FilterPackages();
            RefreshCustomOptions(_wrappedPackages);
        }

        // A finished load starts its own preload; this covers changes outside one, such as bundle additions
        if (!Loader.IsLoading) StartRowValuePreload();
    }

    private int _customOptionsRefreshQueued;

    private void InstallOptions_Saved(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _customOptionsRefreshQueued, 1) == 1) return;
        _ = RefreshAllCustomOptionsAfterSavesAsync();
    }

    private async Task RefreshAllCustomOptionsAfterSavesAsync()
    {
        await Task.Delay(CustomOptionsSaveCoalescingDelay);
        Volatile.Write(ref _customOptionsRefreshQueued, 0);
        Dispatcher.UIThread.Post(() => RefreshCustomOptions(_wrappedPackages));
    }

    private static readonly TimeSpan CustomOptionsSaveCoalescingDelay = TimeSpan.FromMilliseconds(300);

    internal void RefreshCustomOptions(IEnumerable<PackageWrapper> rows)
    {
        if (!ShowsCustomOptions) return;
        var batch = rows.Select(row => (Row: row, Request: row.BeginCustomOptionsRead())).ToArray();
        if (batch.Length == 0) return;
        _ = Task.Run(() =>
        {
            var values = batch.Select(item => item.Row.ReadHasCustomOptions()).ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                for (int i = 0; i < batch.Length; i++)
                    batch[i].Row.ApplyCustomOptions(batch[i].Request, values[i]);
            });
        });
    }

    /// <summary>
    /// Whether the load <see cref="PackagesLoaded"/> last reported was a listing-only one (a remote
    /// rescan), captured when it finished so a load started since cannot change the answer.
    /// </summary>
    public bool LastLoadWasListingOnly { get; private set; }

    private void Loader_FinishedLoading(object? sender, PackageLoadFinishedEventArgs e) =>
        OnLoaderFinished(e.ListingOnly);

    private void OnLoaderFinished(bool listingOnly)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnLoaderFinished(listingOnly));
            return;
        }
        LastLoadWasListingOnly = listingOnly;
        LocalPackagesLoaded?.Invoke(listingOnly);
        if (IsRemoteHostSelected)
            return;
        IsLoading = Loader.IsLoading;
        _lastLoadTime = DateTime.Now;
        // Also called from the constructor before any load has run: only a finished load counts
        _lastLoadHadNoManagerReady = Loader.IsLoaded && !Loader.AnyManagerReady;
        ReloadButtonTooltip = CoreTools.Translate("Last checked: {0}", _lastLoadTime.ToString(CultureInfo.CurrentCulture));
        FilterPackages();
        _iconPreloadCts?.Cancel();
        _iconPreloadCts?.Dispose();
        _iconPreloadCts = new CancellationTokenSource();
        _ = PreloadPackageIconsAsync(
            FilteredPackages.Take(MaximumPreloadedIcons).ToArray(),
            _iconPreloadCts.Token);
        StartRowValuePreload();
        PackagesLoaded?.Invoke(ReloadReason.External);
    }

    // Sorting by a lazily loaded column needs every row's value, filtered out or not, not just the visible ones
    private void StartRowValuePreload()
    {
        ObservablePackageCollection.Sorter sorter = FilteredPackages.CurrentSorter;
        Func<PackageWrapper, Task>? load = sorter switch
        {
            ObservablePackageCollection.Sorter.DownloadSize when DownloadSizeColumnVisible
                => wrapper => wrapper.EnsureDownloadSizeLoadedAsync(),
            ObservablePackageCollection.Sorter.ReleaseDate when ReleaseDateColumnVisible
                => wrapper => wrapper.EnsureReleaseDateLoadedAsync(),
            ObservablePackageCollection.Sorter.InstallerHost when InstallerHostColumnVisible
                => wrapper => wrapper.EnsureInstallerHostLoadedAsync(),
            _ => null,
        };
        if (load is null) return;

        _rowValuePreloadCts?.Cancel();
        _rowValuePreloadCts?.Dispose();
        _rowValuePreloadCts = new CancellationTokenSource();
        _ = PreloadRowValuesAsync(
            _wrappedPackages.ToArray(),
            load,
            sorter,
            _rowValuePreloadCts.Token);
    }

    private async Task PreloadRowValuesAsync(
        PackageWrapper[] wrappers,
        Func<PackageWrapper, Task> load,
        ObservablePackageCollection.Sorter sorter,
        CancellationToken cancellationToken)
    {
        if (wrappers.Length == 0) return;

        try
        {
            const int batchSize = 4;
            for (int start = 0; start < wrappers.Length; start += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(batchSize, wrappers.Length - start);
                var tasks = new Task[count];
                for (int index = 0; index < count; index++)
                    tasks[index] = load(wrappers[start + index]);

                await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return; }

        if (cancellationToken.IsCancellationRequested) return;
        if (FilteredPackages.CurrentSorter != sorter) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested) FilterPackages();
        });
    }

    private static async Task PreloadPackageIconsAsync(
        PackageWrapper[] wrappers,
        CancellationToken cancellationToken)
    {
        try
        {
            // Leave half the global icon-loader slots free for rows that become visible immediately.
            const int batchSize = 4;
            for (int start = 0; start < wrappers.Length; start += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(batchSize, wrappers.Length - start);
                var tasks = new Task[count];
                for (int index = 0; index < count; index++)
                    tasks[index] = wrappers[start + index].EnsureIconLoadedAsync();

                await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Loader_StartedLoading(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Loader_StartedLoading(sender, e));
            return;
        }
        if (IsRemoteHostSelected)
            return;
        IsLoading = true;
        _iconPreloadCts?.Cancel();
        _rowValuePreloadCts?.Cancel();
        UpdateSubtitle();
    }

    // ─── Search & filter ──────────────────────────────────────────────────────
    partial void OnGlobalQueryTextChanged(string value)
    {
        _searchQuery = value;
        if (MegaQueryBoxEnabled)
        {
            if (string.IsNullOrEmpty(value))
            {
                MegaQueryText = "";
                MegaQueryVisible = true;
                _browsing = false;
                if (Loader is DiscoverablePackagesLoader discoverLoader)
                    discoverLoader.ResetSearch();
                else
                    Loader?.ClearPackages(emitFinishSignal: false);
            }
            else
            {
                MegaQueryText = value;
                MegaQueryVisible = false;
            }
            return;
        }
        if (!DisableFilterOnQueryChange && InstantSearch)
            FilterPackages();
    }

    public void ClearSearchQuery()
    {
        QueryBackup = "";
        if (string.IsNullOrEmpty(GlobalQueryText)) return;
        GlobalQueryText = "";
        if (!MegaQueryBoxEnabled) FilterPackages();
    }

    [RelayCommand]
    public void SubmitSearch()
    {
        string query = MegaQueryText.Trim();

        // Empty queries browse the selected managers that support them.
        bool browse = Loader is DiscoverablePackagesLoader && query.Length == 0;

        _browsing = browse;
        _searchQuery = GlobalQueryText = query;
        MegaQueryVisible = false;

        if (Loader is DiscoverablePackagesLoader discoverLoader)
        {
            if (IsRemoteHostSelected)
            {
                _ = LoadPackages(ReloadReason.Manual);
                return;
            }
            Loader.ClearPackages(emitFinishSignal: false);
            _ = discoverLoader.ReloadPackages(query);
        }
        else
        {
            FilterPackages();
        }
    }

    public event Action? FilteredPackagesRebuilding;
    public event Action? FilteredPackagesRebuilt;

    public void FilterPackages()
    {
        var filter = BuildPackageFilter(out string query);
        var results = FilteredPackages.ApplyToList(_wrappedPackages.Where(filter)).ToList();

        FilteredPackagesRebuilding?.Invoke();
        FilteredPackages.Clear();
        foreach (var w in results) FilteredPackages.Add(w);
        FilteredPackagesRebuilt?.Invoke();

        UpdateFilteredState(query);
    }

    private Func<PackageWrapper, bool> BuildPackageFilter(out string query)
    {
        var filters = new List<Func<string, string>>();
        if (!UpperLowerCase) filters.Add(FilterHelpers.NormalizeCase);
        if (IgnoreSpecialChars) filters.Add(FilterHelpers.NormalizeSpecialCharacters);

        string normalizedQuery = _searchQuery;
        foreach (var f in filters) normalizedQuery = f(normalizedQuery);
        query = normalizedQuery;

        Func<IPackage, bool> matchFunc = normalizedQuery.Length == 0 ? _ => true : SearchMode switch
        {
            SearchMode.Name => pkg => FilterHelpers.NameContains(pkg, normalizedQuery, filters),
            SearchMode.Id => pkg => FilterHelpers.IdContains(pkg, normalizedQuery, filters),
            SearchMode.Exact => pkg => FilterHelpers.NameOrIdExactMatch(pkg, normalizedQuery, filters),
            SearchMode.Similar => _ => true,
            _ => pkg => FilterHelpers.NameOrIdContains(pkg, normalizedQuery, filters),
        };

        var (visibleSources, visibleManagers) = GetSelectedSourceFilters();
        Func<IPackage, bool> sourceFilter = SourceNodes.Count == 0
            ? _ => true   // sources not yet loaded — show everything
            : visibleSources.Count == 0 && visibleManagers.Count == 0
                ? _ => false  // sources loaded but none selected — show nothing
                : pkg =>
                    visibleSources.Contains(pkg.Source)
                    || (
                        !pkg.Manager.Capabilities.SupportsCustomSources
                        && visibleManagers.Contains(pkg.Manager)
                    );

        return w => matchFunc(w.Package) && sourceFilter(w.Package);
    }

    private void UpdateFilteredState(string query)
    {
        UpdateSubtitle();
        PackageCountUpdated?.Invoke();

        bool loadingOrPending = IsLoading
            || (!IsRemoteHostSelected && (Loader.IsLoading || (LoadsOnStart && Loader.HasPendingInitialLoad)));

        if (loadingOrPending && FilteredPackages.Count == 0)
        {
            BackgroundText = _stillLoadingSubtitle;
            BackgroundTextVisible = true;
            LoadingImageVisible = _showPackageIllustrations && LoadingImage is not null;
            NoPackagesImageVisible = false;
            NoManagerReadyVisible = false;
        }
        else if (FilteredPackages.Count == 0)
        {
            bool noQuery = string.IsNullOrWhiteSpace(query) && !_browsing;
            bool noManagerReady = noQuery && IsWithoutReadyManager;
            BackgroundText = noManagerReady
                ? CoreTools.Translate("No package managers are available")
                : noQuery ? NoPackagesText : NoMatchesText;
            BackgroundTextVisible = !MegaQueryBoxEnabled || !noQuery || !MegaQueryVisible;
            LoadingImageVisible = false;
            NoPackagesImageVisible = noQuery && !noManagerReady && BackgroundTextVisible && NoPackagesImage is not null;
            NoManagerReadyVisible = noManagerReady && BackgroundTextVisible;
        }
        else
        {
            BackgroundTextVisible = false;
            LoadingImageVisible = false;
            NoPackagesImageVisible = false;
            NoManagerReadyVisible = false;
        }
    }

    // ─── Package loading ──────────────────────────────────────────────────────
    public async Task LoadPackages(ReloadReason reason = ReloadReason.External)
    {
        if (_supportsRemoteHosts && RemoteHostService.Instance.SelectedHost is { } host)
        {
            await LoadRemotePackagesAsync(host);
            return;
        }

        CancelInFlightRemoteLoad();
        DetachRemoteSessionSubscription();
        IsRemoteHostSelected = false;
        IsMainActionEnabled = true;
        RemoteBannerVisible = false;

        if (!Loader.IsLoading && (!Loader.IsLoaded
            || reason is ReloadReason.External or ReloadReason.Manual or ReloadReason.Automated))
        {
            await Loader.ReloadPackages();
        }
        else
        {
            Loader_PackagesChanged(this, new(false, [], []));
        }
    }

    private void CancelInFlightRemoteLoad()
    {
        _remoteLoadCts?.Cancel();
        _remoteLoadCts?.Dispose();
        _remoteLoadCts = null;
    }

    private void AttachRemoteSessionSubscription(RemoteHostSession session)
    {
        if (ReferenceEquals(_subscribedRemoteSession, session))
            return;
        DetachRemoteSessionSubscription();
        _subscribedRemoteSession = session;
        session.SessionUpdated += OnRemoteSessionUpdated;
    }

    private void DetachRemoteSessionSubscription()
    {
        if (_subscribedRemoteSession is null)
            return;
        _subscribedRemoteSession.SessionUpdated -= OnRemoteSessionUpdated;
        _subscribedRemoteSession = null;
    }

    private void OnRemoteSessionUpdated(object? sender, EventArgs e)
    {
        if (sender is not RemoteHostSession session)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_subscribedRemoteSession, session)
                || !RemoteHostService.Instance.IsCurrentSession(session)
                || RemoteHostService.Instance.SelectedHost?.Id != session.Host.Id)
            {
                return;
            }
            if (MegaQueryBoxEnabled)
                return;
            ApplyRemotePackages(RoleIsUpdateLike ? session.Updates : session.Installed);
            ApplyRemoteSessionState(session);
        });
    }

    private async Task LoadRemotePackagesAsync(RemoteHost host)
    {
        CancelInFlightRemoteLoad();
        var cts = new CancellationTokenSource();
        _remoteLoadCts = cts;
        CancellationToken ct = cts.Token;

        IsRemoteHostSelected = true;
        IsMainActionEnabled = _pageRole is not OperationType.Install;
        RemoteBannerVisible = false;
        ApplyRemotePackages([]);
        IsLoading = true;
        UpdateSubtitle();

        RemoteHostSession session = RemoteHostService.Instance.GetSession(host);
        AttachRemoteSessionSubscription(session);
        try
        {
            if (MegaQueryBoxEnabled)
            {
                string query = string.IsNullOrWhiteSpace(_searchQuery) ? MegaQueryText.Trim() : _searchQuery;
                if (string.IsNullOrWhiteSpace(query))
                {
                    MegaQueryVisible = true;
                    ApplyRemotePackages([]);
                    ShowRemoteBanner(
                        CoreTools.Translate("Search requires UniGetUI on this host. Installing packages from Discover is not supported yet."),
                        isError: false
                    );
                    return;
                }

                MegaQueryVisible = false;
                await session.SearchAsync(query, ct);
                if (ct.IsCancellationRequested || RemoteHostService.Instance.SelectedHost?.Id != host.Id)
                    return;
                ApplyRemotePackages(session.Discover);
            }
            else
            {
                await session.RefreshAsync(ct);
                if (ct.IsCancellationRequested || RemoteHostService.Instance.SelectedHost?.Id != host.Id)
                    return;
                ApplyRemotePackages(RoleIsUpdateLike ? session.Updates : session.Installed);
            }

            if (ct.IsCancellationRequested || RemoteHostService.Instance.SelectedHost?.Id != host.Id)
                return;

            ApplyRemoteSessionState(session);
            _lastLoadTime = DateTime.Now;
            ReloadButtonTooltip = CoreTools.Translate("Last checked: {0}", _lastLoadTime.ToString(CultureInfo.CurrentCulture));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || RemoteHostService.Instance.SelectedHost?.Id != host.Id)
                return;
            ApplyRemotePackages([]);
            ShowRemoteBanner(ex.Message, isError: true);
        }
        finally
        {
            if (!ct.IsCancellationRequested && RemoteHostService.Instance.SelectedHost?.Id == host.Id)
            {
                IsLoading = false;
                FilterPackages();
            }
        }
    }

    private void ApplyRemoteSessionState(RemoteHostSession session)
    {
        if (!string.IsNullOrEmpty(session.Error))
        {
            ShowRemoteBanner(session.Error, isError: true);
            return;
        }

        if (session.CanElevate == false)
        {
            string banner = session.Host.Kind == RemoteHostKind.Wsl
                ? CoreTools.Translate("This WSL distro could not run privileged actions. System packages are visible but read-only.")
                : CoreTools.Translate("This host cannot elevate without a password. System packages are visible but read-only until passwordless sudo or an elevated SSH session is available.");
            ShowRemoteBanner(banner, isError: false);
            return;
        }

        RemoteBannerVisible = false;
    }

    private void ShowRemoteBanner(string message, bool isError)
    {
        RemoteBannerText = message;
        RemoteBannerIsError = isError;
        RemoteBannerVisible = true;
    }

    private void ApplyRemotePackages(IReadOnlyList<IPackage> packages)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyRemotePackages(packages));
            return;
        }

        foreach (PackageWrapper wrapper in _wrappedPackages)
            wrapper.Dispose();
        _wrappedPackages.Clear();
        ClearSourcesList();
        foreach (IPackage pkg in packages)
        {
            _wrappedPackages.Add(new PackageWrapper(pkg, this));
            AddPackageToSourcesList(pkg);
        }
        FilterPackages();
    }

    private void RefreshHostPicker()
    {
        _suppressHostPicker = true;
        try
        {
            HostPickerItems.Clear();
            foreach (RemoteHostPickerItem item in RemoteHostService.Instance.GetPickerItems(CoreTools.Translate("This PC")))
                HostPickerItems.Add(item);

            HostPickerVisible = HostPickerItems.Count > 1;
            Guid? selectedId = RemoteHostService.Instance.SelectedHost?.Id;
            SelectedHostItem = HostPickerItems.FirstOrDefault(item => item.HostId == selectedId)
                ?? HostPickerItems.FirstOrDefault();
            IsRemoteHostSelected = selectedId is not null;
            IsMainActionEnabled = !IsRemoteHostSelected || _pageRole is not OperationType.Install;
            if (!IsRemoteHostSelected)
                RemoteBannerVisible = false;
        }
        finally
        {
            _suppressHostPicker = false;
        }
    }

    private void OnSelectedHostChanged()
    {
        RefreshHostPicker();
        if (RemoteHostService.Instance.SelectedHost is null)
        {
            CancelInFlightRemoteLoad();
            DetachRemoteSessionSubscription();
            IsLoading = Loader.IsLoading;
            if (!Loader.IsLoading && !Loader.IsLoaded)
                _ = LoadPackages(ReloadReason.External);
            else
                Loader_PackagesChanged(this, new(false, [], []));
            return;
        }

        _ = LoadPackages(ReloadReason.External);
    }

    partial void OnSelectedHostItemChanged(RemoteHostPickerItem? value)
    {
        if (_suppressHostPicker)
            return;
        RemoteHostService.Instance.SelectHost(value?.HostId);
    }

    // ─── Sorting ──────────────────────────────────────────────────────────────
    public string SortFieldName => CoreTools.Translate(SortFieldIndex switch
    {
        1 => "Id",
        2 => "Version",
        3 => "New version",
        4 => "Source",
        5 => "Download size",
        6 => "Release date",
        7 => "Installer host",
        8 => "Price",
        _ => "Name",
    });

    public static ObservablePackageCollection.Sorter SorterForIndex(int index) => index switch
    {
        1 => ObservablePackageCollection.Sorter.Id,
        2 => ObservablePackageCollection.Sorter.Version,
        3 => ObservablePackageCollection.Sorter.NewVersion,
        4 => ObservablePackageCollection.Sorter.Source,
        5 => ObservablePackageCollection.Sorter.DownloadSize,
        6 => ObservablePackageCollection.Sorter.ReleaseDate,
        7 => ObservablePackageCollection.Sorter.InstallerHost,
        8 => ObservablePackageCollection.Sorter.Price,
        _ => ObservablePackageCollection.Sorter.Name,
    };

    public static int? SortIndexForColumn(string? column) => column switch
    {
        NameColumn => 0,
        IdColumn => 1,
        VersionColumn => 2,
        NewVersionColumn => 3,
        SourceColumn => 4,
        DownloadSizeColumn => 5,
        ReleaseDateColumn => 6,
        InstallerHostColumn => 7,
        PriceColumn => 8,
        _ => null,
    };

    public void ToggleSort(int index)
    {
        if (SortFieldIndex == index)
        {
            SortAscending = !SortAscending;
            return;
        }

        SortAscending = true;
        SortFieldIndex = index;
    }

    partial void OnSortFieldIndexChanged(int value)
    {
        FilteredPackages.SortBy(SorterForIndex(value));
        OnPropertyChanged(nameof(SortFieldName));
        FilterPackages();
        StartRowValuePreload();
        Settings.SetDictionaryItem(Settings.K.PackageListSortFieldIndex, PageName, value);
    }

    public const string NameColumn = "Name";
    public const string IdColumn = "Id";
    public const string VersionColumn = "Version";
    public const string NewVersionColumn = "NewVersion";
    public const string SourceColumn = "Source";
    public const string InstallerHostColumn = "InstallerHost";
    public const string DownloadSizeColumn = "DownloadSize";
    public const string ReleaseDateColumn = "ReleaseDate";
    public const string PriceColumn = "Price";

    private static event Action? ColumnLayoutChanged;

    private static bool ColumnHidden(string column)
        => Settings.GetDictionaryItem<string, bool>(Settings.K.HiddenPackageListColumns, column);

    public void LoadColumnLayout()
    {
        NameColumnVisible = !ColumnHidden(NameColumn);
        IdColumnVisible = !ColumnHidden(IdColumn);
        VersionColumnVisible = !ColumnHidden(VersionColumn);
        NewVersionHeaderVisible = RoleIsUpdateLike && !ColumnHidden(NewVersionColumn);
        SourceColumnVisible = !ColumnHidden(SourceColumn);
        InstallerHostColumnVisible = OptionalColumnsAvailable && Settings.Get(Settings.K.ShowInstallerHostColumn);
        DownloadSizeColumnVisible = OptionalColumnsAvailable && Settings.Get(Settings.K.ShowDownloadSizeColumn);
        ReleaseDateColumnVisible = OptionalColumnsAvailable && Settings.Get(Settings.K.ShowReleaseDateColumn);
        PriceColumnVisible = PriceColumnAvailable && Settings.Get(Settings.K.ShowPriceColumn);
        if (!IdColumnVisible && !VersionColumnVisible && !NewVersionHeaderVisible && !SourceColumnVisible
            && !InstallerHostColumnVisible && !DownloadSizeColumnVisible && !ReleaseDateColumnVisible && !PriceColumnVisible)
            NameColumnVisible = true;
        ColumnsFitToWindow = !Settings.Get(Settings.K.DisablePackageListColumnAutoFit);
    }

    public static void SetColumnsFitToWindow(bool fit)
    {
        Settings.Set(Settings.K.DisablePackageListColumnAutoFit, !fit);
        ColumnLayoutChanged?.Invoke();
    }

    public static void SetColumnVisible(string column, bool visible)
    {
        switch (column)
        {
            case InstallerHostColumn:
                Settings.Set(Settings.K.ShowInstallerHostColumn, visible);
                break;
            case DownloadSizeColumn:
                Settings.Set(Settings.K.ShowDownloadSizeColumn, visible);
                break;
            case ReleaseDateColumn:
                Settings.Set(Settings.K.ShowReleaseDateColumn, visible);
                break;
            case PriceColumn:
                Settings.Set(Settings.K.ShowPriceColumn, visible);
                break;
            default:
                if (visible) Settings.RemoveDictionaryKey<string, bool>(Settings.K.HiddenPackageListColumns, column);
                else Settings.SetDictionaryItem(Settings.K.HiddenPackageListColumns, column, true);
                break;
        }
        ColumnLayoutChanged?.Invoke();
    }

    partial void OnDownloadSizeColumnVisibleChanged(bool value)
    {
        if (!value && SortFieldIndex == 5) SortFieldIndex = 0;
    }

    partial void OnReleaseDateColumnVisibleChanged(bool value)
    {
        if (!value && SortFieldIndex == 6) SortFieldIndex = 0;
    }

    partial void OnInstallerHostColumnVisibleChanged(bool value)
    {
        if (!value && SortFieldIndex == 7) SortFieldIndex = 0;
    }

    partial void OnPriceColumnVisibleChanged(bool value)
    {
        if (!value && SortFieldIndex == 8) SortFieldIndex = 0;
    }

    // Discover offers a Price column while at least one enabled manager reports prices.
    public bool PriceColumnAvailable =>
        _showsPrices && PEInterface.Managers.Any(m => m is IPackagePriceProvider && m.IsEnabled());

    /// <summary>
    /// Called when a manager is turned on or off, so open pages offer or drop the columns that
    /// depend on it.
    /// </summary>
    public static void NotifyManagersChanged() => ColumnLayoutChanged?.Invoke();

    partial void OnSortAscendingChanged(bool value)
    {
        FilteredPackages.SetSortDirection(value);
        FilterPackages();
        Settings.SetDictionaryItem(Settings.K.PackageListSortDescending, PageName, !value);
    }

    // ─── Selection ────────────────────────────────────────────────────────────
    partial void OnInstantSearchChanged(bool value)
        => Settings.SetDictionaryItem(Settings.K.DisableInstantSearch, PageName, !value);

    partial void OnUpperLowerCaseChanged(bool value) => FilterPackages();
    partial void OnIgnoreSpecialCharsChanged(bool value) => FilterPackages();
    partial void OnSearchModeChanged(SearchMode value)
    {
        OnPropertyChanged(nameof(SearchMode_Both));
        OnPropertyChanged(nameof(SearchMode_Name));
        OnPropertyChanged(nameof(SearchMode_Id));
        OnPropertyChanged(nameof(SearchMode_Exact));
        OnPropertyChanged(nameof(SearchMode_Similar));
        FilterPackages();
    }

    // One bool property per mode — used for two-way RadioButton bindings.
    // Mutual exclusion is enforced by the ViewModel: setting any one to true
    // changes SearchMode, which notifies all five properties.
    public bool SearchMode_Both { get => SearchMode == SearchMode.Both; set { if (value) SearchMode = SearchMode.Both; } }
    public bool SearchMode_Name { get => SearchMode == SearchMode.Name; set { if (value) SearchMode = SearchMode.Name; } }
    public bool SearchMode_Id { get => SearchMode == SearchMode.Id; set { if (value) SearchMode = SearchMode.Id; } }
    public bool SearchMode_Exact { get => SearchMode == SearchMode.Exact; set { if (value) SearchMode = SearchMode.Exact; } }
    public bool SearchMode_Similar { get => SearchMode == SearchMode.Similar; set { if (value) SearchMode = SearchMode.Similar; } }

    private bool _suppressSelectionRecompute;
    partial void OnAllPackagesCheckedChanged(bool? value)
    {
        _suppressSelectionRecompute = true;
        try
        {
            if (value == true) FilteredPackages.SelectAll();
            else if (value == false) FilteredPackages.ClearSelection();
        }
        finally
        {
            _suppressSelectionRecompute = false;
        }
    }

    // ─── Sources ──────────────────────────────────────────────────────────────
    public void AddPackageToSourcesList(IPackage package) => AddSourceToSourcesList(package.Source, package);

    private void AddSourceToSourcesList(IManagerSource source, IPackage? package = null)
    {
        if (!UsedManagers.Contains(source.Manager))
        {
            UsedManagers.Add(source.Manager);
            var node = new SourceTreeNode
            {
                PackageName = source.Manager.DisplayName,
                PackageID = package?.Id,
                Version = package?.VersionString,
                Source = source.Name,
                SelectionKey = source.Manager.Name,
            };

            if (RememberedSelection(node.SelectionKey) is { } remembered)
            {
                node.IsSelected = remembered;
            }
            else
            {
                var existing = GetAllSourceNodes();
                if (existing.Count == 0 || existing.Count(n => n.IsSelected) >= existing.Count / 2)
                    node.IsSelected = true;
            }

            AddRootSourceNode(node);
            RootNodeForManager.TryAdd(source.Manager, node);
            UsedSourcesForManager.TryAdd(source.Manager, []);
            SourcesPlaceholderVisible = false;
            SourcesTreeVisible = true;
        }

        if ((!UsedSourcesForManager.ContainsKey(source.Manager)
             || !UsedSourcesForManager[source.Manager].Contains(source))
            && source.Manager.Capabilities.SupportsCustomSources)
        {
            UsedSourcesForManager[source.Manager].Add(source);
            var item = new SourceTreeNode
            {
                PackageName = source.Name,
                PackageID = package?.Id,
                Version = package?.VersionString,
                Source = source.Name,
                SelectionKey = $"{source.Manager.Name}\n{source.Name}",
            };
            NodesForSources.TryAdd(source, item);

            if (source.IsVirtualManager && source is not UnavailableSource)
            {
                item.IsSelected = RememberedSelection(item.SelectionKey) ?? _localPackagesNode.IsSelected;
                item.PropertyChanged += OnRootSourceNodePropertyChanged;
                InsertSourceNode(_localPackagesNode.Children, item);
                if (!GetAllSourceNodes().Contains(_localPackagesNode))
                {
                    AddRootSourceNode(_localPackagesNode);
                    _localPackagesNode.IsSelected = true;
                }
            }
            else
            {
                var rootNode = RootNodeForManager[source.Manager];
                item.IsSelected = RememberedSelection(item.SelectionKey) ?? rootNode.IsSelected;
                item.PropertyChanged += OnRootSourceNodePropertyChanged;
                InsertSourceNode(rootNode.Children, item);
            }
        }
    }

    // Only Discover remembers: a search there rebuilds the tree from its results
    private bool? RememberedSelection(string key) =>
        MegaQueryBoxEnabled && _rememberedSourceSelection.TryGetValue(key, out bool selected) ? selected : null;

    public void ClearSourcesList()
    {
        foreach (var node in SourceNodes)
        {
            node.PropertyChanged -= OnRootSourceNodePropertyChanged;
            foreach (var child in node.Children)
                child.PropertyChanged -= OnRootSourceNodePropertyChanged;
        }
        UsedManagers.Clear();
        SourceNodes.Clear();
        UsedSourcesForManager.Clear();
        RootNodeForManager.Clear();
        NodesForSources.Clear();
        _localPackagesNode.Children.Clear();

        // Discover shows its placeholder again until sources are added, as a search that found
        // nothing, or a browse with no source to list, leaves none
        if (MegaQueryBoxEnabled)
        {
            SourcesPlaceholderVisible = true;
            SourcesTreeVisible = false;
        }
    }

    private void AddRootSourceNode(SourceTreeNode node)
    {
        node.PropertyChanged += OnRootSourceNodePropertyChanged;
        InsertSourceNode(SourceNodes, node);
    }

    private void InsertSourceNode(AvaloniaList<SourceTreeNode> nodes, SourceTreeNode node)
    {
        int index = 0;
        while (index < nodes.Count && CompareSourceNodes(nodes[index], node) <= 0)
            index++;
        nodes.Insert(index, node);
    }

    private int CompareSourceNodes(SourceTreeNode a, SourceTreeNode b)
    {
        bool aIsLocal = ReferenceEquals(a, _localPackagesNode);
        bool bIsLocal = ReferenceEquals(b, _localPackagesNode);
        if (aIsLocal != bIsLocal)
            return aIsLocal ? 1 : -1;
        return string.Compare(a.PackageName, b.PackageName, StringComparison.CurrentCultureIgnoreCase);
    }

    private void OnRootSourceNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SourceTreeNode.IsSelected))
        {
            if (MegaQueryBoxEnabled && sender is SourceTreeNode { SelectionKey: { } key } changed)
                _rememberedSourceSelection[key] = changed.IsSelected;

            if (sender is SourceTreeNode node && SourceNodes.Contains(node))
            {
                _isSynchronizingSourceSelection = true;
                try
                {
                    foreach (var child in node.Children)
                    {
                        child.IsSelected = node.IsSelected;
                    }
                }
                finally
                {
                    _isSynchronizingSourceSelection = false;
                }
            }

            if (_isSynchronizingSourceSelection)
                return;

            FilterPackages();
        }
    }
    private List<SourceTreeNode> GetAllSourceNodes() => SourceNodes.ToList();

    private (List<IManagerSource> Sources, List<IPackageManager> Managers) GetSelectedSourceFilters()
    {
        var visibleSources = new List<IManagerSource>();
        var visibleManagers = new List<IPackageManager>();

        foreach (var node in GetSelectedSourceNodes())
        {
            var source = NodesForSources.FirstOrDefault(x => ReferenceEquals(x.Value, node)).Key;
            if (source is not null)
            {
                if (!visibleSources.Contains(source))
                    visibleSources.Add(source);
                continue;
            }

            var manager = RootNodeForManager.FirstOrDefault(x => ReferenceEquals(x.Value, node)).Key;
            if (manager is null)
                continue;

            if (!visibleManagers.Contains(manager))
                visibleManagers.Add(manager);

            if (!manager.Capabilities.SupportsCustomSources || node.Children.Count > 0)
                continue;

            foreach (IManagerSource managerSource in manager.SourcesHelper.Factory.GetAvailableSources())
            {
                if (!visibleSources.Contains(managerSource))
                    visibleSources.Add(managerSource);
            }
        }

        return (visibleSources, visibleManagers);
    }

    private List<SourceTreeNode> GetSelectedSourceNodes()
    {
        var result = new List<SourceTreeNode>();
        foreach (var root in SourceNodes)
        {
            if (root.IsSelected) result.Add(root);
            result.AddRange(root.Children.Where(c => c.IsSelected));
        }
        return result;
    }

    public void SetSourceNodeSelected(SourceTreeNode node, bool selected) => node.IsSelected = selected;

    public void ClearSourceSelection()
    {
        foreach (var n in SourceNodes)
        {
            n.IsSelected = false;
            foreach (var c in n.Children) c.IsSelected = false;
        }
    }

    public void SelectAllSources()
    {
        foreach (var n in SourceNodes)
        {
            n.IsSelected = true;
            foreach (var c in n.Children) c.IsSelected = true;
        }
    }

    // ─── Header texts ─────────────────────────────────────────────────────────
    public void UpdateHeaderTexts()
    {
        bool isList = ViewMode == PackageViewMode.List;
        NameHeaderText = isList ? CoreTools.Translate("Package Name") : "";
        IdHeaderText = isList ? CoreTools.Translate("Package ID") : "";
        VersionHeaderText = isList ? CoreTools.Translate("Version") : "";
        NewVersionHeaderText = isList ? CoreTools.Translate("New version") : "";
        SourceHeaderText = isList ? CoreTools.Translate("Source") : "";
        InstallerHostHeaderText = isList ? CoreTools.Translate("Installer host") : "";
        DownloadSizeHeaderText = isList ? CoreTools.Translate("Download size") : "";
        ReleaseDateHeaderText = isList ? CoreTools.Translate("Release date") : "";
        PriceHeaderText = isList ? CoreTools.Translate("Price") : "";
    }

    public bool IsListViewMode => ViewMode == PackageViewMode.List;
    public bool IsGridViewMode => ViewMode == PackageViewMode.Grid;
    public bool IsIconsViewMode => ViewMode == PackageViewMode.Icons;

    // Width of each grid-view card slot. The code-behind recomputes this from the available
    // viewport width so cards stretch to fill the row then reflow, matching WinUI's
    // UniformGridLayout (ItemsStretch=Fill, MinItemWidth=275) instead of leaving dead space.
    [ObservableProperty] private double _gridCardWidth = 275;

    // Same idea for the icons view: stretch tiles to fill the row then reflow (min 128px).
    [ObservableProperty] private double _iconCardWidth = 128;

    // Shim for SelectedIndex="{Binding ViewModeIndex}" in AXAML (ListBox requires int)
    public int ViewModeIndex
    {
        get => (int)ViewMode;
        set => ViewMode = (PackageViewMode)value;
    }

    partial void OnViewModeChanged(PackageViewMode value)
    {
        UpdateHeaderTexts();
        Settings.SetDictionaryItem(Settings.K.PackageListViewMode, PageName, (int)value);
        OnPropertyChanged(nameof(IsListViewMode));
        OnPropertyChanged(nameof(IsGridViewMode));
        OnPropertyChanged(nameof(IsIconsViewMode));
        OnPropertyChanged(nameof(ViewModeIndex));
    }

    // ─── Package count (called by PackageWrapper.IsChecked setter) ────────────
    public void UpdatePackageCount()
    {
        UpdateSubtitle();
        PackageCountUpdated?.Invoke();
    }

    // ─── Subtitle ─────────────────────────────────────────────────────────────
    // Page-specific state appended to the subtitle, e.g. an editor's unsaved-changes marker.
    private string _subtitleSuffix = "";
    public string SubtitleSuffix
    {
        get => _subtitleSuffix;
        set
        {
            _subtitleSuffix = value;
            UpdateSubtitle();
        }
    }

    public void UpdateSubtitle()
    {
        if (IsLoading || (!IsRemoteHostSelected && (Loader.IsLoading || (LoadsOnStart && Loader.HasPendingInitialLoad))))
        {
            SetSubtitle(_stillLoadingSubtitle);
            SubtitleDetail = "";
            SubtitleAccessibleText = Subtitle;
            return;
        }

        SubtitleDetail = (_showLastCheckedTime
            ? " " + CoreTools.Translate("(Last checked: {0})", _lastLoadTime.ToString(CultureInfo.CurrentCulture))
            : "") + SubtitleSuffix;

        if (IsRemoteHostSelected ? _wrappedPackages.Count > 0 : Loader.Any())
        {
            // {0} is everything the managers returned, {1} what the filters keep, as the sentence reads
            int selected = FilteredPackages.GetCheckedPackages().Count;
            int found = _wrappedPackages.Count;
            int matching = FilteredPackages.Count;
            SetSubtitle(CoreTools.Translate(
                "{0} packages were found, {1} of which match the specified filters.",
                found,
                matching
            ) + " (" + CoreTools.Translate("{0} selected", selected) + ")", found, matching, selected);
        }
        else if (IsWithoutReadyManager)
        {
            SetSubtitle(CoreTools.Translate("No package managers are available"));
        }
        else
        {
            SetSubtitle(_noPackagesSubtitleBase);
        }

        SubtitleAccessibleText = Subtitle + SubtitleDetail;
    }

    // ─── Commands ─────────────────────────────────────────────────────────────
    [RelayCommand] private async Task Reload() => await LoadPackages(ReloadReason.Manual);
    [RelayCommand] private async Task RetryRemote() => await LoadPackages(ReloadReason.Manual);
    [RelayCommand] private void SelectAllSources_Cmd() { SelectAllSources(); FilterPackages(); }
    [RelayCommand] private void ClearSourceSelection_Cmd() { ClearSourceSelection(); FilterPackages(); }
    [RelayCommand] private void RequestHelp() => HelpRequested?.Invoke();
    [RelayCommand] private void RequestManageIgnored() => ManageIgnoredRequested?.Invoke();
    [RelayCommand] private void RequestManageAutoUpdates() => ManageAutoUpdatesRequested?.Invoke();

    // Pages that load on start (Updates, Installed) show their empty state as a result. When the last load ran
    // with no manager ready, nothing was checked, so that state would describe a result that does not exist.
    // Like the list itself, it describes the last load: a manager enabled or disabled since then counts from the
    // next load, which ReloadIfManagerBecameReady starts when one becomes ready.
    private bool _lastLoadHadNoManagerReady;
    private bool IsWithoutReadyManager => LoadsOnStart && _lastLoadHadNoManagerReady;

    [RelayCommand]
    private void OpenManagerSettings()
    {
        if (MainWindow.Instance?.DataContext is MainWindowViewModel mainVm)
            mainVm.OpenManagerSettings();
    }

    // Enabling a manager in the settings does not reload this page, so it would keep saying that none is
    // available. Called when a manager finishes initializing and when the page is shown again. Never before
    // the startup load, which would then be dropped while this one runs and miss the managers still starting.
    public void ReloadIfManagerBecameReady()
    {
        if (LoadsOnStart && _lastLoadHadNoManagerReady && !Loader.IsLoading && !Loader.HasPendingInitialLoad
            && Loader.AnyManagerReady)
            _ = LoadPackages(ReloadReason.Automated);
    }

    public async Task ReloadAfterManagerExecutableChangedAsync()
    {
        if (!LoadsOnStart)
            return;

        if (Loader.IsLoading)
            await Loader.WaitForCurrentLoadAsync();
        else if (Loader.HasPendingInitialLoad)
            return;

        await Loader.ReloadPackages();
    }

    // ─── Sort commands ────────────────────────────────────────────────────────
    [RelayCommand] private void SortByName() => SortFieldIndex = 0;
    [RelayCommand] private void SortById() => SortFieldIndex = 1;
    [RelayCommand] private void SortByVersion() => SortFieldIndex = 2;
    [RelayCommand] private void SortByNewVersion() => SortFieldIndex = 3;
    [RelayCommand] private void SortBySource() => SortFieldIndex = 4;
    [RelayCommand] private void SortByDownloadSize() => SortFieldIndex = 5;
    [RelayCommand] private void SortByReleaseDate() => SortFieldIndex = 6;
    [RelayCommand] private void SortByInstallerHost() => SortFieldIndex = 7;
    [RelayCommand] private void SortByPrice() => SortFieldIndex = 8;
    [RelayCommand] private void SetSortAscending() => SortAscending = true;
    [RelayCommand] private void SetSortDescending() => SortAscending = false;

    [RelayCommand]
    private void SubmitMegaQuery(string query)
    {
        MegaQueryVisible = false;
        _searchQuery = query?.Trim() ?? "";
        FilterPackages();
    }

    // ─── Keyboard / search-box actions (called by the View's interface impls) ──
    public void TriggerReload()
    {
        if (!DisableReload)
            _ = LoadPackages(ReloadReason.Manual);
    }

    public void ToggleSelectAll()
    {
        if (AllPackagesChecked != true)
        {
            AllPackagesChecked = true;
            FilteredPackages.SelectAll();
            AccessibilityAnnouncementService.Announce(
                CoreTools.Translate("All packages selected"));
        }
        else
        {
            AllPackagesChecked = false;
            FilteredPackages.ClearSelection();
            AccessibilityAnnouncementService.Announce(
                CoreTools.Translate("Package selection cleared"));
        }
    }

    public void HandleSearchSubmitted()
    {
        if (MegaQueryBoxEnabled) SubmitSearch();
        else FilterPackages();
    }

    // ─── Operation launchers ─────────────────────────────────────────────────
    public static async Task LaunchInstall(
        IEnumerable<IPackage> packages,
        bool? elevated = null,
        bool? interactive = null,
        bool? no_integrity = null,
        string? version = null,
        TEL_InstallReferral referral = TEL_InstallReferral.DIRECT_SEARCH)
    {
        foreach (var pkg in packages)
        {
            if (pkg.RemoteHostId is not null) continue;
            var opts = await InstallOptionsFactory.LoadApplicableAsync(
                pkg, elevated: elevated, interactive: interactive, no_integrity: no_integrity);
            if (!string.IsNullOrEmpty(version)) opts.Version = version;
            if (PackageOperation.HasPendingOperation(pkg, OperationType.Install)) continue;
            var op = new InstallPackageOperation(pkg, opts);
            op.OperationSucceeded += (_, _) => TelemetryHandler.InstallPackage(pkg, TEL_OP_RESULT.SUCCESS, referral);
            op.OperationFailed += (_, _) => TelemetryHandler.InstallPackage(pkg, TEL_OP_RESULT.FAILED, referral);
            AvaloniaOperationRegistry.Add(op);
            _ = op.MainThread();
        }
    }

    // ─── Focus (triggers view to focus the list) ──────────────────────────────
    public void RequestFocusList() => FocusListRequested?.Invoke();

    // ─── FilterHelpers (inner static class) ──────────────────────────────────
    internal static class FilterHelpers
    {
        public static string NormalizeCase(string input) => input.ToLower();

        public static string NormalizeSpecialCharacters(string input)
        {
            input = input.Replace("-", "").Replace("_", "").Replace(" ", "")
                         .Replace("@", "").Replace("\t", "").Replace(".", "")
                         .Replace(",", "").Replace(":", "");
            foreach (var (replacement, chars) in new (char, string)[]
            {
                ('a',"àáäâ"),('e',"èéëê"),('i',"ìíïî"),('o',"òóöô"),
                ('u',"ùúüû"),('y',"ýÿ"),('c',"ç"),('ñ',"n"),
            })
                foreach (char c in chars) input = input.Replace(c, replacement);
            return input;
        }

        public static bool NameContains(IPackage pkg, string q, List<Func<string, string>> f)
        { var n = pkg.Name; foreach (var x in f) n = x(n); return n.Contains(q); }

        public static bool IdContains(IPackage pkg, string q, List<Func<string, string>> f)
        { var id = pkg.Id; foreach (var x in f) id = x(id); return id.Contains(q); }

        public static bool NameOrIdContains(IPackage pkg, string q, List<Func<string, string>> f)
            => NameContains(pkg, q, f) || IdContains(pkg, q, f);

        public static bool NameOrIdExactMatch(IPackage pkg, string q, List<Func<string, string>> f)
        {
            var id = pkg.Id; foreach (var x in f) id = x(id); if (q == id) return true;
            var n = pkg.Name; foreach (var x in f) n = x(n); return q == n;
        }
    }
}

/// <summary>A piece of the page subtitle; <paramref name="IsValue"/> marks a number.</summary>
public readonly record struct SubtitleSegment(string Text, bool IsValue);
