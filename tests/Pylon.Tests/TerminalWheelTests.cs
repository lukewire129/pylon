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

    [Fact]
    public void SpeedNormalization_ClampsAndDefaults()
    {
        Assert.Equal(TerminalWheel.DefaultSpeed, TerminalWheel.NormalizeSpeed(null));
        Assert.Equal(TerminalWheel.MinSpeed, TerminalWheel.NormalizeSpeed(0));
        Assert.Equal(TerminalWheel.MinSpeed, TerminalWheel.NormalizeSpeed(-5));
        Assert.Equal(TerminalWheel.MaxSpeed, TerminalWheel.NormalizeSpeed(99));
        Assert.Equal(4, TerminalWheel.NormalizeSpeed(4));
    }

    [Fact]
    public void SpeedMultiplier_ScalesScrollbackArrowsAndMouseReports()
    {
        Assert.Equal(3, TerminalWheel.ScrollbackDelta(1, speed: 1));
        Assert.Equal(12, TerminalWheel.ScrollbackDelta(1, speed: 4));
        Assert.Equal(18, TerminalWheel.ScrollbackDelta(1, speed: 6));

        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[A", 12)),
            TerminalWheel.AlternateScreenArrows(up: true, notches: 1, applicationCursorKeys: false, speed: 4));

        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[<64;3;4M", TerminalWheel.DefaultSpeed)),
            TerminalWheel.MouseReports(up: true, col: 3, row: 4, notches: 1, sgr: true));
        Assert.Equal("\x1b[<65;3;4M",
            TerminalWheel.MouseReports(up: false, col: 3, row: 4, notches: 1, sgr: true, speed: 1));
        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[<64;3;4M", 8)),
            TerminalWheel.MouseReports(up: true, col: 3, row: 4, notches: 2, sgr: true, speed: 4));
    }

    [Fact]
    public void SetCurrentSpeed_RaisesEventOnlyOnChange()
    {
        var previous = TerminalWheel.CurrentSpeed;
        var seen = new List<int>();
        void Handler(object? _, int speed) => seen.Add(speed);
        TerminalWheel.SpeedChanged += Handler;
        try
        {
            TerminalWheel.SetCurrentSpeed(2);
            TerminalWheel.SetCurrentSpeed(2);
            TerminalWheel.SetCurrentSpeed(4);
            Assert.Equal(4, TerminalWheel.CurrentSpeed);
            Assert.Contains(4, seen);
            Assert.Equal(1, seen.Count(s => s == 4));
        }
        finally
        {
            TerminalWheel.SpeedChanged -= Handler;
            TerminalWheel.SetCurrentSpeed(previous);
        }
    }
}
