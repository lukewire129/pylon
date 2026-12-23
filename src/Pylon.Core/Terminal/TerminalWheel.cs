namespace Pylon.Core.Terminal;

/// <summary>
/// Wheel distance shared by the desktop terminal and the TUI.
/// One notch moves several lines so history and fullscreen agent screens keep up with the wheel.
/// Mouse-tracking apps still receive one report per notch; they own that scroll step.
/// </summary>
public static class TerminalWheel
{
    /// <summary>Lines, or arrow keys on an alternate screen, applied for one wheel notch.</summary>
    public const int LinesPerNotch = 6;

    /// <summary>
    /// Viewport delta for <see cref="VtScreenBuffer.ScrollViewport"/> (positive = further back).
    /// <paramref name="notches"/> is positive when the wheel moves up.
    /// </summary>
    public static int ScrollbackDelta(int notches) => notches * LinesPerNotch;

    /// <summary>Arrow keys for an alternate screen that is not tracking the mouse.</summary>
    public static string AlternateScreenArrows(bool up, int notches, bool applicationCursorKeys)
    {
        var count = Math.Clamp(Math.Abs(notches), 1, 10) * LinesPerNotch;
        var one = applicationCursorKeys
            ? (up ? "\x1bOA" : "\x1bOB")
            : (up ? "\x1b[A" : "\x1b[B");
        return string.Concat(Enumerable.Repeat(one, count));
    }

    /// <summary>One mouse-wheel report. <paramref name="col"/> and <paramref name="row"/> are 1-based.</summary>
    public static string MouseReport(bool up, int col, int row, bool sgr)
    {
        var button = up ? 64 : 65;
        col = Math.Max(1, col);
        row = Math.Max(1, row);
        return sgr
            ? $"\x1b[<{button};{col};{row}M"
            : $"\x1b[M{(char)(32 + button)}{(char)(32 + Math.Min(col, 223))}{(char)(32 + Math.Min(row, 223))}";
    }
}
