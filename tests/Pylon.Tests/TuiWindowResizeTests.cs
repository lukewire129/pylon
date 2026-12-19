using Pylon.Cli;
using Pylon.Core.Terminal;

namespace Pylon.Tests;

public sealed class TuiWindowResizeTests
{
    [Fact]
    public void WindowSizeTracker_DetectsPollAndEventSizes_AndIgnoresRepeats()
    {
        var tracker = new TuiWindowSizeTracker(80, 24);

        Assert.False(tracker.Observe(80, 24));
        Assert.True(tracker.Observe(100, 24));
        Assert.Equal(100, tracker.Width);
        Assert.True(tracker.Observe(100, 30));
        Assert.Equal(30, tracker.Height);
        Assert.False(tracker.Observe(100, 30));
    }

    [Fact]
    public void PtyResizeCoalescer_HoldsBurst_ThenFlushesTheFinalSizeWindow()
    {
        var coalescer = new TuiPtyResizeCoalescer(quietMs: 40);

        coalescer.NoteLocalResize(0);
        coalescer.NoteLocalResize(10);
        coalescer.NoteLocalResize(20);

        Assert.True(coalescer.HasPending);
        Assert.False(coalescer.ShouldFlush(30));
        Assert.False(coalescer.ShouldFlush(59));
        Assert.True(coalescer.ShouldFlush(60));
        Assert.False(coalescer.HasPending);
        Assert.False(coalescer.ShouldFlush(100));
    }

    [Fact]
    public void PtyResizeCoalescer_ForceFlush_SendsTheFinalSizeWithoutWaiting()
    {
        var coalescer = new TuiPtyResizeCoalescer(quietMs: 40);
        coalescer.NoteLocalResize(5);

        Assert.True(coalescer.ShouldFlush(6, force: true));
        Assert.False(coalescer.HasPending);
    }

    [Fact]
    public void PaneDimensions_AlignToConPtyMinimum_SoBufferAndPtyStayInLockstep()
    {
        Assert.Equal((20, 5), TuiPaneDimensions.Align(8, 3));
        Assert.Equal((20, 5), TuiPaneDimensions.Align(19, 4));
        Assert.Equal((80, 24), TuiPaneDimensions.Align(80, 24));

        var (cols, rows) = TuiPaneDimensions.Align(12, 4);
        var buffer = new VtScreenBuffer(cols, rows);
        Assert.Equal(cols, buffer.Cols);
        Assert.Equal(rows, buffer.Rows);
        Assert.True(buffer.Cols >= TuiPaneDimensions.MinCols);
        Assert.True(buffer.Rows >= TuiPaneDimensions.MinRows);
    }

    [Fact]
    public void SnapshotSize_IsPreferredOverThePaneGuess()
    {
        Assert.Equal((90, 28), TuiPaneDimensions.SizeForSnapshot(80, 24, 90, 28));
        Assert.Equal((80, 24), TuiPaneDimensions.SizeForSnapshot(80, 24, 0, 0));
        Assert.Equal((20, 5), TuiPaneDimensions.SizeForSnapshot(8, 3, 10, 2));
    }

    [Fact]
    public void LocalBufferResize_IsImmediate_WhilePtyFlushWaitsForTheBurstToSettle()
    {
        var coalescer = new TuiPtyResizeCoalescer(quietMs: 40);
        var buffer = new VtScreenBuffer(80, 24);

        buffer.Resize(90, 24);
        coalescer.NoteLocalResize(0);
        buffer.Resize(100, 30);
        coalescer.NoteLocalResize(12);

        Assert.Equal(100, buffer.Cols);
        Assert.Equal(30, buffer.Rows);
        Assert.False(coalescer.ShouldFlush(20));
        Assert.True(coalescer.ShouldFlush(52));
    }
}
