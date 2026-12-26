using UniGetUI.Avalonia.Views.Controls;

namespace UniGetUI.Tests;

public sealed class BoardCardMotionTests
{
    [Fact]
    public void ColumnChange_SlidesOverBeforeItSettles()
    {
        var motion = new BoardCardMotion();
        motion.Snap(0, 40);

        motion.SlideToColumn(256, 120);
        Assert.Equal(BoardSlidePhase.SlidingOver, motion.Phase);

        motion.Tick(0.08);
        Assert.InRange(motion.X, 1, 255);
        Assert.Equal(40, motion.Y);

        motion.Tick(1);
        Assert.Equal(256, motion.X);
        Assert.Equal(120, motion.Y);
        Assert.Equal(BoardSlidePhase.Resting, motion.Phase);
    }

    [Fact]
    public void SidewaysSlide_IsFasterThanAShortVerticalSettle()
    {
        var sideways = new BoardCardMotion();
        sideways.Snap(0, 0);
        sideways.SlideToColumn(256, 0);
        sideways.Tick(0.16);
        Assert.Equal(256, sideways.X);

        var settle = new BoardCardMotion();
        settle.Snap(0, 0);
        settle.SettleTo(40);
        settle.Tick(0.16);
        Assert.InRange(settle.Y, 1, 39);
        Assert.Equal(BoardSlidePhase.SlidingVertical, settle.Phase);
    }

    [Fact]
    public void ColumnChangeDuringTheVerticalSettle_KeepsSettlingWhileSlidingOver()
    {
        var motion = new BoardCardMotion();
        motion.Snap(0, 80);
        motion.SlideToColumn(256, 40);
        motion.Tick(1);
        motion.Snap(256, 80);
        motion.SettleTo(40);
        motion.Tick(0.05);

        Assert.Equal(BoardSlidePhase.SlidingVertical, motion.Phase);
        double midY = motion.Y;
        Assert.InRange(midY, 41, 79);

        motion.SlideToColumn(512, 40);
        Assert.Equal(BoardSlidePhase.SlidingOverAndSettling, motion.Phase);

        motion.Tick(0.05);
        Assert.InRange(motion.X, 257, 511);
        Assert.True(motion.Y < midY);
        Assert.True(motion.Y > 40);
    }

    [Fact]
    public void LongerVerticalDistance_UsesAHigherSettleSpeed()
    {
        Assert.True(BoardCardMotion.VerticalSpeedFor(120) > BoardCardMotion.VerticalSpeedFor(20));

        var shorter = new BoardCardMotion();
        shorter.Snap(0, 0);
        shorter.SettleTo(20);
        shorter.Tick(0.05);

        var longer = new BoardCardMotion();
        longer.Snap(0, 0);
        longer.SettleTo(120);
        longer.Tick(0.05);

        Assert.True(longer.Y > shorter.Y);
    }

    [Fact]
    public void SlotChangeDuringTheSidewaysSlide_WaitsUntilTheCardArrives()
    {
        var motion = new BoardCardMotion();
        motion.Snap(0, 40);
        motion.SlideToColumn(256, 40);
        motion.Tick(0.05);

        motion.SettleTo(140);
        Assert.Equal(BoardSlidePhase.SlidingOver, motion.Phase);
        Assert.Equal(40, motion.Y);

        motion.Tick(1);
        Assert.Equal(256, motion.X);
        Assert.Equal(140, motion.Y);
        Assert.Equal(BoardSlidePhase.Resting, motion.Phase);
    }
}
