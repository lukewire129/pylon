using Pylon.Core.Terminal;

namespace Pylon.Tests;

public sealed class TerminalWheelTests
{
    [Fact]
    public void ScrollbackDelta_MovesSeveralLinesPerNotch()
    {
        Assert.Equal(TerminalWheel.LinesPerNotch, TerminalWheel.ScrollbackDelta(1));
        Assert.Equal(-TerminalWheel.LinesPerNotch * 2, TerminalWheel.ScrollbackDelta(-2));
    }

    [Fact]
    public void AlternateScreenArrows_RepeatsOneStepPerLine_AndHonorsApplicationCursor()
    {
        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[A", TerminalWheel.LinesPerNotch)),
            TerminalWheel.AlternateScreenArrows(up: true, notches: 1, applicationCursorKeys: false));
        Assert.Equal(string.Concat(Enumerable.Repeat("\x1bOB", TerminalWheel.LinesPerNotch * 2)),
            TerminalWheel.AlternateScreenArrows(up: false, notches: 2, applicationCursorKeys: true));
    }

    [Fact]
    public void MouseReport_UsesSgrOrX10WheelButtons()
    {
        Assert.Equal("\x1b[<64;3;4M", TerminalWheel.MouseReport(up: true, col: 3, row: 4, sgr: true));
        Assert.Equal("\x1b[<65;3;4M", TerminalWheel.MouseReport(up: false, col: 3, row: 4, sgr: true));

        var x10 = TerminalWheel.MouseReport(up: true, col: 3, row: 4, sgr: false);
        Assert.Equal("\x1b[M", x10[..3]);
        Assert.Equal((char)(32 + 64), x10[3]);
        Assert.Equal((char)(32 + 3), x10[4]);
        Assert.Equal((char)(32 + 4), x10[5]);
    }

    [Fact]
    public void Scrollback_WheelStepMovesTheConfiguredLineCount()
    {
        var buffer = new VtScreenBuffer(20, 3);
        for (var i = 1; i <= 20; i++)
        {
            buffer.Feed($"line {i}\r\n");
        }

        Assert.True(buffer.ScrollViewport(TerminalWheel.ScrollbackDelta(1)));
        Assert.Equal(TerminalWheel.LinesPerNotch, buffer.ScrollOffset);
    }
}
