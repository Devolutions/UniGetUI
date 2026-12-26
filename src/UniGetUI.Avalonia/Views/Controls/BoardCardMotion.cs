namespace UniGetUI.Avalonia.Views.Controls;

/// <summary>
/// Where a board card is in its slide between columns.
/// </summary>
public enum BoardSlidePhase
{
    Resting,
    SlidingOver,
    SlidingVertical,
    SlidingOverAndSettling,
}

/// <summary>
/// One card's slide. A column change slides the card over, then settles it into the slot.
/// The sideways slide is fast. The vertical settle is slower, and its speed rises with
/// the remaining vertical distance. A column change during that settle extends the
/// sideways trip and keeps the vertical settle going at the same time.
/// </summary>
public sealed class BoardCardMotion
{
    public const double OverPixelsPerSecond = 1600;
    public const double VerticalBasePixelsPerSecond = 90;
    public const double VerticalDistanceFactor = 3;
    private const double ArrivePixels = 0.5;

    private bool _holdVerticalUntilOver;

    public double X { get; private set; }

    public double Y { get; private set; }

    public double TargetX { get; private set; }

    public double TargetY { get; private set; }

    public BoardSlidePhase Phase { get; private set; }

    public void Snap(double x, double y)
    {
        X = x;
        Y = y;
        TargetX = x;
        TargetY = y;
        Phase = BoardSlidePhase.Resting;
        _holdVerticalUntilOver = false;
    }

    /// <summary>
    /// Sends the card to another column. From rest, it slides over first and settles after.
    /// During a vertical settle, the sideways trip grows and the settle keeps going.
    /// </summary>
    public void SlideToColumn(double columnX, double slotY)
    {
        TargetX = columnX;
        TargetY = slotY;

        if (Phase is BoardSlidePhase.SlidingVertical or BoardSlidePhase.SlidingOverAndSettling)
        {
            _holdVerticalUntilOver = false;
            Phase = BoardSlidePhase.SlidingOverAndSettling;
            return;
        }

        _holdVerticalUntilOver = true;
        Phase = BoardSlidePhase.SlidingOver;
    }

    /// <summary>
    /// Moves the card to a new slot in its current column.
    /// A sideways slide already underway finishes first, unless a settle is already running.
    /// </summary>
    public void SettleTo(double slotY)
    {
        TargetY = slotY;
        if (Phase is BoardSlidePhase.SlidingOver or BoardSlidePhase.SlidingOverAndSettling)
            return;

        if (Math.Abs(Y - slotY) < ArrivePixels)
        {
            Y = slotY;
            if (Math.Abs(X - TargetX) < ArrivePixels)
                Phase = BoardSlidePhase.Resting;
            return;
        }

        Phase = BoardSlidePhase.SlidingVertical;
    }

    public void Tick(double seconds)
    {
        if (Phase is BoardSlidePhase.Resting || seconds <= 0)
            return;

        if (Phase is BoardSlidePhase.SlidingOver or BoardSlidePhase.SlidingOverAndSettling)
            X = StepToward(X, TargetX, OverPixelsPerSecond * seconds);

        bool overDone = Math.Abs(X - TargetX) < ArrivePixels;
        if (overDone)
            X = TargetX;

        if (Phase is BoardSlidePhase.SlidingOver && overDone)
            _holdVerticalUntilOver = false;

        bool maySettle = Phase is BoardSlidePhase.SlidingVertical or BoardSlidePhase.SlidingOverAndSettling
            || !_holdVerticalUntilOver;
        if (maySettle)
        {
            double remaining = Math.Abs(TargetY - Y);
            double speed = VerticalSpeedFor(remaining);
            Y = StepToward(Y, TargetY, speed * seconds);
        }

        bool verticalDone = Math.Abs(Y - TargetY) < ArrivePixels;
        if (verticalDone)
            Y = TargetY;

        if (!overDone)
        {
            Phase = Phase is BoardSlidePhase.SlidingOverAndSettling
                ? BoardSlidePhase.SlidingOverAndSettling
                : BoardSlidePhase.SlidingOver;
            return;
        }

        if (!verticalDone)
        {
            Phase = BoardSlidePhase.SlidingVertical;
            return;
        }

        Phase = BoardSlidePhase.Resting;
    }

    /// <summary>
    /// Vertical speed for the distance still left to settle. A longer remaining
    /// distance raises the speed.
    /// </summary>
    public static double VerticalSpeedFor(double remainingDistance) =>
        VerticalBasePixelsPerSecond + VerticalDistanceFactor * Math.Abs(remainingDistance);

    private static double StepToward(double current, double target, double maxStep)
    {
        double delta = target - current;
        if (Math.Abs(delta) <= maxStep)
            return target;
        return current + Math.Sign(delta) * maxStep;
    }
}
