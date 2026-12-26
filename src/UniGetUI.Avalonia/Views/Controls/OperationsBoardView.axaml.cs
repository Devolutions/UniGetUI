using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Views.Controls;

/// <summary>
/// Kanban board for running operations. Cards live on one canvas so a column change
/// can slide the same card over, then settle it into the new slot.
/// </summary>
public partial class OperationsBoardView : UserControl
{
    public const double ColumnWidth = 248;
    public const double ColumnGap = 8;
    private const double ColumnPadding = 8;
    private const double CardGap = 6;
    private const double CardWidth = ColumnWidth - ColumnPadding * 2;
    private const double FallbackCardHeight = 64;
    private const double ColumnBorder = 1;
    private const double TitleRuleGap = 6;
    private const double RuleCardGap = 10;

    public static readonly StyledProperty<IReadOnlyList<OperationBoardColumnViewModel>?> ColumnsProperty =
        AvaloniaProperty.Register<OperationsBoardView, IReadOnlyList<OperationBoardColumnViewModel>?>(
            nameof(Columns)
        );

    private readonly Dictionary<OperationViewModel, BoardCard> _cards = [];
    private readonly Dictionary<OperationBoardColumn, ColumnChrome> _columns = [];
    private readonly HashSet<OperationViewModel> _known = [];
    private TimeSpan? _lastFrameTime;
    private bool _framePosted;
    private bool _snapNextLayout = true;
    private bool _syncQueued;
    private double _measuredCardHeights;
    private double _laidOutHeight;

    public OperationsBoardView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => SyncFromColumns(snap: true);
        DetachedFromVisualTree += (_, _) =>
        {
            _framePosted = false;
            _lastFrameTime = null;
        };
        LayoutUpdated += (_, _) =>
        {
            ReseatAfterMeasure();
            double viewport = ViewportHeight();
            if (Math.Abs(viewport - _laidOutHeight) < 0.5)
                return;
            _laidOutHeight = viewport;
            UpdateCanvasSize();
        };
    }

    public IReadOnlyList<OperationBoardColumnViewModel>? Columns
    {
        get => GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public event EventHandler<OperationViewModel>? CardTapped;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ColumnsProperty)
            return;

        if (change.OldValue is IReadOnlyList<OperationBoardColumnViewModel> oldColumns)
            Unsubscribe(oldColumns);
        if (change.NewValue is IReadOnlyList<OperationBoardColumnViewModel> newColumns)
            Subscribe(newColumns);

        SyncFromColumns(snap: true);
    }

    /// <summary>
    /// Re-reads the columns. <paramref name="snap"/> places every card immediately.
    /// Otherwise a card that changed column slides over, then settles.
    /// </summary>
    public void SyncFromColumns(bool snap)
    {
        if (Columns is null || ColumnRow is null || CardCanvas is null)
            return;

        _snapNextLayout = snap;
        EnsureColumns();
        var seen = new HashSet<OperationViewModel>();

        for (int columnIndex = 0; columnIndex < Columns.Count; columnIndex++)
        {
            OperationBoardColumnViewModel column = Columns[columnIndex];
            double y = HeaderBottom(column.Column);
            foreach (OperationViewModel operation in column.Operations)
            {
                seen.Add(operation);
                double slotY = y;
                double slotX = CardX(columnIndex);
                if (!_cards.TryGetValue(operation, out BoardCard? card))
                {
                    card = CreateCard(operation);
                    _cards[operation] = card;
                    CardCanvas.Children.Add(card.View);
                    card.Motion.Snap(slotX, slotY);
                    _known.Add(operation);
                }
                else if (_snapNextLayout || !_known.Contains(operation))
                {
                    card.Motion.Snap(slotX, slotY);
                }
                else if (card.Column != column.Column)
                {
                    card.Motion.SlideToColumn(slotX, slotY);
                }
                else if (Math.Abs(card.Motion.TargetY - slotY) >= 0.5 || Math.Abs(card.Motion.TargetX - slotX) >= 0.5)
                {
                    card.Motion.SettleTo(slotY);
                }

                card.Column = column.Column;
                Apply(card);
                y += CardHeight(card) + CardGap;
            }

            UpdateColumnHeight(column.Column, y);
        }

        foreach (OperationViewModel stale in _cards.Keys.Where(operation => !seen.Contains(operation)).ToList())
        {
            BoardCard staleCard = _cards[stale];
            stale.PropertyChanged -= staleCard.OnOperationChanged;
            CardCanvas.Children.Remove(staleCard.View);
            _cards.Remove(stale);
            _known.Remove(stale);
        }

        _known.Clear();
        foreach (OperationViewModel operation in seen)
            _known.Add(operation);

        UpdateCanvasSize();
        if (_cards.Values.Any(card => card.Motion.Phase is not BoardSlidePhase.Resting))
            StartAnimation();
    }

    private void Subscribe(IReadOnlyList<OperationBoardColumnViewModel> columns)
    {
        foreach (OperationBoardColumnViewModel column in columns)
        {
            column.Operations.CollectionChanged += OnColumnOperationsChanged;
            column.PropertyChanged += OnColumnPropertyChanged;
        }
    }

    private void Unsubscribe(IReadOnlyList<OperationBoardColumnViewModel> columns)
    {
        foreach (OperationBoardColumnViewModel column in columns)
        {
            column.Operations.CollectionChanged -= OnColumnOperationsChanged;
            column.PropertyChanged -= OnColumnPropertyChanged;
        }
    }

    private void OnColumnOperationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_syncQueued)
            return;

        _syncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _syncQueued = false;
            SyncFromColumns(snap: false);
        });
    }

    private void ReseatAfterMeasure()
    {
        double heights = _cards.Values.Sum(card => card.View.Bounds.Height);
        if (heights <= 0 || Math.Abs(heights - _measuredCardHeights) < 0.5)
            return;
        if (_cards.Values.Any(card => card.Motion.Phase is not BoardSlidePhase.Resting))
            return;

        _measuredCardHeights = heights;
        SyncFromColumns(snap: true);
    }

    private void OnColumnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is OperationBoardColumnViewModel column && _columns.TryGetValue(column.Column, out ColumnChrome? chrome))
            chrome.Count.Text = column.CountText;
    }

    private void EnsureColumns()
    {
        if (Columns is null)
            return;

        foreach (OperationBoardColumnViewModel column in Columns)
        {
            if (_columns.TryGetValue(column.Column, out ColumnChrome? existing))
            {
                existing.Count.Text = column.CountText;
                continue;
            }

            var title = new TextBlock
            {
                Text = column.Title,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var count = new TextBlock
            {
                Text = column.CountText,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(2, 0, 2, TitleRuleGap),
            };
            header.Children.Add(title);
            Grid.SetColumn(count, 1);
            header.Children.Add(count);

            var rule = new Border
            {
                Height = 1,
                Margin = new Thickness(0, 0, 0, RuleCardGap),
                Opacity = 0.8,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            rule.Bind(Border.BackgroundProperty, this.GetResourceObservable("OperationBoardColumnBorderBrush"));

            // Stack the rule under the title. A DockPanel would give the last child the
            // rest of the column, and that leftover slot is what put a line across the cards.
            var body = new StackPanel();
            body.Children.Add(header);
            body.Children.Add(rule);

            var border = new Border
            {
                Width = ColumnWidth,
                MinHeight = 180,
                Padding = new Thickness(ColumnPadding),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = body,
            };
            border.Bind(Border.BackgroundProperty, this.GetResourceObservable("SubtleFillColorTertiaryBrush"));
            border.Bind(Border.BorderBrushProperty, this.GetResourceObservable("OperationBoardColumnBorderBrush"));

            ColumnRow.Children.Add(border);
            _columns[column.Column] = new ColumnChrome(border, header, count);
        }
    }

    private BoardCard CreateCard(OperationViewModel operation)
    {
        var arc = new ProgressArc
        {
            Width = 26,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
        };
        arc.Bind(ProgressArc.StrokeProperty, this.GetResourceObservable("AccentFillColorDefaultBrush"));
        arc.Bind(ProgressArc.TrackProperty, this.GetResourceObservable("ControlStrokeColorDefaultBrush"));

        var title = new TextBlock
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 12,
        };
        var step = new TextBlock
        {
            Opacity = 0.7,
            FontSize = 11,
        };
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(title);
        labels.Children.Add(step);

        var button = new Button
        {
            Height = 24,
            Padding = new Thickness(8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Command = operation.ButtonCommand,
        };

        var live = new TextBlock
        {
            Opacity = 0.55,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("28,*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 8,
            RowSpacing = 4,
        };
        grid.Children.Add(arc);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);
        Grid.SetRow(live, 1);
        Grid.SetColumnSpan(live, 3);
        grid.Children.Add(live);

        var border = new Border
        {
            Width = CardWidth,
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid,
            DataContext = operation,
            RenderTransform = new TranslateTransform(),
        };
        border.Classes.Add("operation-card");
        border.Classes.Add("operation-board-card");
        border.Bind(Border.BorderBrushProperty, this.GetResourceObservable("OperationCardBorderBrush"));
        ApplyCardBackground(border, operation);
        border.Tapped += (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
                return;
            CardTapped?.Invoke(this, operation);
        };

        var card = new BoardCard(border, operation.BoardColumn, operation, arc, title, step, button, live);
        card.Refresh();
        operation.PropertyChanged += card.OnOperationChanged;
        return card;
    }

    private void OnAnimationFrame(TimeSpan timestamp)
    {
        _framePosted = false;
        double seconds = _lastFrameTime is { } last
            ? Math.Clamp((timestamp - last).TotalSeconds, 0, 0.25)
            : 1.0 / 60.0;
        _lastFrameTime = timestamp;

        bool moving = false;
        foreach (BoardCard card in _cards.Values)
        {
            card.Motion.Tick(seconds);
            Apply(card);
            if (card.Motion.Phase is not BoardSlidePhase.Resting)
                moving = true;
        }

        if (moving)
            StartAnimation();
        else
            _lastFrameTime = null;
    }

    private void StartAnimation()
    {
        if (_framePosted)
            return;

        TopLevel? top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;

        _framePosted = true;
        top.RequestAnimationFrame(OnAnimationFrame);
    }

    private static void Apply(BoardCard card)
    {
        // Transforms move the card without laying the canvas out again on every frame.
        if (card.View.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            card.View.RenderTransform = transform;
        }

        transform.X = card.Motion.X;
        transform.Y = card.Motion.Y;
        card.View.ZIndex = card.Motion.Phase is BoardSlidePhase.Resting ? 0 : 1;
    }

    private static void ApplyCardBackground(Border border, OperationViewModel operation)
    {
        // List cards can stay translucent. A board card has to hide the column rule
        // underneath it, including while the card slides across a column.
        string key = operation.IsFailed
            ? "StatusErrorBackground"
            : "OperationBoardCardBackgroundBrush";
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable(key));
    }

    private static double CardX(int columnIndex) => columnIndex * (ColumnWidth + ColumnGap) + ColumnPadding;

    private double HeaderBottom(OperationBoardColumn column)
    {
        if (!_columns.TryGetValue(column, out ColumnChrome? chrome))
            return ColumnBorder + ColumnPadding + 28 + TitleRuleGap + 1 + RuleCardGap;

        double header = chrome.Header.Bounds.Height > 0 ? chrome.Header.Bounds.Height : 28;
        // Bounds omit the header margin. Cards start below the underline, with RuleCardGap between them.
        return ColumnBorder + ColumnPadding + header + TitleRuleGap + 1 + RuleCardGap;
    }

    private static double CardHeight(BoardCard card)
    {
        double height = card.View.Bounds.Height;
        return height > 0 ? height : FallbackCardHeight;
    }

    private void UpdateColumnHeight(OperationBoardColumn column, double contentBottom)
    {
        if (!_columns.TryGetValue(column, out ColumnChrome? chrome))
            return;

        chrome.Border.MinHeight = Math.Max(180, contentBottom + ColumnPadding);
    }

    private double ViewportHeight()
    {
        ScrollViewer? scroll = this.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        double available = scroll is { Viewport.Height: > 0 } ? scroll.Viewport.Height : Bounds.Height;
        return available > 12 ? available - 12 : 0;
    }

    private void UpdateCanvasSize()
    {
        int count = Columns?.Count ?? 0;
        double width = count == 0 ? 0 : count * ColumnWidth + (count - 1) * ColumnGap;
        double contentHeight = 180;
        if (Columns is not null)
        {
            foreach (OperationBoardColumnViewModel column in Columns)
            {
                double y = HeaderBottom(column.Column);
                foreach (OperationViewModel operation in column.Operations)
                {
                    if (_cards.TryGetValue(operation, out BoardCard? card))
                        y += CardHeight(card) + CardGap;
                }

                contentHeight = Math.Max(contentHeight, y + ColumnPadding);
            }
        }

        double viewport = ViewportHeight();
        double height = Math.Max(contentHeight, viewport);
        foreach (ColumnChrome chrome in _columns.Values)
        {
            chrome.Border.MinHeight = height;
            chrome.Border.Height = height;
        }

        CardCanvas.Width = width;
        CardCanvas.Height = height;
        ColumnRow.MinHeight = height;
        MinHeight = height + 12;
    }

    private sealed class BoardCard(
        Border view,
        OperationBoardColumn column,
        OperationViewModel operation,
        ProgressArc arc,
        TextBlock title,
        TextBlock step,
        Button button,
        TextBlock live
    )
    {
        public Border View { get; } = view;

        public OperationBoardColumn Column { get; set; } = column;

        public BoardCardMotion Motion { get; } = new();

        public void OnOperationChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

        public void Refresh()
        {
            arc.Value = operation.StepPercent;
            title.Text = operation.Title;
            step.Text = operation.StepLabel;
            button.Content = operation.ButtonText;
            AutomationProperties.SetName(button, operation.ButtonText);
            live.Text = operation.LiveLine;
            ApplyCardBackground(View, operation);
        }
    }

    private sealed record ColumnChrome(Border Border, Grid Header, TextBlock Count);
}
