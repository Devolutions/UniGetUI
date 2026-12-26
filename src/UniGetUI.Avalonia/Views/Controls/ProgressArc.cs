using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace UniGetUI.Avalonia.Views.Controls;

/// <summary>
/// A small ring whose stroke grows from 0° to 360° as <see cref="Value"/> goes from 0 to 100.
/// It does not loop. A step with no measurement yet stays at the last drawn angle.
/// </summary>
public sealed class ProgressArc : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ProgressArc, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<ProgressArc, IBrush?>(nameof(Stroke), Brushes.DodgerBlue);

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<ProgressArc, IBrush?>(nameof(Track), Brushes.Gray);

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<ProgressArc, double>(nameof(Thickness), 2.5);

    static ProgressArc()
    {
        AffectsRender<ProgressArc>(ValueProperty, StrokeProperty, TrackProperty, ThicknessProperty);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double thickness = Math.Max(1, Thickness);
        double radius = Math.Max(0, (Math.Min(Bounds.Width, Bounds.Height) - thickness) / 2);
        if (radius <= 0)
            return;

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var trackPen = new Pen(Track, thickness, lineCap: PenLineCap.Round);
        var strokePen = new Pen(Stroke, thickness, lineCap: PenLineCap.Round);
        context.DrawEllipse(null, trackPen, center, radius, radius);

        double percent = Math.Clamp(Value, 0, 100);
        if (percent <= 0)
            return;

        if (percent >= 100)
        {
            context.DrawEllipse(null, strokePen, center, radius, radius);
            return;
        }

        double sweep = percent / 100.0 * Math.PI * 2;
        const double start = -Math.PI / 2;
        Point startPoint = PointOnCircle(center, radius, start);
        Point endPoint = PointOnCircle(center, radius, start + sweep);

        var geometry = new StreamGeometry();
        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(startPoint, false);
            path.ArcTo(
                endPoint,
                new Size(radius, radius),
                0,
                sweep > Math.PI,
                SweepDirection.Clockwise
            );
        }

        context.DrawGeometry(null, strokePen, geometry);
    }

    private static Point PointOnCircle(Point center, double radius, double angle) =>
        new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
}
