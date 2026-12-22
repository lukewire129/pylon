using System.Text;

namespace Pylon.Core.Terminal;

/// <summary>
/// Snapshot of the keyboard input modes currently negotiated by a pane's running program.
/// Drives protocol-aware key encoding in the TUI (Kitty keyboard → modifyOtherKeys → win32-input-mode → VT).
/// </summary>
public readonly record struct TerminalKeyboardState(
    bool Win32InputEnabled,
    int KittyKeyboardFlags,
    int ModifyOtherKeysLevel,
    bool AppCursorKeys)
{
    public bool UsesEnhancedKeyboard => KittyKeyboardFlags != 0 || ModifyOtherKeysLevel > 0;
}

/// <summary>
/// Lightweight 2D VT100/ANSI screen buffer for rendering a ConPTY terminal inside a clipped TUI pane
/// with accurate cursor positioning (CUP/CUU/CUD/CUF/CUB/ED/EL), per-cell SGR colors,
/// xterm-style deferred wrap, alternate screen save/restore, mouse-mode tracking and a local
/// scrollback so each pane can be scrolled on its own.
/// </summary>
public sealed class VtScreenBuffer
{
    public const int MinCols = 8;
    public const int MinRows = 3;
    public const int MaxScrollback = 5000;

    private struct Cell
    {
        /// <summary>One grapheme (1 char, or a surrogate pair). Null means blank.</summary>
        public string? Text;
        public string Sgr;
        public bool IsWideContinuation;
        /// <summary>Drawn in reverse video: TUIs that hide the real cursor (Claude Code) draw their caret this way.</summary>
        public bool Inverse;
    }

    private Cell[,] _grid;
    private string _currentSgr = string.Empty;
    private SgrState _sgr;

    /// <summary>
    /// Accumulated graphic rendition. Apps send deltas ("bold off" after "orange"), so each cell must
    /// store the full resulting state, not the last fragment, or colors vanish at row starts.
    /// </summary>
    private struct SgrState
    {
        public bool Bold, Dim, Italic, Underline, Blink, Inverse, Hidden, Strike;
        public string? Fg, Bg;

        public readonly string ToEscape()
        {
            var parts = new List<string>(10);
            if (Bold) parts.Add("1");
            if (Dim) parts.Add("2");
            if (Italic) parts.Add("3");
            if (Underline) parts.Add("4");
            if (Blink) parts.Add("5");
            if (Inverse) parts.Add("7");
            if (Hidden) parts.Add("8");
            if (Strike) parts.Add("9");
            if (Fg is not null) parts.Add(Fg);
            if (Bg is not null) parts.Add(Bg);
            return parts.Count == 0 ? string.Empty : "\x1b[0;" + string.Join(';', parts) + "m";
        }
    }
    private readonly StringBuilder _escBuf = new();
    private EscapeState _escState = EscapeState.Normal;
    private char _pendingHighSurrogate;
    private int _savedRow;
    private int _savedCol;
    private int _scrollTop;
    private int _scrollBottom;

    // Deferred wrap: after writing the last column the cursor stays there and the NEXT printable
    // character wraps first. Without this, full-width lines (Claude's ──── separators) get their
    // last cell overwritten and the following line is drawn one row too high.
    private bool _wrapPending;
    private bool _autoWrap = true;

    private readonly List<Cell[]> _scrollback = new();

    private Cell[,]? _savedMainGrid;
    private int _savedMainRow;
    private int _savedMainCol;

    private bool _mouseX10;
    private bool _mouseButtonEvent;
    private bool _mouseAnyEvent;

    // Input modes the program turned on. They change what the terminal sends, so a snapshot restores them
    // (win32-input-mode is how Shift+Enter reaches the program as Shift+Enter).
    private bool _appCursorKeys;      // ?1
    private bool _focusReporting;     // ?1004
    private bool _bracketedPaste;     // ?2004
    private bool _win32Input;         // ?9001
    private int _modifyOtherKeys;     // CSI > 4 ; level m (0 = off, 1/2 = on)
    private readonly Stack<int> _kittyKeyboardStack = new();
    private const int MaxKittyKeyboardStackDepth = 16;
    private int _cursorStyle;         // DECSCUSR (CSI n SP q); 0 = terminal default

    private readonly StringBuilder _oscBuf = new();
    private const int MaxOscLength = 1024;

    /// <summary>Last window title the program set (OSC 0 / OSC 2).</summary>
    public string? Title { get; private set; }

    private enum EscapeState
    {
        Normal,
        Esc,
        EscCharset,
        Csi,
        Osc,
        OscEsc,
        StringSeq,
        StringSeqEsc
    }

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int CursorRow { get; private set; }
    public int CursorCol { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool IsAlternateScreen => _savedMainGrid is not null;

    /// <summary>The app asked for mouse reports (DECSET 1000/1002/1003): wheel must be forwarded to it.</summary>
    public bool MouseTrackingEnabled => _mouseX10 || _mouseButtonEvent || _mouseAnyEvent;
    public bool MouseSgrEncoding { get; private set; }

    /// <summary>True while ConPTY or the program has enabled win32-input-mode (DECSET 9001).</summary>
    public bool Win32InputEnabled => _win32Input;

    /// <summary>Active Kitty keyboard protocol flags on top of the stack (0 when disabled).</summary>
    public int KittyKeyboardFlags => _kittyKeyboardStack.Count > 0 ? _kittyKeyboardStack.Peek() : 0;

    /// <summary>Active xterm modifyOtherKeys level (0 = off, 1 or 2 = on).</summary>
    public int ModifyOtherKeysLevel => _modifyOtherKeys;

    /// <summary>True while DECCKM application cursor keys mode (DECSET 1) is enabled.</summary>
    public bool AppCursorKeys => _appCursorKeys;

    /// <summary>Atomic snapshot of all keyboard input modes currently active on this screen.</summary>
    public TerminalKeyboardState KeyboardState => new(
        _win32Input,
        KittyKeyboardFlags,
        _modifyOtherKeys,
        _appCursorKeys);

    /// <summary>
    /// True while a TUI inside the pane has enabled Kitty keyboard protocol (CSI &gt; flags u) or xterm
    /// modifyOtherKeys (CSI &gt; 4 ; level m). Such TUIs (e.g. agy / bubbletea v2) read VT input where ConPTY
    /// strips Shift from win32 Shift+Enter, so Shift+Enter must be sent as ESC+CR (or Kitty CSI-u).
    /// </summary>
    public bool UsesEnhancedKeyboard => KittyKeyboardFlags != 0 || _modifyOtherKeys > 0;

    /// <summary>
    /// True while the program has enabled bracketed paste (DECSET 2004). Pasted text must then be
    /// wrapped in CSI 200~ / 201~ so a multi-line paste is not submitted line by line.
    /// </summary>
    public bool UsesBracketedPaste => _bracketedPaste;

    /// <summary>Lines scrolled back from the live bottom (0 = following live output).</summary>
    public int ScrollOffset { get; private set; }

    private readonly int _maxScrollback;

    /// <param name="maxScrollback">History lines kept above the screen (at most <see cref="MaxScrollback"/>).</param>
    public VtScreenBuffer(int cols, int rows, int maxScrollback = MaxScrollback)
    {
        _maxScrollback = Math.Clamp(maxScrollback, 0, MaxScrollback);
        Cols = Math.Max(MinCols, cols);
        Rows = Math.Max(MinRows, rows);
        _grid = new Cell[Rows, Cols];
        ClearAll();
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Max(MinCols, cols);
        rows = Math.Max(MinRows, rows);
        if (cols == Cols && rows == Rows)
        {
            return;
        }

        _grid = CopyGrid(_grid, Rows, Cols, rows, cols);
        if (_savedMainGrid is not null)
        {
            _savedMainGrid = CopyGrid(_savedMainGrid, Rows, Cols, rows, cols);
        }

        Cols = cols;
        Rows = rows;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        _wrapPending = false;
        CursorRow = Math.Clamp(CursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(CursorCol, 0, Cols - 1);
        ScrollOffset = Math.Clamp(ScrollOffset, 0, _scrollback.Count);
    }

    public void ClearAll()
    {
        FillBlank(_grid, Rows, Cols);
        CursorRow = 0;
        CursorCol = 0;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        _currentSgr = string.Empty;
        _sgr = default;
        _escState = EscapeState.Normal;
        _escBuf.Clear();
        _wrapPending = false;
        _pendingHighSurrogate = '\0';
    }

    /// <summary>Moves the local viewport (positive = further back in history). Returns true when it moved.</summary>
    public bool ScrollViewport(int deltaLines)
    {
        var next = Math.Clamp(ScrollOffset + deltaLines, 0, _scrollback.Count);
        if (next == ScrollOffset)
        {
            return false;
        }

        ScrollOffset = next;
        return true;
    }

    public void ResetViewport() => ScrollOffset = 0;

    /// <summary>Plain text of a live screen row (no colors), trailing blanks trimmed.</summary>
    public string GetRowText(int row)
    {
        if (row < 0 || row >= Rows)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Cols);
        for (var c = 0; c < Cols; c++)
        {
            var cell = _grid[row, c];
            if (!cell.IsWideContinuation)
            {
                sb.Append(cell.Text ?? " ");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Scrollback plus the live screen as plain text (no colors), trailing blanks trimmed per row and
    /// trailing empty rows dropped. When <paramref name="maxLines"/> is positive only the last lines are kept.
    /// Used to let another agent read a terminal without wading through escape sequences.
    /// </summary>
    public string GetPlainText(int maxLines = 0)
    {
        var lines = new List<string>(_scrollback.Count + Rows);
        foreach (var line in _scrollback)
        {
            lines.Add(CellsToText(line.Length, c => line[c]));
        }

        for (var r = 0; r < Rows; r++)
        {
            lines.Add(GetRowText(r));
        }

        var end = lines.Count;
        while (end > 0 && lines[end - 1].Length == 0)
        {
            end--;
        }

        var start = maxLines > 0 ? Math.Max(0, end - maxLines) : 0;
        return string.Join("\n", lines.Skip(start).Take(end - start));
    }

    private static string CellsToText(int length, Func<int, Cell> cellAt)
    {
        var sb = new StringBuilder(length);
        for (var c = 0; c < length; c++)
        {
            var cell = cellAt(c);
            if (!cell.IsWideContinuation)
            {
                sb.Append(cell.Text ?? " ");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public bool IsInverseCell(int row, int col) =>
        row >= 0 && row < Rows && col >= 0 && col < Cols && _grid[row, col].Inverse;

    /// <summary>True for blank cells and the right half of a wide (e.g. Korean) character.</summary>
    public bool IsBlankOrContinuation(int row, int col) =>
        row < 0 || row >= Rows || col < 0 || col >= Cols ||
        _grid[row, col].IsWideContinuation || string.IsNullOrWhiteSpace(_grid[row, col].Text);

    public bool IsWideContinuation(int row, int col) =>
        row >= 0 && row < Rows && col >= 0 && col < Cols && _grid[row, col].IsWideContinuation;

    /// <summary>True when the cursor sits on an idle PowerShell prompt ("PS C:\path> ").</summary>
    public bool IsAtShellPrompt()
    {
        if (IsAlternateScreen)
        {
            return false;
        }

        var line = GetRowText(CursorRow);
        return line.StartsWith("PS ", StringComparison.Ordinal) && line.EndsWith('>');
    }

    /// <summary>
    /// The folder the PowerShell prompt on the cursor line names ("PS C:\path> git st" gives C:\path), so a
    /// shell the user moved with cd reports where it stands now. Null when the line is not such a prompt
    /// (an agent or another program owns the screen, a custom prompt, a path too long for one line).
    /// </summary>
    public string? ShellPromptFolder()
    {
        if (IsAlternateScreen)
        {
            return null;
        }

        var line = GetRowText(CursorRow).TrimStart();
        var end = line.IndexOf('>'); // never part of a Windows path
        if (end < 0)
        {
            return null;
        }

        string? folder = null;
        if (line.StartsWith("PS ", StringComparison.Ordinal))
        {
            folder = line[3..end].Trim();
        }
        else if (line.IndexOf(" PS ", StringComparison.Ordinal) is var psIdx and >= 0 && psIdx + 4 <= end)
        {
            folder = line[(psIdx + 4)..end].Trim();
        }
        else if (end >= 3 && char.IsLetter(line[0]) && line[1] == ':' && line[2] is '\\' or '/')
        {
            folder = line[..end].Trim();
        }

        return !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) ? folder : null;
    }

    public void Feed(string chunk) => Feed(chunk, onTerminalReply: null);

    /// <summary>
    /// Feeds VT output into the screen buffer. When <paramref name="onTerminalReply"/> is provided
    /// (for live TUI output, never for replay snapshots), terminal capability queries such as
    /// Kitty keyboard query (<c>CSI ? u</c>) and DA1/DA2 (<c>CSI c</c>, <c>CSI &gt; c</c>) invoke it
    /// with the standard response sequence to send back into the PTY.
    /// </summary>
    public void Feed(string chunk, Action<string>? onTerminalReply)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        foreach (var ch in chunk)
        {
            switch (_escState)
            {
                case EscapeState.Normal:
                    ProcessNormalChar(ch);
                    break;

                case EscapeState.Esc:
                    ProcessEscChar(ch);
                    break;

                case EscapeState.EscCharset:
                    // ESC ( B, ESC ) 0 ... : charset designation, consume the designator only.
                    _escState = EscapeState.Normal;
                    break;

                case EscapeState.Csi:
                    if (ch >= '@' && ch <= '~')
                    {
                        ExecuteCsi(_escBuf.ToString(), ch, onTerminalReply);
                        _escBuf.Clear();
                        _escState = EscapeState.Normal;
                    }
                    else if (ch == '\x1b')
                    {
                        _escBuf.Clear();
                        _escState = EscapeState.Esc;
                    }
                    else if (_escBuf.Length < 64)
                    {
                        _escBuf.Append(ch);
                    }
                    else
                    {
                        _escBuf.Clear();
                        _escState = EscapeState.Normal;
                    }
                    break;

                case EscapeState.Osc:
                    if (ch == '\x07')
                    {
                        EndOsc();
                    }
                    else if (ch == '\x1b')
                    {
                        _escState = EscapeState.OscEsc;
                    }
                    else if (_oscBuf.Length < MaxOscLength)
                    {
                        _oscBuf.Append(ch);
                    }
                    break;

                case EscapeState.OscEsc:
                    if (ch == '\\')
                    {
                        EndOsc();
                    }
                    else
                    {
                        _escState = EscapeState.Osc;
                    }
                    break;

                case EscapeState.StringSeq:
                    // DCS / SOS / PM / APC payloads are never printed.
                    if (ch == '\x1b')
                    {
                        _escState = EscapeState.StringSeqEsc;
                    }
                    else if (ch == '\x07')
                    {
                        _escState = EscapeState.Normal;
                    }
                    break;

                case EscapeState.StringSeqEsc:
                    _escState = ch == '\\' ? EscapeState.Normal : EscapeState.StringSeq;
                    break;
            }
        }
    }

    /// <summary>
    /// Plain text of the cells <paramref name="fromCol"/>..<paramref name="toCol"/> (inclusive) of a row as it is shown
    /// right now (scrollback viewport included), trailing blanks trimmed.
    /// </summary>
    public string GetViewText(int row, int fromCol, int toCol)
    {
        if (row < 0 || row >= Rows)
        {
            return string.Empty;
        }

        Cell[]? historyLine = null;
        var gridRow = row;
        if (ScrollOffset > 0)
        {
            var lineIndex = _scrollback.Count - ScrollOffset + row;
            if (lineIndex < _scrollback.Count)
            {
                historyLine = _scrollback[lineIndex];
            }
            else
            {
                gridRow = lineIndex - _scrollback.Count;
            }
        }

        var lineCols = historyLine?.Length ?? Cols;
        var sb = new StringBuilder();
        for (var c = Math.Max(0, fromCol); c <= toCol && c < lineCols; c++)
        {
            var cell = historyLine is not null ? historyLine[c] : _grid[gridRow, c];
            if (!cell.IsWideContinuation)
            {
                sb.Append(cell.Text ?? " ");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Back to a freshly created buffer of the current size: screen, scrollback, modes and title.
    /// </summary>
    public void Reset()
    {
        LeaveAlternateScreen(restoreCursor: false);
        ClearAll();
        _scrollback.Clear();
        ScrollOffset = 0;
        _autoWrap = true;
        CursorVisible = true;
        _mouseX10 = _mouseButtonEvent = _mouseAnyEvent = false;
        MouseSgrEncoding = false;
        _appCursorKeys = _focusReporting = _bracketedPaste = _win32Input = false;
        _modifyOtherKeys = 0;
        _kittyKeyboardStack.Clear();
        _cursorStyle = 0;
        _oscBuf.Clear();
        Title = null;
    }

    /// <summary>
    /// The terminal as it stands now, written as VT output: fed into an empty terminal of the same size
    /// (xterm.js, another VtScreenBuffer) it reproduces the scrollback, the screen (the main one under an
    /// alternate one), colors, cursor, scroll region, title and the input modes the program turned on.
    /// Unlike replaying the raw output this is laid out for the current size only, does not depend on
    /// output that a size-capped log already dropped, and carries no queries that would make the
    /// receiving terminal answer into the PTY.
    /// </summary>
    public string Serialize(int maxScrollbackLines = MaxScrollback)
    {
        var sb = new StringBuilder((Rows + Math.Min(_scrollback.Count, maxScrollbackLines)) * (Cols + 8));
        sb.Append("\x1b[0m");
        if (Title is not null)
        {
            sb.Append("\x1b]0;").Append(Title).Append('\x07');
        }

        // Scrollback and the main screen run on as lines: the earliest ones scroll into the receiver's history.
        var mainGrid = _savedMainGrid ?? _grid;
        var lines = new List<(int Length, Func<int, Cell> CellAt)>();
        var firstHistory = Math.Max(0, _scrollback.Count - Math.Max(0, maxScrollbackLines));
        for (var i = firstHistory; i < _scrollback.Count; i++)
        {
            var line = _scrollback[i];
            lines.Add((line.Length, c => line[c]));
        }

        for (var r = 0; r < Rows; r++)
        {
            var row = r;
            lines.Add((Cols, c => mainGrid[row, c]));
        }

        for (var i = 0; i < lines.Count; i++)
        {
            AppendCells(sb, lines[i].Length, lines[i].CellAt);
            if (i == lines.Count - 1)
            {
                break;
            }

            // A row filled to the last column runs straight into the next one, as the program's output did:
            // the receiver wraps it itself and so knows it is one long line (xterm.js reflows it on resize).
            // Breaking it with CR LF would turn every soft wrap into a hard line break.
            var runsOn = _autoWrap
                && lines[i].Length == Cols
                && EndsAtLastColumn(lines[i].Length, lines[i].CellAt)
                && ContentEnd(lines[i + 1].Length, lines[i + 1].CellAt) > 0;
            if (!runsOn)
            {
                sb.Append("\r\n");
            }
        }

        if (_savedMainGrid is not null)
        {
            // Where the main screen's cursor returns when the program leaves the alternate screen.
            sb.Append($"\x1b[{_savedMainRow + 1};{_savedMainCol + 1}H");
            sb.Append("\x1b[?1049h\x1b[H\x1b[2J");
            for (var r = 0; r < Rows; r++)
            {
                var row = r;
                sb.Append($"\x1b[{r + 1};1H");
                AppendCells(sb, Cols, c => _grid[row, c]);
            }
        }

        if (_scrollTop != 0 || _scrollBottom != Rows - 1)
        {
            sb.Append($"\x1b[{_scrollTop + 1};{_scrollBottom + 1}r");
        }

        if (!_autoWrap) sb.Append("\x1b[?7l");
        sb.Append(InputModes());
        if (_cursorStyle != 0) sb.Append($"\x1b[{_cursorStyle} q");
        sb.Append(CursorVisible ? "\x1b[?25h" : "\x1b[?25l");

        sb.Append(string.IsNullOrEmpty(_currentSgr) ? "\x1b[0m" : _currentSgr);
        sb.Append($"\x1b[{CursorRow + 1};{CursorCol + 1}H");
        return sb.ToString();
    }

    private static bool EndsAtLastColumn(int length, Func<int, Cell> cellAt) =>
        length > 0 && (cellAt(length - 1).Text is not null
                       || (cellAt(length - 1).IsWideContinuation && length > 1 && cellAt(length - 2).Text is not null));

    // How many cells of the row are written: trailing default blanks are left out.
    private static int ContentEnd(int length, Func<int, Cell> cellAt)
    {
        var end = length;
        while (end > 0)
        {
            var cell = cellAt(end - 1);
            if (!cell.IsWideContinuation && (cell.Text is not null || !string.IsNullOrEmpty(cell.Sgr)))
            {
                break;
            }

            if (cell.IsWideContinuation && end - 2 >= 0 && cellAt(end - 2).Text is not null)
            {
                break;
            }

            end--;
        }

        return end;
    }

    /// <summary>
    /// The modes that change what the terminal sends (cursor keys, mouse, focus, bracketed paste,
    /// win32-input-mode), as the sequences that turn them on. Replaying output whose start was cut off
    /// loses them; appending these puts a reset terminal back in step with the program.
    /// </summary>
    public string InputModes()
    {
        var sb = new StringBuilder();
        if (_appCursorKeys) sb.Append("\x1b[?1h");
        if (_mouseX10) sb.Append("\x1b[?1000h");
        if (_mouseButtonEvent) sb.Append("\x1b[?1002h");
        if (_mouseAnyEvent) sb.Append("\x1b[?1003h");
        if (MouseSgrEncoding) sb.Append("\x1b[?1006h");
        if (_focusReporting) sb.Append("\x1b[?1004h");
        if (_bracketedPaste) sb.Append("\x1b[?2004h");
        if (_win32Input) sb.Append("\x1b[?9001h");
        if (_modifyOtherKeys > 0) sb.Append($"\x1b[>4;{_modifyOtherKeys}m");
        if (_kittyKeyboardStack.Count > 0 && _kittyKeyboardStack.Peek() != 0) sb.Append($"\x1b[>{_kittyKeyboardStack.Peek()}u");
        return sb.ToString();
    }

    // One row with its colors; trailing default blanks are left out (the receiver's row is already blank).
    private static void AppendCells(StringBuilder sb, int length, Func<int, Cell> cellAt)
    {
        var end = ContentEnd(length, cellAt);
        var lastSgr = string.Empty;
        for (var c = 0; c < end; c++)
        {
            var cell = cellAt(c);
            if (cell.IsWideContinuation)
            {
                continue;
            }

            var sgr = cell.Sgr ?? string.Empty;
            if (!string.Equals(sgr, lastSgr, StringComparison.Ordinal))
            {
                sb.Append(string.IsNullOrEmpty(sgr) ? "\x1b[0m" : sgr);
                lastSgr = sgr;
            }

            sb.Append(cell.Text ?? " ");
        }

        if (!string.IsNullOrEmpty(lastSgr))
        {
            sb.Append("\x1b[0m");
        }
    }

    public void RenderRow(StringBuilder dest, int row, int maxWidth, int selFrom = -1, int selTo = -1)
    {
        if (row < 0 || row >= Rows || maxWidth <= 0)
        {
            if (maxWidth > 0) dest.Append(' ', maxWidth);
            return;
        }

        // Map the visual row through the scrollback viewport.
        Cell[]? historyLine = null;
        var gridRow = row;
        if (ScrollOffset > 0)
        {
            var lineIndex = _scrollback.Count - ScrollOffset + row;
            if (lineIndex < _scrollback.Count)
            {
                historyLine = _scrollback[lineIndex];
            }
            else
            {
                gridRow = lineIndex - _scrollback.Count;
            }
        }

        var lastSgr = string.Empty;
        var lineCols = historyLine?.Length ?? Cols;
        var limit = Math.Min(lineCols, maxWidth);
        var written = 0;
        for (var c = 0; c < limit; c++)
        {
            var cell = historyLine is not null ? historyLine[c] : _grid[gridRow, c];
            if (cell.IsWideContinuation)
            {
                continue;
            }

            var isWide = c + 1 < lineCols &&
                         (historyLine is not null ? historyLine[c + 1] : _grid[gridRow, c + 1]).IsWideContinuation;
            if (isWide && c + 1 >= limit)
            {
                // A wide glyph that would straddle the pane edge: pad instead of overflowing the border.
                break;
            }

            var sgr = c >= selFrom && c <= selTo ? "\x1b[0;7m" : cell.Sgr ?? string.Empty;
            if (!string.Equals(sgr, lastSgr, StringComparison.Ordinal))
            {
                dest.Append(string.IsNullOrEmpty(sgr) ? "\x1b[0m" : sgr);
                lastSgr = sgr;
            }

            dest.Append(cell.Text ?? " ");
            written += isWide ? 2 : 1;
        }

        if (!string.IsNullOrEmpty(lastSgr))
        {
            dest.Append("\x1b[0m");
        }

        if (written < maxWidth)
        {
            dest.Append(' ', maxWidth - written);
        }
    }

    private void ProcessEscChar(char ch)
    {
        _escState = EscapeState.Normal;
        switch (ch)
        {
            case '[':
                _escBuf.Clear();
                _escState = EscapeState.Csi;
                break;
            case ']':
                _oscBuf.Clear();
                _escState = EscapeState.Osc;
                break;
            case 'P' or 'X' or '^' or '_':
                _escState = EscapeState.StringSeq;
                break;
            case '(' or ')' or '*' or '+' or '-' or '.' or '/' or '#' or '%' or ' ':
                _escState = EscapeState.EscCharset;
                break;
            case '7':
                _savedRow = CursorRow;
                _savedCol = CursorCol;
                break;
            case '8':
                CursorRow = Math.Clamp(_savedRow, 0, Rows - 1);
                CursorCol = Math.Clamp(_savedCol, 0, Cols - 1);
                _wrapPending = false;
                break;
            case 'D': // IND
                _wrapPending = false;
                LineFeed();
                break;
            case 'E': // NEL
                _wrapPending = false;
                CursorCol = 0;
                LineFeed();
                break;
            case 'M': // RI (respecting scroll region)
                _wrapPending = false;
                if (CursorRow == _scrollTop)
                {
                    ScrollRegionDown(_scrollTop, _scrollBottom, 1);
                }
                else if (CursorRow > 0)
                {
                    CursorRow--;
                }
                break;
            case 'c': // RIS
                LeaveAlternateScreen(restoreCursor: false);
                ClearAll();
                _scrollback.Clear();
                ScrollOffset = 0;
                _autoWrap = true;
                CursorVisible = true;
                _mouseX10 = _mouseButtonEvent = _mouseAnyEvent = false;
                MouseSgrEncoding = false;
                _appCursorKeys = _focusReporting = _bracketedPaste = false;
                _cursorStyle = 0;
                // win32-input-mode belongs to ConPTY, not to the program: a full reset inside the shell keeps it.
                break;
        }
    }

    private void EndOsc()
    {
        _escState = EscapeState.Normal;
        var payload = _oscBuf.ToString();
        _oscBuf.Clear();
        if (payload.StartsWith("0;", StringComparison.Ordinal) || payload.StartsWith("2;", StringComparison.Ordinal))
        {
            Title = payload[2..];
        }
    }

    private void ProcessNormalChar(char ch)
    {
        if (char.IsHighSurrogate(ch))
        {
            _pendingHighSurrogate = ch;
            return;
        }

        if (char.IsLowSurrogate(ch))
        {
            if (_pendingHighSurrogate != '\0')
            {
                var pair = new string([_pendingHighSurrogate, ch]);
                _pendingHighSurrogate = '\0';
                var cp = char.ConvertToUtf32(pair[0], pair[1]);
                PutGlyph(pair, IsWideCodePoint(cp) ? 2 : 1);
            }
            return;
        }

        _pendingHighSurrogate = '\0';

        switch (ch)
        {
            case '\x1b':
                _escState = EscapeState.Esc;
                break;

            case '\r':
                CursorCol = 0;
                _wrapPending = false;
                break;

            case '\n':
            case '\x0b':
            case '\x0c':
                _wrapPending = false;
                LineFeed();
                break;

            case '\b':
                _wrapPending = false;
                if (CursorCol > 0) CursorCol--;
                break;

            case '\t':
                _wrapPending = false;
                CursorCol = Math.Min(Cols - 1, ((CursorCol / 8) + 1) * 8);
                break;

            default:
                if (char.IsControl(ch) || IsZeroWidth(ch))
                {
                    break;
                }

                PutGlyph(ch.ToString(), IsWideCodePoint(ch) ? 2 : 1);
                break;
        }
    }

    private void PutGlyph(string text, int width)
    {
        if (_wrapPending && _autoWrap)
        {
            CursorCol = 0;
            LineFeed();
        }

        _wrapPending = false;

        if (width == 2 && CursorCol + 2 > Cols)
        {
            if (_autoWrap)
            {
                ClearRow(CursorRow, CursorCol, Cols);
                CursorCol = 0;
                LineFeed();
            }
            else
            {
                CursorCol = Math.Max(0, Cols - 2);
            }
        }

        // Overwriting half of an existing wide glyph leaves an orphan: blank its other half.
        if (_grid[CursorRow, CursorCol].IsWideContinuation && CursorCol > 0)
        {
            _grid[CursorRow, CursorCol - 1] = BlankCell();
        }

        if (CursorCol + width < Cols && _grid[CursorRow, CursorCol + width].IsWideContinuation)
        {
            _grid[CursorRow, CursorCol + width] = BlankCell();
        }

        _grid[CursorRow, CursorCol] = new Cell { Text = text, Sgr = _currentSgr, IsWideContinuation = false, Inverse = _sgr.Inverse };
        if (width == 2 && CursorCol + 1 < Cols)
        {
            _grid[CursorRow, CursorCol + 1] = new Cell { Text = null, Sgr = _currentSgr, IsWideContinuation = true, Inverse = _sgr.Inverse };
        }

        if (CursorCol + width >= Cols)
        {
            CursorCol = Cols - 1;
            _wrapPending = true;
        }
        else
        {
            CursorCol += width;
        }
    }

    private void LineFeed()
    {
        if (CursorRow == _scrollBottom)
        {
            ScrollRegionUp(_scrollTop, _scrollBottom, 1);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
    }

    private void ScrollRegionUp(int top, int bottom, int lines)
    {
        top = Math.Clamp(top, 0, Rows - 1);
        bottom = Math.Clamp(bottom, top, Rows - 1);
        var height = bottom - top + 1;
        lines = Math.Clamp(lines, 1, height);

        // Only full-screen scrolls on the main screen feed history (like xterm).
        if (top == 0 && !IsAlternateScreen)
        {
            for (var r = 0; r < lines; r++)
            {
                PushScrollback(r);
            }
        }

        for (var r = top; r <= bottom - lines; r++)
        {
            for (var c = 0; c < Cols; c++)
            {
                _grid[r, c] = _grid[r + lines, c];
            }
        }

        for (var r = bottom - lines + 1; r <= bottom; r++)
        {
            ClearRow(r, 0, Cols);
        }
    }

    private void PushScrollback(int row)
    {
        var line = new Cell[Cols];
        for (var c = 0; c < Cols; c++)
        {
            line[c] = _grid[row, c];
        }

        _scrollback.Add(line);
        if (_scrollback.Count > _maxScrollback)
        {
            _scrollback.RemoveAt(0);
        }
        else if (ScrollOffset > 0)
        {
            // Keep the lines the user is reading in place while new output arrives.
            ScrollOffset = Math.Min(ScrollOffset + 1, _scrollback.Count);
        }
    }

    private void ScrollRegionDown(int top, int bottom, int lines)
    {
        top = Math.Clamp(top, 0, Rows - 1);
        bottom = Math.Clamp(bottom, top, Rows - 1);
        var height = bottom - top + 1;
        lines = Math.Clamp(lines, 1, height);

        for (var r = bottom; r >= top + lines; r--)
        {
            for (var c = 0; c < Cols; c++)
            {
                _grid[r, c] = _grid[r - lines, c];
            }
        }

        for (var r = top; r < top + lines; r++)
        {
            ClearRow(r, 0, Cols);
        }
    }

    private void ExecuteCsi(string rawParams, char cmd, Action<string>? onTerminalReply)
    {
        if (rawParams.StartsWith('?'))
        {
            if (cmd is 'h' or 'l')
            {
                foreach (var mode in rawParams[1..].Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    SetPrivateMode(mode.Trim(), cmd == 'h');
                }
            }
            else if (cmd == 'u' && rawParams == "?")
            {
                // Kitty keyboard protocol query (CSI ? u) -> report current active flags on top of stack.
                onTerminalReply?.Invoke($"\x1b[?{KittyKeyboardFlags}u");
            }
            return;
        }

        // Primary Device Attributes (DA1: CSI c / CSI 0 c) — terminates Kitty/ultraviolet/crossterm probes.
        if (cmd == 'c' && (rawParams.Length == 0 || rawParams == "0"))
        {
            onTerminalReply?.Invoke("\x1b[?62;22c");
            return;
        }

        // Secondary Device Attributes (DA2: CSI > c / CSI > 0 c).
        if (cmd == 'c' && (rawParams == ">" || rawParams == ">0"))
        {
            onTerminalReply?.Invoke("\x1b[>0;10;1c");
            return;
        }

        // DECSCUSR: cursor shape (block / underline / bar, blinking or not).
        if (cmd == 'q' && rawParams.EndsWith(' '))
        {
            _cursorStyle = int.TryParse(rawParams.TrimEnd(), out var style) && style is >= 0 and <= 6 ? style : 0;
            return;
        }

        // Kitty keyboard protocol (CSI > flags u / CSI < n u / CSI = flags ; mode u)
        if (cmd == 'u' && rawParams.Length > 0 && rawParams[0] is '>' or '<' or '=')
        {
            ApplyKittyKeyboardMode(rawParams);
            return;
        }

        // xterm modifyOtherKeys (CSI > 4 ; level m / CSI > 4 m / CSI > m)
        if (cmd == 'm' && rawParams.StartsWith('>'))
        {
            ApplyModifyOtherKeys(rawParams);
            return;
        }

        // Other private/intermediate forms (CSI > ... , CSI = ..., CSI ! p ...) don't touch the grid.
        if (rawParams.Length > 0 && (rawParams[0] is '>' or '<' or '=' or '!' || rawParams.Any(c => c is ' ' or '$' or '"' or '\'')))
        {
            return;
        }

        var parts = string.IsNullOrEmpty(rawParams) ? [] : rawParams.Split(';');
        int Param(int idx, int def) =>
            idx < parts.Length && int.TryParse(parts[idx], out var v) && v > 0 ? v : def;
        int ParamZero(int idx, int def) =>
            idx < parts.Length && int.TryParse(parts[idx], out var v) && v >= 0 ? v : def;

        if (cmd != 'm')
        {
            _wrapPending = false;
        }

        switch (cmd)
        {
            case 'm':
                ApplySgr(rawParams);
                _currentSgr = _sgr.ToEscape();
                break;

            case 'H':
            case 'f':
                CursorRow = Math.Clamp(Param(0, 1) - 1, 0, Rows - 1);
                CursorCol = Math.Clamp(Param(1, 1) - 1, 0, Cols - 1);
                break;

            case 'A':
                CursorRow = Math.Max(0, CursorRow - Param(0, 1));
                break;

            case 'B':
            case 'e':
                CursorRow = Math.Min(Rows - 1, CursorRow + Param(0, 1));
                break;

            case 'C':
            case 'a':
                CursorCol = Math.Min(Cols - 1, CursorCol + Param(0, 1));
                break;

            case 'D':
                CursorCol = Math.Max(0, CursorCol - Param(0, 1));
                break;

            case 'E':
                CursorRow = Math.Min(Rows - 1, CursorRow + Param(0, 1));
                CursorCol = 0;
                break;

            case 'F':
                CursorRow = Math.Max(0, CursorRow - Param(0, 1));
                CursorCol = 0;
                break;

            case 'G':
            case '`':
                CursorCol = Math.Clamp(Param(0, 1) - 1, 0, Cols - 1);
                break;

            case 'd':
                CursorRow = Math.Clamp(Param(0, 1) - 1, 0, Rows - 1);
                break;

            case 'X': // ECH - Erase N characters at cursor
            {
                var n = Param(0, 1);
                ClearRow(CursorRow, CursorCol, Math.Min(Cols, CursorCol + n));
                break;
            }

            case 'P': // DCH - Delete N characters at cursor, shifting left
            {
                var n = Math.Clamp(Param(0, 1), 1, Cols - CursorCol);
                for (var c = CursorCol; c < Cols - n; c++)
                {
                    _grid[CursorRow, c] = _grid[CursorRow, c + n];
                }
                ClearRow(CursorRow, Cols - n, Cols);
                break;
            }

            case '@': // ICH - Insert N blank characters at cursor, shifting right
            {
                var n = Math.Clamp(Param(0, 1), 1, Cols - CursorCol);
                for (var c = Cols - 1; c >= CursorCol + n; c--)
                {
                    _grid[CursorRow, c] = _grid[CursorRow, c - n];
                }
                ClearRow(CursorRow, CursorCol, CursorCol + n);
                break;
            }

            case 'L': // IL - Insert N blank lines within scroll region
                if (CursorRow >= _scrollTop && CursorRow <= _scrollBottom)
                {
                    ScrollRegionDown(CursorRow, _scrollBottom, Param(0, 1));
                }
                break;

            case 'M': // DL - Delete N lines within scroll region
                if (CursorRow >= _scrollTop && CursorRow <= _scrollBottom)
                {
                    var n = Math.Clamp(Param(0, 1), 1, _scrollBottom - CursorRow + 1);
                    for (var r = CursorRow; r <= _scrollBottom - n; r++)
                    {
                        for (var c = 0; c < Cols; c++) _grid[r, c] = _grid[r + n, c];
                    }
                    for (var r = _scrollBottom - n + 1; r <= _scrollBottom; r++) ClearRow(r, 0, Cols);
                }
                break;

            case 'S': // SU - Scroll up N lines
                ScrollRegionUp(_scrollTop, _scrollBottom, Param(0, 1));
                break;

            case 'T': // SD - Scroll down N lines
                ScrollRegionDown(_scrollTop, _scrollBottom, Param(0, 1));
                break;

            case 'r': // DECSTBM - Set scroll region
            {
                var top = Param(0, 1) - 1;
                var bot = parts.Length >= 2 ? Param(1, Rows) - 1 : Rows - 1;
                top = Math.Clamp(top, 0, Rows - 1);
                bot = Math.Clamp(bot, top, Rows - 1);
                _scrollTop = top;
                _scrollBottom = bot;
                CursorRow = 0;
                CursorCol = 0;
                break;
            }

            case 'J':
            {
                var mode = ParamZero(0, 0);
                if (mode == 2)
                {
                    FillBlank(_grid, Rows, Cols);
                }
                else if (mode == 3)
                {
                    // Clears scrollback only; the visible screen stays.
                    _scrollback.Clear();
                    ScrollOffset = 0;
                }
                else if (mode == 0)
                {
                    ClearRow(CursorRow, CursorCol, Cols);
                    for (var r = CursorRow + 1; r < Rows; r++) ClearRow(r, 0, Cols);
                }
                else if (mode == 1)
                {
                    for (var r = 0; r < CursorRow; r++) ClearRow(r, 0, Cols);
                    ClearRow(CursorRow, 0, CursorCol + 1);
                }
                break;
            }

            case 'K':
            {
                var mode = ParamZero(0, 0);
                if (mode == 0)
                {
                    ClearRow(CursorRow, CursorCol, Cols);
                }
                else if (mode == 1)
                {
                    ClearRow(CursorRow, 0, CursorCol + 1);
                }
                else if (mode == 2)
                {
                    ClearRow(CursorRow, 0, Cols);
                }
                break;
            }

            case 's':
                _savedRow = CursorRow;
                _savedCol = CursorCol;
                break;

            case 'u':
                CursorRow = Math.Clamp(_savedRow, 0, Rows - 1);
                CursorCol = Math.Clamp(_savedCol, 0, Cols - 1);
                break;
        }
    }

    private void ApplySgr(string rawParams)
    {
        if (string.IsNullOrEmpty(rawParams))
        {
            _sgr = default;
            return;
        }

        // Accept both ';' and ':' sub-parameter separators (38:2::r:g:b).
        var p = rawParams.Replace(':', ';').Split(';');
        int At(int i) => i < p.Length && int.TryParse(p[i], out var v) ? v : 0;

        for (var i = 0; i < p.Length; i++)
        {
            var code = At(i);
            switch (code)
            {
                case 0: _sgr = default; break;
                case 1: _sgr.Bold = true; break;
                case 2: _sgr.Dim = true; break;
                case 3: _sgr.Italic = true; break;
                case 4: _sgr.Underline = true; break;
                case 5: case 6: _sgr.Blink = true; break;
                case 7: _sgr.Inverse = true; break;
                case 8: _sgr.Hidden = true; break;
                case 9: _sgr.Strike = true; break;
                case 21: _sgr.Underline = true; break;
                case 22: _sgr.Bold = false; _sgr.Dim = false; break;
                case 23: _sgr.Italic = false; break;
                case 24: _sgr.Underline = false; break;
                case 25: _sgr.Blink = false; break;
                case 27: _sgr.Inverse = false; break;
                case 28: _sgr.Hidden = false; break;
                case 29: _sgr.Strike = false; break;
                case >= 30 and <= 37: case >= 90 and <= 97: _sgr.Fg = code.ToString(); break;
                case 39: _sgr.Fg = null; break;
                case >= 40 and <= 47: case >= 100 and <= 107: _sgr.Bg = code.ToString(); break;
                case 49: _sgr.Bg = null; break;
                case 38:
                case 48:
                case 58:
                {
                    string? color = null;
                    var mode = At(i + 1);
                    if (mode == 5 && i + 2 < p.Length)
                    {
                        color = $"{code};5;{At(i + 2)}";
                        i += 2;
                    }
                    else if (mode == 2)
                    {
                        // Colon form may carry an empty colorspace slot: 38:2::r:g:b -> "38;2;;r;g;b".
                        var start = i + 2;
                        if (start + 3 < p.Length && string.IsNullOrEmpty(p[start])) start++;
                        color = $"{code};2;{At(start)};{At(start + 1)};{At(start + 2)}";
                        i = start + 2;
                    }

                    if (code == 38) _sgr.Fg = color;
                    else if (code == 48) _sgr.Bg = color;
                    break;
                }
            }
        }
    }

    private void ApplyKittyKeyboardMode(string rawParams)
    {
        var op = rawParams[0];
        var body = rawParams[1..];
        if (op == '>')
        {
            var flags = int.TryParse(body.Split(';')[0], out var parsed) && parsed >= 0 ? parsed : 0;
            if (_kittyKeyboardStack.Count >= MaxKittyKeyboardStackDepth)
            {
                // Drop oldest entry when stack overflows, matching Kitty's ring-buffer behavior.
                var keep = _kittyKeyboardStack.ToArray();
                _kittyKeyboardStack.Clear();
                for (var i = keep.Length - 2; i >= 0; i--)
                {
                    _kittyKeyboardStack.Push(keep[i]);
                }
            }

            _kittyKeyboardStack.Push(flags);
        }
        else if (op == '<')
        {
            var count = int.TryParse(body.Split(';')[0], out var parsed) && parsed > 0 ? parsed : 1;
            for (var i = 0; i < count && _kittyKeyboardStack.Count > 0; i++)
            {
                _kittyKeyboardStack.Pop();
            }
        }
        else if (op == '=')
        {
            var parts = body.Split(';');
            var flags = parts.Length > 0 && int.TryParse(parts[0], out var f) && f >= 0 ? f : 0;
            var mode = parts.Length > 1 && int.TryParse(parts[1], out var m) ? m : 1;
            var current = _kittyKeyboardStack.Count > 0 ? _kittyKeyboardStack.Pop() : 0;
            var next = mode switch
            {
                2 => current | flags,
                3 => current & ~flags,
                _ => flags
            };
            _kittyKeyboardStack.Push(next);
        }
    }

    private void ApplyModifyOtherKeys(string rawParams)
    {
        var body = rawParams[1..];
        if (string.IsNullOrEmpty(body))
        {
            _modifyOtherKeys = 0;
            return;
        }

        var parts = body.Split(';');
        if (!int.TryParse(parts[0], out var resource) || resource != 4)
        {
            return;
        }

        if (parts.Length < 2 || !int.TryParse(parts[1], out var level) || level <= 0)
        {
            _modifyOtherKeys = 0;
            return;
        }

        _modifyOtherKeys = Math.Min(level, 2);
    }

    private void SetPrivateMode(string mode, bool enable)
    {
        switch (mode)
        {
            case "1":
                _appCursorKeys = enable;
                break;
            case "1004":
                _focusReporting = enable;
                break;
            case "2004":
                _bracketedPaste = enable;
                break;
            case "9001":
                _win32Input = enable;
                break;
            case "7":
                _autoWrap = enable;
                if (!enable) _wrapPending = false;
                break;
            case "25":
                CursorVisible = enable;
                break;
            case "1049":
                if (enable) EnterAlternateScreen();
                else LeaveAlternateScreen(restoreCursor: true);
                break;
            case "47":
            case "1047":
                if (enable) EnterAlternateScreen();
                else LeaveAlternateScreen(restoreCursor: false);
                break;
            case "9":
                _mouseX10 = enable;
                break;
            case "1000":
                _mouseX10 = enable;
                break;
            case "1002":
                _mouseButtonEvent = enable;
                break;
            case "1003":
                _mouseAnyEvent = enable;
                break;
            case "1006":
                MouseSgrEncoding = enable;
                break;
        }
    }

    private void EnterAlternateScreen()
    {
        if (_savedMainGrid is not null)
        {
            FillBlank(_grid, Rows, Cols);
            return;
        }

        _savedMainGrid = _grid;
        _savedMainRow = CursorRow;
        _savedMainCol = CursorCol;
        _grid = new Cell[Rows, Cols];
        FillBlank(_grid, Rows, Cols);
        _wrapPending = false;
        ScrollOffset = 0;
    }

    private void LeaveAlternateScreen(bool restoreCursor)
    {
        if (_savedMainGrid is null)
        {
            return;
        }

        _grid = _savedMainGrid;
        _savedMainGrid = null;
        if (restoreCursor)
        {
            CursorRow = Math.Clamp(_savedMainRow, 0, Rows - 1);
            CursorCol = Math.Clamp(_savedMainCol, 0, Cols - 1);
        }

        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        _wrapPending = false;
        ScrollOffset = 0;
    }

    private void ClearRow(int row, int fromCol, int toCol)
    {
        fromCol = Math.Clamp(fromCol, 0, Cols);
        toCol = Math.Clamp(toCol, 0, Cols);

        // Erasing half of a wide glyph must blank the whole glyph.
        if (fromCol > 0 && fromCol < Cols && _grid[row, fromCol].IsWideContinuation)
        {
            _grid[row, fromCol - 1] = BlankCell();
        }

        if (toCol < Cols && _grid[row, toCol].IsWideContinuation)
        {
            _grid[row, toCol] = BlankCell();
        }

        for (var c = fromCol; c < toCol; c++)
        {
            _grid[row, c] = BlankCell();
        }
    }

    private static Cell BlankCell() => new() { Text = null, Sgr = string.Empty, IsWideContinuation = false };

    private static Cell[,] CopyGrid(Cell[,] source, int oldRows, int oldCols, int rows, int cols)
    {
        var next = new Cell[rows, cols];
        FillBlank(next, rows, cols);

        var copyRows = Math.Min(oldRows, rows);
        var copyCols = Math.Min(oldCols, cols);
        for (var r = 0; r < copyRows; r++)
        {
            for (var c = 0; c < copyCols; c++)
            {
                next[r, c] = source[r, c];
            }

            // A wide glyph cut in half by the new right edge becomes a blank.
            if (copyCols > 0 && copyCols < oldCols && source[r, copyCols].IsWideContinuation)
            {
                next[r, copyCols - 1] = BlankCell();
            }
        }

        return next;
    }

    private static void FillBlank(Cell[,] grid, int rows, int cols)
    {
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                grid[r, c] = BlankCell();
            }
        }
    }

    private static bool IsZeroWidth(char c) =>
        c is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF'
        || (c >= '\uFE00' && c <= '\uFE0F')   // variation selectors
        || (c >= '\u0300' && c <= '\u036F');  // combining diacritics

    private static bool IsWideCodePoint(int cp)
    {
        return (cp >= 0x1100 && cp <= 0x115F)
            || (cp >= 0x2E80 && cp <= 0x303E)
            || (cp >= 0x3041 && cp <= 0x33FF)
            || (cp >= 0x3400 && cp <= 0x4DBF)
            || (cp >= 0x4E00 && cp <= 0x9FFF)
            || (cp >= 0xA000 && cp <= 0xA4CF)
            || (cp >= 0xAC00 && cp <= 0xD7A3)
            || (cp >= 0xF900 && cp <= 0xFAFF)
            || (cp >= 0xFE10 && cp <= 0xFE19)
            || (cp >= 0xFE30 && cp <= 0xFE6F)
            || (cp >= 0xFF00 && cp <= 0xFF60)
            || (cp >= 0xFFE0 && cp <= 0xFFE6)
            || (cp >= 0x1F300 && cp <= 0x1F64F)
            || (cp >= 0x1F900 && cp <= 0x1F9FF)
            || (cp >= 0x20000 && cp <= 0x3FFFD);
    }
}
