using System.Text;

namespace Pylon.Cli;

/// <summary>
/// Diffs successive TUI host frames and emits ANSI only for changed regions.
/// Unchanged frames produce no output so the Windows console cursor — and any
/// in-progress Korean IME composition sitting on it — is left untouched.
/// </summary>
internal sealed class TuiIncrementalPainter
{
    private TuiScreenFrame? _previous;
    private string? _layoutKey;
    private bool _invalidated = true;

    public void Invalidate()
    {
        _previous = null;
        _invalidated = true;
    }

    /// <summary>
    /// Returns the ANSI to write, or <c>null</c> when the host screen already matches
    /// <paramref name="frame"/> (including cursor position and visibility).
    /// </summary>
    public string? Paint(TuiScreenFrame frame, string? layoutKey = null)
    {
        var layoutChanged = layoutKey is not null && _layoutKey is not null &&
                            !string.Equals(layoutKey, _layoutKey, StringComparison.Ordinal);
        var fullRepaint = _invalidated ||
                          _previous is null ||
                          !_previous.SameSize(frame) ||
                          layoutChanged;

        _layoutKey = layoutKey;

        if (!fullRepaint && _previous!.ContentEquals(frame) && _previous.CursorEquals(frame))
        {
            return null;
        }

        string output;
        if (fullRepaint)
        {
            output = EmitFullRepaint(frame);
        }
        else if (_previous!.ContentEquals(frame))
        {
            // Cursor-only move: never hide the cursor, so IME composition is not cancelled
            // just because the caret advanced.
            output = EmitCursorOnly(frame);
        }
        else
        {
            output = EmitIncremental(frame, _previous);
        }

        _previous = frame.Clone();
        _invalidated = false;
        return output;
    }

    private static string EmitFullRepaint(TuiScreenFrame frame)
    {
        var sb = new StringBuilder(frame.Width * frame.Height * 2);
        sb.Append("\x1b[?25l\x1b[?7l\x1b[2J");
        for (var row = 0; row < frame.Height; row++)
        {
            WriteRowSpan(sb, frame, row, 0, frame.Width);
        }
        FinishPaint(sb, frame);
        return sb.ToString();
    }

    private static string EmitCursorOnly(TuiScreenFrame frame)
    {
        var sb = new StringBuilder(32);
        AppendCursor(sb, frame);
        return sb.ToString();
    }

    private static string EmitIncremental(TuiScreenFrame next, TuiScreenFrame previous)
    {
        var sb = new StringBuilder();
        sb.Append("\x1b[?25l\x1b[?7l");
        for (var row = 0; row < next.Height; row++)
        {
            var col = 0;
            while (col < next.Width)
            {
                if (next[row, col] == previous[row, col])
                {
                    col++;
                    continue;
                }

                var start = col;
                var end = col + 1;
                while (end < next.Width && next[row, end] != previous[row, end])
                {
                    end++;
                }

                ExpandWideBoundaries(next, previous, row, ref start, ref end);
                WriteRowSpan(sb, next, row, start, end);
                col = end;
            }
        }
        FinishPaint(sb, next);
        return sb.ToString();
    }

    /// <summary>
    /// Grow a dirty span so a 2-column glyph is never rewritten from its continuation
    /// cell, and a leftover half of a previous wide glyph is cleared with its partner.
    /// </summary>
    internal static void ExpandWideBoundaries(
        TuiScreenFrame next,
        TuiScreenFrame previous,
        int row,
        ref int start,
        ref int end)
    {
        if (start > 0 && (next[row, start].IsContinuation || previous[row, start].IsContinuation))
        {
            start--;
        }

        if (end < next.Width && end > 0 &&
            (next[row, end - 1].IsWideLead || previous[row, end - 1].IsWideLead))
        {
            end++;
        }

        if (start > 0 && (next[row, start].IsContinuation || previous[row, start].IsContinuation))
        {
            start--;
        }

        start = Math.Clamp(start, 0, next.Width);
        end = Math.Clamp(end, start, next.Width);
    }

    private static void WriteRowSpan(StringBuilder sb, TuiScreenFrame frame, int row, int start, int end)
    {
        if (start >= end) return;
        sb.Append("\x1b[").Append(row + 1).Append(';').Append(start + 1).Append('H');

        var currentSgr = "\0";
        for (var col = start; col < end; col++)
        {
            var cell = frame[row, col];
            if (cell.IsContinuation) continue;

            if (!string.Equals(cell.Sgr, currentSgr, StringComparison.Ordinal))
            {
                sb.Append(string.IsNullOrEmpty(cell.Sgr) ? "\x1b[0m" : cell.Sgr);
                currentSgr = cell.Sgr;
            }

            sb.Append(string.IsNullOrEmpty(cell.Glyph) ? " " : cell.Glyph);
        }

        sb.Append("\x1b[0m");
    }

    private static void FinishPaint(StringBuilder sb, TuiScreenFrame frame)
    {
        sb.Append("\x1b[?7h");
        AppendCursor(sb, frame);
    }

    private static void AppendCursor(StringBuilder sb, TuiScreenFrame frame)
    {
        if (frame.CursorVisible && frame.CursorRow > 0 && frame.CursorCol > 0)
        {
            sb.Append("\x1b[").Append(frame.CursorRow).Append(';').Append(frame.CursorCol).Append('H');
            sb.Append("\x1b[?25h");
        }
        else
        {
            sb.Append("\x1b[?25l");
        }
    }
}
