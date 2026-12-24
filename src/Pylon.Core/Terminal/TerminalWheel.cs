namespace Pylon.Core.Terminal;

/// <summary>
/// Wheel distance shared by the desktop terminal and the TUI.
/// One speed unit equals 3 scrollback/alternate-screen lines and 1 mouse-tracking report per notch.
/// Default speed is 3x (9 lines for scrollback/alternate screen, 3 reports for mouse-tracking apps).
/// </summary>
public static class TerminalWheel
{
    public const int MinSpeed = 1;
    public const int MaxSpeed = 6;
    public const int DefaultSpeed = 3;
    public const int BaseLinesPerNotch = 3;

    /// <summary>Default lines, or arrow keys on an alternate screen, applied for one wheel notch.</summary>
    public const int LinesPerNotch = DefaultSpeed * BaseLinesPerNotch;

    private static int _currentSpeed = DefaultSpeed;

    /// <summary>Current in-process terminal scroll speed multiplier (1..6).</summary>
    public static int CurrentSpeed => Volatile.Read(ref _currentSpeed);

    /// <summary>Raised when <see cref="SetCurrentSpeed"/> changes <see cref="CurrentSpeed"/>.</summary>
    public static event EventHandler<int>? SpeedChanged;

    public static int NormalizeSpeed(int? speed) =>
        speed is { } value ? Math.Clamp(value, MinSpeed, MaxSpeed) : DefaultSpeed;

    public static void SetCurrentSpeed(int? speed)
    {
        var normalized = NormalizeSpeed(speed);
        if (Interlocked.Exchange(ref _currentSpeed, normalized) != normalized)
        {
            SpeedChanged?.Invoke(null, normalized);
        }
    }

    public static int LinesPerNotchFor(int speed) => NormalizeSpeed(speed) * BaseLinesPerNotch;

    public static int MouseReportsPerNotch(int speed) => NormalizeSpeed(speed);

    /// <summary>
    /// Viewport delta for <see cref="VtScreenBuffer.ScrollViewport"/> (positive = further back).
    /// <paramref name="notches"/> is positive when the wheel moves up.
    /// </summary>
    public static int ScrollbackDelta(int notches, int speed = DefaultSpeed) =>
        notches * LinesPerNotchFor(speed);

    /// <summary>Arrow keys for an alternate screen that is not tracking the mouse.</summary>
    public static string AlternateScreenArrows(bool up, int notches, bool applicationCursorKeys, int speed = DefaultSpeed)
    {
        var count = Math.Clamp(Math.Abs(notches), 1, 10) * LinesPerNotchFor(speed);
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

    /// <summary>Mouse-wheel reports for apps with mouse tracking enabled, scaled by <paramref name="speed"/>.</summary>
    public static string MouseReports(bool up, int col, int row, int notches, bool sgr, int speed = DefaultSpeed)
    {
        var count = Math.Clamp(Math.Abs(notches), 1, 10) * MouseReportsPerNotch(speed);
        var one = MouseReport(up, col, row, sgr);
        return string.Concat(Enumerable.Repeat(one, count));
    }
}
