using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Views.Pages;

public class ManagerHealthCardText : LinkTextBlock
{
    public static readonly StyledProperty<Control?> BadgeProperty =
        AvaloniaProperty.Register<ManagerHealthCardText, Control?>(nameof(Badge));

    private const double BlockFontSize = 1;
    private const double TitleFontSize = 16;
    private const double DescriptionFontSize = 14;
    private const double DetailFontSize = 12;
    private const double LabelColumnWidth = 148;
    private const double FillerFontSize = 4;
    private const double SectionGapFontSize = 6;
    private const double ListingGapFontSize = 3;
    private const double BadgeSpacing = 12;
    private const double MinimumLabelGap = 8;
    private const int MaximumFillerLength = 1000;
    private const double WrapSafetyMargin = 2;
    private const double MinimumWrapWidth = 40;
    private const int CollapsedLineCount = 3;
    private const int CollapsedCharacterCount = 400;
    private const char Ellipsis = (char)0x2026;
    private const char Filler = '\u2009';
    private const string GapText = "\u200B";

    private ManagerHealthRowViewModel? _row;
    private string? _shownKey;
    private bool _rebuildPending;
    private int _titleLength;
    private double _wrapWidth;
    private readonly HashSet<string> _expanded = [];

    public ManagerHealthCardText()
    {
        FontSize = BlockFontSize;
    }

    public Control? Badge
    {
        get => GetValue(BadgeProperty);
        set => SetValue(BadgeProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (VisualRoot is not null)
            Subscribe(DataContext as ManagerHealthRowViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe(DataContext as ManagerHealthRowViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Subscribe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForegroundProperty
            || change.Property == FontFamilyProperty
            || (change.Property == BoundsProperty && Math.Abs(Bounds.Width - _wrapWidth) > 0.5))
        {
            _shownKey = null;
            ScheduleRebuild();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (Badge is { } badge)
        {
            badge.IsVisible = _titleLength > 0;
            if (_titleLength > 0)
            {
                if (!badge.IsMeasureValid || badge.DesiredSize.Height <= 0)
                    badge.Measure(Size.Infinity);
                var caret = TextLayout.HitTestTextPosition(_titleLength);
                var margin = new Thickness(
                    Padding.Left + caret.X + BadgeSpacing,
                    Math.Max(0, Padding.Top + caret.Y + (caret.Height - badge.DesiredSize.Height) / 2),
                    0,
                    0
                );
                if (badge.Margin != margin)
                    badge.Margin = margin;
            }
        }

        return size;
    }

    private void Subscribe(ManagerHealthRowViewModel? row)
    {
        if (ReferenceEquals(row, _row))
            return;

        if (_row is not null)
        {
            _row.PropertyChanged -= OnRowChanged;
            _row.Listings.CollectionChanged -= OnListingsChanged;
        }

        _row = row;
        _shownKey = null;
        _expanded.Clear();
        if (_row is not null)
        {
            _row.PropertyChanged += OnRowChanged;
            _row.Listings.CollectionChanged += OnListingsChanged;
        }

        Rebuild();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => ScheduleRebuild();

    private void OnListingsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        if (_rebuildPending)
            return;
        _rebuildPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildPending = false;
            Rebuild();
        });
    }

    private void Rebuild()
    {
        var row = _row;
        if (row is null)
        {
            _shownKey = null;
            _titleLength = 0;
            Clear();
            AutomationProperties.SetName(this, null);
            InvalidateArrange();
            return;
        }

        string key = string.Join(
            '\u001F',
            new[] { row.DisplayName, row.StateLabel, row.Description }
                .Concat(row.Listings.SelectMany(listing => new[]
                {
                    listing.Name, listing.LastSuccess, listing.Duration, listing.LastFailure, listing.LastIncomplete,
                }))
        );
        if (key == _shownKey)
            return;
        _shownKey = key;
        _wrapWidth = Bounds.Width;

        Color baseColor = (Foreground as ISolidColorBrush)?.Color ?? Colors.Gray;
        IBrush description = new SolidColorBrush(baseColor, 0.85);
        IBrush label = new SolidColorBrush(baseColor, 0.8);
        IBrush detail = new SolidColorBrush(baseColor, 0.7);
        double fillerWidth = MeasureWidth(new string(Filler, 100), FontWeight.Normal, FillerFontSize) / 100;
        if (!double.IsFinite(fillerWidth) || fillerWidth <= 0)
            fillerWidth = FillerFontSize / 5;

        int focusedLink = KeyboardFocusedLinkIndex;
        Clear();
        AddRun(new Run(row.DisplayName) { FontSize = TitleFontSize, FontWeight = FontWeight.SemiBold });
        _titleLength = row.DisplayName.Length;
        AddLineBreak(TitleFontSize);
        AddGap(SectionGapFontSize);
        AddRun(new Run(row.Description) { FontSize = DescriptionFontSize, Foreground = description });
        AddLineBreak(DescriptionFontSize);
        AddGap(SectionGapFontSize);

        for (int index = 0; index < row.Listings.Count; index++)
        {
            var listing = row.Listings[index];
            if (index > 0)
            {
                AddLineBreak(DetailFontSize);
                AddGap(ListingGapFontSize);
            }

            AddRun(new Run(listing.Name) { FontSize = DetailFontSize, FontWeight = FontWeight.SemiBold, Foreground = label });
            AddFiller(
                Math.Max(MinimumLabelGap, LabelColumnWidth - MeasureWidth(listing.Name, FontWeight.SemiBold, DetailFontSize)),
                fillerWidth
            );
            AddDetailText(listing.LastSuccess + "  " + listing.Duration, detail, fillerWidth);

            if (listing.HasFailure)
                AddReason($"{index}|failure", listing.LastFailure, detail, fillerWidth);
            if (listing.HasIncomplete)
                AddReason($"{index}|incomplete", listing.LastIncomplete, detail, fillerWidth);
        }

        AutomationProperties.SetName(this, $"{row.DisplayName}, {row.StateLabel}{FullPlainText[_titleLength..]}");
        InvalidateArrange();
        FocusLinkAt(focusedLink);
    }

    private void AddReason(string id, string reason, IBrush foreground, double fillerWidth)
    {
        string[] lines = reason.TrimEnd().ReplaceLineEndings("\n").Split('\n');
        bool expanded = _expanded.Contains(id);
        var shown = new List<string>();
        int shownCharacters = 0;
        bool truncated = false;
        foreach (string line in lines)
        {
            if (!expanded && (shown.Count == CollapsedLineCount || shownCharacters + line.Length > CollapsedCharacterCount))
            {
                truncated = true;
                if (shown.Count < CollapsedLineCount && shownCharacters < CollapsedCharacterCount)
                    shown.Add(line[..(CollapsedCharacterCount - shownCharacters)]);
                break;
            }

            shown.Add(line);
            shownCharacters += line.Length;
        }

        bool canCollapse = expanded
            && (lines.Length > CollapsedLineCount || lines.Sum(line => line.Length) > CollapsedCharacterCount);
        for (int index = 0; index < shown.Count; index++)
        {
            AddLineBreak(DetailFontSize);
            AddFiller(LabelColumnWidth, fillerWidth);
            string text = truncated && index == shown.Count - 1 ? shown[index].TrimEnd() + Ellipsis : shown[index];
            AddDetailText(text, foreground, fillerWidth);
        }

        if (!truncated && !canCollapse)
            return;

        AddLayoutRun(new Run("  ") { FontSize = DetailFontSize });
        AddLink(
            truncated ? CoreTools.Translate("Show more") : CoreTools.Translate("Show less"),
            null,
            () =>
            {
                if (!_expanded.Remove(id))
                    _expanded.Add(id);
                _shownKey = null;
                Rebuild();
            },
            LinkBrush,
            fontSize: DetailFontSize,
            plainText: ""
        );
    }

    private IBrush LinkBrush =>
        this.TryFindResource("HyperlinkForeground", ActualThemeVariant, out var resource) && resource is IBrush brush
            ? brush
            : new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));

    private void AddGap(double fontSize)
    {
        AddLayoutRun(new Run(GapText) { FontSize = fontSize });
        AddLineBreak(fontSize);
    }

    private void AddDetailText(string text, IBrush foreground, double fillerWidth)
    {
        var segments = WrapToColumn(text);
        for (int index = 0; index < segments.Count; index++)
        {
            if (index > 0)
            {
                AddLineBreak(DetailFontSize, plainText: "");
                AddFiller(LabelColumnWidth, fillerWidth, plainText: "");
            }

            AddRun(new Run(segments[index]) { FontSize = DetailFontSize, Foreground = foreground });
        }
    }

    private List<string> WrapToColumn(string text)
    {
        double available = _wrapWidth - LabelColumnWidth - WrapSafetyMargin;
        if (text.Length == 0 || available < MinimumWrapWidth)
            return [text];

        using var layout = new TextLayout(
            text,
            new Typeface(FontFamily, FontStyle.Normal, FontWeight.Normal),
            DetailFontSize,
            null,
            textWrapping: TextWrapping.Wrap,
            maxWidth: available
        );
        var segments = new List<string>();
        foreach (var line in layout.TextLines)
        {
            int start = Math.Min(line.FirstTextSourceIndex, text.Length);
            int length = Math.Min(line.Length, text.Length - start);
            if (length > 0)
                segments.Add(text.Substring(start, length));
        }

        return segments.Count > 0 ? segments : [text];
    }

    private void AddFiller(double width, double fillerWidth, string plainText = "\t")
    {
        int count = Math.Clamp((int)Math.Round(width / fillerWidth), 1, MaximumFillerLength);
        AddLayoutRun(new Run(new string(Filler, count)) { FontSize = FillerFontSize }, plainText);
    }

    private double MeasureWidth(string text, FontWeight weight, double fontSize)
    {
        using var layout = new TextLayout(text, new Typeface(FontFamily, FontStyle.Normal, weight), fontSize, null);
        return layout.WidthIncludingTrailingWhitespace;
    }
}
