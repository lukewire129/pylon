namespace Pylon.Cli;

/// <summary>
/// TUI pane size limits. ConPTY and the daemon clamp to 20×5; a smaller local
/// <c>VtScreenBuffer</c> would wrap at a different column than the PTY and garble typing.
/// </summary>
internal static class TuiPaneDimensions
{
    public const int MinCols = 20;
    public const int MinRows = 5;

    public static int ClampCols(int cols) => Math.Max(MinCols, cols);

    public static int ClampRows(int rows) => Math.Max(MinRows, rows);

    /// <summary>The size both the screen model and ConPTY must share.</summary>
    public static (int Cols, int Rows) Align(int cols, int rows) => (ClampCols(cols), ClampRows(rows));

    /// <summary>
    /// Size to feed an attach snapshot into. The daemon lays the replay out at the PTY size;
    /// feeding it into a differently sized buffer misplaces every CUP/wrap.
    /// </summary>
    public static (int Cols, int Rows) SizeForSnapshot(int paneCols, int paneRows, int snapshotCols, int snapshotRows)
    {
        if (snapshotCols > 0 && snapshotRows > 0)
        {
            return Align(snapshotCols, snapshotRows);
        }

        return Align(paneCols, paneRows);
    }
}

/// <summary>
/// Notices host console size changes from either a WINDOW_BUFFER_SIZE_EVENT or a poll of
/// <c>Console.WindowWidth</c>/<c>WindowHeight</c> (Windows Terminal / ConHost may skip events).
/// </summary>
internal sealed class TuiWindowSizeTracker
{
    public TuiWindowSizeTracker(int width, int height)
    {
        Width = width;
        Height = height;
    }

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Returns true when <paramref name="width"/>×<paramref name="height"/> is a new size.</summary>
    public bool Observe(int width, int height)
    {
        if (width == Width && height == Height)
        {
            return false;
        }

        Width = width;
        Height = height;
        return true;
    }
}

/// <summary>
/// Coalesces ConPTY/daemon resize IPC during a drag-resize burst. Local layout still updates
/// on every observed size so the TUI frame stays snappy; only the last PTY size is flushed
/// after a short quiet period (or immediately when <paramref name="force"/> is set).
/// </summary>
internal sealed class TuiPtyResizeCoalescer
{
    private readonly int _quietMs;
    private long _lastChangeMs = -1;
    private bool _pending;

    public TuiPtyResizeCoalescer(int quietMs = 40)
    {
        _quietMs = Math.Max(0, quietMs);
    }

    public bool HasPending => _pending;

    public void NoteLocalResize(long nowMs)
    {
        _pending = true;
        _lastChangeMs = nowMs;
    }

    /// <summary>
    /// True when a pending PTY resize should be sent: the burst has been quiet for
    /// <c>quietMs</c>, or the caller is forcing the final size through.
    /// </summary>
    public bool ShouldFlush(long nowMs, bool force = false)
    {
        if (!_pending)
        {
            return false;
        }

        if (!force && nowMs - _lastChangeMs < _quietMs)
        {
            return false;
        }

        _pending = false;
        return true;
    }
}

/// <summary>
/// Detects a multi-line paste burst in a batch of console characters. A single Enter,
/// Shift+Enter, or IME syllable is not a burst.
/// </summary>
internal static class TuiPasteBurst
{
    public static bool IsClipboardPasteShortcut(ushort virtualKey, bool ctrl, bool alt) =>
        ctrl && !alt && virtualKey == 0x56;

    /// <summary>
    /// A burst is two or more characters that include a newline. That matches Windows Terminal
    /// / ConHost injecting clipboard text as many KEY_EVENTs in one ReadConsoleInput batch.
    /// </summary>
    public static bool IsMultilineBurst(ReadOnlySpan<char> chars)
    {
        if (chars.Length < 2)
        {
            return false;
        }

        foreach (var ch in chars)
        {
            if (ch is '\r' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsPasteTextChar(char ch) =>
        ch is '\r' or '\n' or '\t' || (ch >= ' ' && ch != '\x7f');
}
