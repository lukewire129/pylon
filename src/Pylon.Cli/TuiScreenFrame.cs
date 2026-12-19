namespace Pylon.Cli;

/// <summary>
/// One host-console cell after ANSI has been resolved to a glyph, display width, and SGR state.
/// Wide CJK/Korean glyphs occupy a lead cell (Width 2) plus a continuation cell (Width 0).
/// </summary>
internal readonly record struct TuiCell(string Glyph, byte Width, string Sgr)
{
    public static TuiCell Blank { get; } = new(" ", 1, string.Empty);

    public bool IsContinuation => Width == 0;
    public bool IsWideLead => Width == 2;
}

/// <summary>
/// Immutable snapshot of the TUI host screen: every cell plus the cursor the user should see.
/// Built by interpreting the ANSI that <c>PylonTuiApp.RenderScreen</c> already produces.
/// </summary>
internal sealed class TuiScreenFrame
{
    private readonly TuiCell[] _cells;

    public TuiScreenFrame(int width, int height, TuiCell[] cells, int cursorRow, int cursorCol, bool cursorVisible)
    {
        Width = width;
        Height = height;
        _cells = cells;
        CursorRow = cursorRow;
        CursorCol = cursorCol;
        CursorVisible = cursorVisible;
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>1-based host row, or 0 when the cursor is hidden / unused.</summary>
    public int CursorRow { get; }
    /// <summary>1-based host column, or 0 when the cursor is hidden / unused.</summary>
    public int CursorCol { get; }
    public bool CursorVisible { get; }

    public TuiCell this[int row, int col] => _cells[row * Width + col];

    public bool SameSize(TuiScreenFrame other) => Width == other.Width && Height == other.Height;

    public bool ContentEquals(TuiScreenFrame other)
    {
        if (!SameSize(other)) return false;
        for (var i = 0; i < _cells.Length; i++)
        {
            if (_cells[i] != other._cells[i]) return false;
        }
        return true;
    }

    public bool CursorEquals(TuiScreenFrame other) =>
        CursorVisible == other.CursorVisible &&
        CursorRow == other.CursorRow &&
        CursorCol == other.CursorCol;

    public TuiScreenFrame Clone() =>
        new(Width, Height, (TuiCell[])_cells.Clone(), CursorRow, CursorCol, CursorVisible);

    /// <summary>
    /// Rasterize a positioned ANSI frame (CUP + SGR + text) onto a blank screen of the given size.
    /// Cursor hide/show and wrap toggles are ignored here; the painter owns those.
    /// </summary>
    public static TuiScreenFrame FromAnsi(
        int width,
        int height,
        string ansi,
        int cursorRow,
        int cursorCol,
        bool cursorVisible)
    {
        var screen = new TuiHostScreen(width, height);
        screen.ApplyAnsi(ansi);
        return screen.Snapshot(cursorRow, cursorCol, cursorVisible);
    }
}

/// <summary>
/// Mutable host screen used to parse ANSI and to replay painter output in tests.
/// </summary>
internal sealed class TuiHostScreen
{
    private readonly TuiCell[] _cells;
    private int _row;
    private int _col;
    private string _sgr = string.Empty;

    public TuiHostScreen(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _cells = new TuiCell[Width * Height];
        Array.Fill(_cells, TuiCell.Blank);
        CursorRow = 1;
        CursorCol = 1;
        CursorVisible = true;
    }

    public int Width { get; }
    public int Height { get; }
    public int CursorRow { get; private set; }
    public int CursorCol { get; private set; }
    public bool CursorVisible { get; private set; }

    public TuiCell this[int row, int col] => _cells[row * Width + col];

    public static TuiHostScreen FromFrame(TuiScreenFrame frame)
    {
        var screen = new TuiHostScreen(frame.Width, frame.Height);
        for (var r = 0; r < frame.Height; r++)
        {
            for (var c = 0; c < frame.Width; c++)
            {
                screen._cells[r * frame.Width + c] = frame[r, c];
            }
        }
        screen.CursorRow = frame.CursorVisible ? Math.Max(1, frame.CursorRow) : 1;
        screen.CursorCol = frame.CursorVisible ? Math.Max(1, frame.CursorCol) : 1;
        screen.CursorVisible = frame.CursorVisible;
        screen._row = screen.CursorRow - 1;
        screen._col = screen.CursorCol - 1;
        return screen;
    }

    public TuiScreenFrame Snapshot(int cursorRow, int cursorCol, bool cursorVisible) =>
        new(Width, Height, (TuiCell[])_cells.Clone(), cursorRow, cursorCol, cursorVisible);

    public TuiScreenFrame Snapshot() =>
        Snapshot(CursorVisible ? CursorRow : 0, CursorVisible ? CursorCol : 0, CursorVisible);

    public void ApplyAnsi(string ansi)
    {
        if (string.IsNullOrEmpty(ansi)) return;

        for (var i = 0; i < ansi.Length; i++)
        {
            var ch = ansi[i];
            if (ch == '\x1b')
            {
                i = ConsumeEscape(ansi, i);
                continue;
            }

            if (ch is '\r')
            {
                _col = 0;
                continue;
            }

            if (ch is '\n')
            {
                _row = Math.Min(Height - 1, _row + 1);
                continue;
            }

            if (char.IsControl(ch)) continue;

            string glyph;
            if (char.IsHighSurrogate(ch) && i + 1 < ansi.Length && char.IsLowSurrogate(ansi[i + 1]))
            {
                glyph = ansi.Substring(i, 2);
                i++;
            }
            else
            {
                glyph = ch.ToString();
            }

            WriteGlyph(glyph);
        }

        CursorRow = _row + 1;
        CursorCol = _col + 1;
    }

    private int ConsumeEscape(string ansi, int escIndex)
    {
        if (escIndex + 1 >= ansi.Length) return escIndex;
        var next = ansi[escIndex + 1];
        if (next != '[')
        {
            // OSC / other string sequences: skip until BEL or ST.
            if (next is ']' or 'P' or 'X' or '^' or '_')
            {
                for (var i = escIndex + 2; i < ansi.Length; i++)
                {
                    if (ansi[i] == '\x07') return i;
                    if (ansi[i] == '\x1b' && i + 1 < ansi.Length && ansi[i + 1] == '\\') return i + 1;
                }
                return ansi.Length - 1;
            }
            return escIndex + 1;
        }

        var start = escIndex + 2;
        var end = start;
        while (end < ansi.Length)
        {
            var c = ansi[end];
            if (c >= '@' && c <= '~') break;
            end++;
        }
        if (end >= ansi.Length) return ansi.Length - 1;

        var body = ansi[start..end];
        var cmd = ansi[end];
        ApplyCsi(body, cmd);
        return end;
    }

    private void ApplyCsi(string body, char cmd)
    {
        switch (cmd)
        {
            case 'H':
            case 'f':
                MoveCursor(body);
                break;
            case 'm':
                ApplySgr(body);
                break;
            case 'J':
                if (body is "" or "0" or "2" or "3")
                {
                    if (body is "2" or "3")
                    {
                        Array.Fill(_cells, TuiCell.Blank);
                    }
                }
                break;
            case 'h':
            case 'l':
                if (body == "?25")
                {
                    CursorVisible = cmd == 'h';
                }
                break;
        }
    }

    private void MoveCursor(string body)
    {
        var row = 1;
        var col = 1;
        if (!string.IsNullOrEmpty(body))
        {
            var parts = body.Split(';');
            if (parts.Length > 0 && int.TryParse(parts[0], out var parsedRow) && parsedRow > 0) row = parsedRow;
            if (parts.Length > 1 && int.TryParse(parts[1], out var parsedCol) && parsedCol > 0) col = parsedCol;
        }
        _row = Math.Clamp(row, 1, Height) - 1;
        _col = Math.Clamp(col, 1, Width) - 1;
    }

    private void ApplySgr(string body)
    {
        if (string.IsNullOrEmpty(body) || body == "0")
        {
            _sgr = string.Empty;
            return;
        }

        var sequence = "\x1b[" + body + "m";
        // Sequences that begin with 0 already carry a full reset (VtScreenBuffer emits "0;…").
        if (body.StartsWith("0;", StringComparison.Ordinal))
        {
            _sgr = sequence;
            return;
        }

        _sgr += sequence;
    }

    private void WriteGlyph(string glyph)
    {
        if (_row < 0 || _row >= Height) return;

        var wide = IsWideGlyph(glyph);
        if (wide && _col >= Width - 1)
        {
            // Do not split a 2-column glyph across the right edge.
            ClearGlyphAt(_row, _col);
            _cells[_row * Width + _col] = new TuiCell(" ", 1, _sgr);
            _col = Math.Min(Width - 1, _col + 1);
            return;
        }

        if (_col < 0 || _col >= Width) return;

        ClearGlyphAt(_row, _col);
        if (wide)
        {
            ClearGlyphAt(_row, _col + 1);
            _cells[_row * Width + _col] = new TuiCell(glyph, 2, _sgr);
            _cells[_row * Width + _col + 1] = new TuiCell(string.Empty, 0, _sgr);
            _col += 2;
        }
        else
        {
            _cells[_row * Width + _col] = new TuiCell(glyph, 1, _sgr);
            _col += 1;
        }

        if (_col >= Width) _col = Width - 1;
    }

    private void ClearGlyphAt(int row, int col)
    {
        if (col < 0 || col >= Width) return;
        var cell = _cells[row * Width + col];
        if (cell.IsContinuation && col > 0)
        {
            _cells[row * Width + col - 1] = TuiCell.Blank;
            _cells[row * Width + col] = TuiCell.Blank;
            return;
        }

        if (cell.IsWideLead && col + 1 < Width)
        {
            _cells[row * Width + col] = TuiCell.Blank;
            _cells[row * Width + col + 1] = TuiCell.Blank;
            return;
        }

        _cells[row * Width + col] = TuiCell.Blank;
    }

    internal static bool IsWideGlyph(string glyph)
    {
        if (string.IsNullOrEmpty(glyph)) return false;
        return IsWideChar(glyph[0]);
    }

    // Same East-Asian width ranges as PylonTuiApp so sidebar padding and host diffs agree.
    internal static bool IsWideChar(char c) =>
        (c >= 0x1100 && c <= 0x115F) ||
        (c >= 0x2E80 && c <= 0xA4CF) ||
        (c >= 0xAC00 && c <= 0xD7A3) ||
        (c >= 0xF900 && c <= 0xFAFF) ||
        (c >= 0xFE10 && c <= 0xFE6F) ||
        (c >= 0xFF00 && c <= 0xFF60);
}
