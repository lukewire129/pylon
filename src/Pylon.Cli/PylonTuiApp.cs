using Pylon.Core.Terminal;
using System.Runtime.InteropServices;
using System.Text;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Cli;

/// <summary>
/// Pure terminal UI (`pylon` with no args):
/// Left sidebar (Workspaces + 4-tier Agent Activity) + Right splittable terminal workspace.
/// Supports:
/// - Win32 console mouse clicks & scroll wheel
/// - Ctrl+B → v (vertical split left|right), - (horizontal split top/bottom), x (close pane)
/// - Ctrl+B → ↑/↓/←/→ (2D spatial focus across panes and sidebar)
/// - Ctrl+B → w / a (pick a workspace / agent with the arrows, Enter switches)
/// - Ctrl+B → L / Shift+L (toggle sidebar), Q (detach & exit)
/// - True 2D VT screen buffer per pane with ANSI colors, accurate cursor, and card title bars.
/// </summary>
internal static class PylonTuiApp
{
    private const int DefaultSidebarWidth = 28;
    private const int MinSidebarWidth = 18;

    // WPF DarkTheme (Monochrome Obsidian) aligned palette — subtle backgrounds, restrained accents.
    private const string BgSurface = "\x1b[48;2;16;16;19m";      // #101013 AppSurfaceColor
    private const string BgElevated = "\x1b[48;2;23;23;27m";     // #17171B AppElevatedColor
    private const string BgHover = "\x1b[48;2;29;29;34m";        // #1D1D22 AppHoverColor
    private const string FgPrimary = "\x1b[38;2;242;242;245m";   // #F2F2F5 TextPrimaryColor
    private const string FgSecondary = "\x1b[38;2;147;147;158m"; // #93939E TextSecondaryColor
    private const string FgMuted = "\x1b[38;2;94;94;105m";       // #5E5E69 TextMutedColor
    private const string FgAccent = "\x1b[38;2;228;228;231m";    // #E4E4E7 AccentPrimaryColor
    private const string FgBorder = "\x1b[38;2;45;45;53m";       // #2D2D35 AppBorderStrongColor
    private const string FgBorderFocus = "\x1b[38;2;147;147;158m";
    private const string FgBranch = "\x1b[38;2;118;134;124m";    // subtle muted sage
    private const string FgWait = "\x1b[38;2;245;158;11m";       // #F59E0B StatusWarningColor
    private const string FgReview = "\x1b[38;2;56;189;248m";     // #38BDF8 StatusInfoColor
    private const string FgRun = "\x1b[38;2;34;197;94m";         // #22C55E StatusSuccessColor
    private const string FgFail = "\x1b[38;2;239;68;68m";        // #EF4444 StatusDangerColor

    // Agent execution mode & effort semantic colors (aligned with WPF DarkTheme)
    private const string FgModeAuto = "\x1b[38;2;34;197;94m";         // #22C55E
    private const string BgModeAuto = "\x1b[48;2;19;42;29m";
    private const string FgModePlan = "\x1b[38;2;56;189;248m";        // #38BDF8
    private const string BgModePlan = "\x1b[48;2;19;38;50m";
    private const string FgModeAcceptEdits = "\x1b[38;2;167;139;250m"; // #A78BFA
    private const string BgModeAcceptEdits = "\x1b[48;2;34;29;50m";
    private const string FgModeBypass = "\x1b[38;2;248;113;113m";     // #F87171
    private const string BgModeBypass = "\x1b[48;2;48;22;26m";
    private const string FgModeDontAsk = "\x1b[38;2;245;158;11m";     // #F59E0B
    private const string BgModeDontAsk = "\x1b[48;2;47;35;17m";
    private const string FgModeReadOnly = "\x1b[38;2;45;212;191m";    // #2DD4BF
    private const string BgModeReadOnly = "\x1b[48;2;18;43;42m";
    private const string FgModeDefault = "\x1b[38;2;161;161;170m";    // #A1A1AA
    private const string BgModeDefault = "\x1b[48;2;29;29;34m";

    private const string FgEffortLow = "\x1b[38;2;147;147;158m";      // #93939E
    private const string FgEffortMedium = "\x1b[38;2;56;189;248m";    // #38BDF8
    private const string FgEffortHigh = "\x1b[38;2;245;158;11m";      // #F59E0B
    private const string FgEffortXHigh = "\x1b[38;2;251;146;60m";     // #FB923C
    private const string FgEffortMax = "\x1b[38;2;192;132;252m";      // #C084FC
    private const string FgEffortAuto = "\x1b[38;2;34;197;94m";       // #22C55E

    private enum FocusRegion
    {
        Sidebar,
        Terminal
    }

    private enum SplitAxis
    {
        None,
        Vertical,   // Left | Right (Ctrl+B → v)
        Horizontal  // Top / Bottom (Ctrl+B → -)
    }

    private sealed record SidebarEntry(
        string Section,
        string Label,
        string DotGlyph,
        string DotAnsiColor,
        string SessionKey,
        string WorkingDirectory,
        WorktreeRunStatus RunStatus,
        bool IsHeader,
        string? ResumeCommand = null,
        string? BoardKey = null,
        string? RightBadge = null,
        bool IsDetail = false,
        int Indent = 0);

    private sealed class TerminalPane
    {
        public string Title { get; }
        public string WorkingDirectory { get; set; }
        public string SessionKey { get; }
        public DaemonPowerShellSession Session { get; }
        public VtScreenBuffer Buffer { get; }

        /// <summary>proj:/wt: key of the workspace this card belongs to (shared with the WPF sidebar).</summary>
        public string? BoardKey { get; init; }

        /// <summary>What started this card's agent when it was opened beside another (kept in the layout so any screen can start it).</summary>
        public string? LaunchCommand { get; set; }

        /// <summary>Optional user-assigned pane alias within the workspace (e.g. "review", "api").</summary>
        public string? PaneName { get; set; }

        /// <summary>Agent running in this card (launch/typed command or its title; ends when the shell returns).</summary>
        public AgentPresenceTracker Presence { get; } = new(AgentPresenceTracker.DefaultPromptResetGracePeriod);
        public AgentSessionStatusTracker StatusTracker { get; } = new();
        public AgentType? ActiveAgent => Presence.ActiveAgent;
        public AgentSessionStatus SessionStatus => StatusTracker.Current;
        private int _desiredCols;
        private int _desiredRows;
        private int _sentDesiredCols;
        private int _sentDesiredRows;
        private int _effectivePtyCols;
        private int _effectivePtyRows;

        public int ContentRowsFor(int paneHeight, bool showHeader) =>
            Math.Max(1, paneHeight - (showHeader ? 1 : 0));

        public TerminalPane(string title, string workingDirectory, string sessionKey, DaemonPowerShellSession session, VtScreenBuffer buffer)
        {
            Title = title;
            WorkingDirectory = workingDirectory;
            SessionKey = sessionKey;
            Session = session;
            Buffer = buffer;
            _desiredCols = _sentDesiredCols = buffer.Cols;
            _desiredRows = _sentDesiredRows = buffer.Rows;
        }

        /// <summary>
        /// Resize the local screen model to track the TUI pane rect. When the daemon is actively constraining
        /// ConPTY to a smaller peer client (e.g. GUI mirrored alongside TUI) and we already sent this desired
        /// size, keep <see cref="Buffer"/> locked to the daemon's effective PTY size so wraps/cursors match ConPTY.
        /// </summary>
        public void ApplyLocalSize(int cols, int rows)
        {
            (cols, rows) = TuiPaneDimensions.Align(cols, rows);
            _desiredCols = cols;
            _desiredRows = rows;

            if (_effectivePtyCols > 0 && _effectivePtyRows > 0 &&
                _sentDesiredCols == cols && _sentDesiredRows == rows &&
                (_effectivePtyCols < cols || _effectivePtyRows < rows))
            {
                Buffer.Resize(_effectivePtyCols, _effectivePtyRows);
                return;
            }

            Buffer.Resize(cols, rows);
        }

        /// <summary>Align the local VT buffer with the effective ConPTY size reported by the daemon.</summary>
        public void ApplyEffectivePtySize(int cols, int rows)
        {
            if (cols <= 0 || rows <= 0)
            {
                return;
            }

            (cols, rows) = TuiPaneDimensions.Align(cols, rows);
            _effectivePtyCols = cols;
            _effectivePtyRows = rows;
            Buffer.Resize(cols, rows);
        }

        /// <summary>Record the desired size already sent during attach so we do not resend a duplicate resize.</summary>
        public void NoteSentDesiredSize(int cols, int rows)
        {
            if (cols > 0 && rows > 0)
            {
                (cols, rows) = TuiPaneDimensions.Align(cols, rows);
                _desiredCols = _sentDesiredCols = cols;
                _desiredRows = _sentDesiredRows = rows;
            }
        }

        /// <summary>Send the current desired pane size to the daemon.</summary>
        public void FlushPtySize()
        {
            if (_desiredCols == _sentDesiredCols && _desiredRows == _sentDesiredRows)
            {
                return;
            }

            _sentDesiredCols = _desiredCols;
            _sentDesiredRows = _desiredRows;
            Session.Resize(_sentDesiredCols, _sentDesiredRows);
        }

        public bool PtySizeOutOfDate => _desiredCols != _sentDesiredCols || _desiredRows != _sentDesiredRows;
    }

    private sealed class TuiTileNode
    {
        public SplitAxis Axis { get; set; } = SplitAxis.None;
        public TerminalPane? Pane { get; set; }
        public TuiTileNode? First { get; set; }
        public TuiTileNode? Second { get; set; }
        public bool IsLeaf => Axis == SplitAxis.None && Pane is not null;

        public static TuiTileNode Leaf(TerminalPane pane) => new() { Pane = pane };
    }

    /// <summary>A mouse drag over a card's text: anchor and head are screen cells inside the card's content.</summary>
    private sealed class PaneDrag
    {
        public PaneDrag(TerminalPane pane, int row, int col, bool clickWanted)
        {
            Pane = pane;
            AnchorRow = HeadRow = row;
            AnchorCol = HeadCol = col;
            ClickWanted = clickWanted;
        }

        public TerminalPane Pane { get; }
        public int AnchorRow { get; }
        public int AnchorCol { get; }
        public int HeadRow { get; set; }
        public int HeadCol { get; set; }
        public bool Moved { get; set; }
        public bool ClickWanted { get; }

        /// <summary>The selection in reading order (start before end).</summary>
        public void GetRange(out int startRow, out int startCol, out int endRow, out int endCol)
        {
            if (!Moved)
            {
                startRow = endRow = -1;
                startCol = endCol = -1;
                return;
            }

            if (AnchorRow < HeadRow || (AnchorRow == HeadRow && AnchorCol <= HeadCol))
            {
                startRow = AnchorRow; startCol = AnchorCol; endRow = HeadRow; endCol = HeadCol;
            }
            else
            {
                startRow = HeadRow; startCol = HeadCol; endRow = AnchorRow; endCol = AnchorCol;
            }
        }

        public string ExtractText(VtScreenBuffer buf)
        {
            GetRange(out var sr, out var sc, out var er, out var ec);
            if (sr < 0)
            {
                return string.Empty;
            }

            var lines = new List<string>();
            for (var r = sr; r <= er; r++)
            {
                lines.Add(buf.GetViewText(r, r == sr ? sc : 0, r == er ? ec : buf.Cols - 1));
            }

            return string.Join("\n", lines).Trim('\n');
        }
    }

    private readonly record struct PaneRect(TerminalPane Pane, int X, int Y, int Width, int Height);
    private readonly record struct SplitDivider(int X, int Y, int Length, SplitAxis Axis);

    private static void WriteNonInteractiveConsoleError()
    {
        const string message = "Pylon TUI는 대화형 콘솔(터미널) 환경에서만 실행할 수 있습니다.";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            if (Console.IsErrorRedirected)
            {
                using var stderrStream = Console.OpenStandardError();
                using var writer = new StreamWriter(stderrStream, utf8NoBom, leaveOpen: true);
                writer.WriteLine(message);
                writer.Flush();
                return;
            }

            Encoding? prevOutEnc = null;
            try
            {
                prevOutEnc = Console.OutputEncoding;
                Console.OutputEncoding = utf8NoBom;
            }
            catch (IOException)
            {
                using var stderrStream = Console.OpenStandardError();
                using var writer = new StreamWriter(stderrStream, utf8NoBom, leaveOpen: true);
                writer.WriteLine(message);
                writer.Flush();
                return;
            }

            try
            {
                Console.Error.WriteLine(message);
            }
            finally
            {
                if (prevOutEnc is not null)
                {
                    try { Console.OutputEncoding = prevOutEnc; } catch { }
                }
            }
        }
        catch
        {
            // Broken/closed stderr pipe or detached process with no stderr handle.
        }
    }

    public static async Task<int> RunAsync()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            WriteNonInteractiveConsoleError();
            return 1;
        }

        Encoding prevOutEnc;
        Encoding prevInEnc;
        bool prevTreatCtrlC;
        try
        {
            prevOutEnc = Console.OutputEncoding;
            prevInEnc = Console.InputEncoding;
            prevTreatCtrlC = Console.TreatControlCAsInput;
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.TreatControlCAsInput = true;
        }
        catch (IOException)
        {
            WriteNonInteractiveConsoleError();
            return 1;
        }

        var consoleScope = Win32Console.EnterRawMouseAndVtMode();

        try
        {
            // Keep ~/.pylon/hooks/pylon-hook.ps1 and any installed agent hook configs up to date in TUI mode.
            new PylonPluginInstallerService().EnsureInstalledHooksUpToDate();
        }
        catch
        {
            // Non-fatal if hook directory or agent config is read-only.
        }

        var stateStore = new JsonAppStateStore();
        var daemonFactory = new DaemonPowerShellSessionFactory();

        var entries = new List<SidebarEntry>();
        // Review state lives in state.json (shared with the WPF app). Keys we just reviewed are hidden
        // right away until that write comes back to us through the file.
        var locallyReviewed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyCollection<ProjectModel> knownProjects = [];
        IReadOnlyCollection<WorktreeModel> knownWorktrees = [];

        // Shared with the WPF app: whichever starts next reopens this workspace.
        void RecordLastView(string? boardKey)
        {
            var (wtId, projId) = AgentActivityBoard.ParseKey(boardKey);
            if (wtId is not null)
            {
                projId = knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase))?.ProjectId;
            }

            if (projId is not null)
            {
                var (p, w) = (projId, wtId);
                _ = Task.Run(() => LastViewStore.Write(p, w, "tui"));
            }
        }
        var reviewLock = new object();

        void MarkReviewed(string? boardKey)
        {
            if (string.IsNullOrWhiteSpace(boardKey)) return;
            lock (reviewLock)
            {
                locallyReviewed[boardKey] = Environment.TickCount64;
            }

            var (wtId, projId) = AgentActivityBoard.ParseKey(boardKey);
            _ = Task.Run(async () =>
            {
                await AgentReviewNotifier.NotifyReviewedAsync(wtId, projId);
                await ReloadEntriesAsync();
            });
        }

        var selectedIndex = 0;
        // Sidebar = workspaces (top) / agents (bottom), split 5:5 by default; both the horizontal
        // section divider and the vertical sidebar edge are draggable.
        var sidebarWidth = DefaultSidebarWidth;
        var sidebarSplitRatio = 0.5;
        var draggingSidebarDivider = false;
        var draggingSidebarWidth = false;
        var agentRunCount = 0;
        var agentWaitCount = 0;
        var agentReviewCount = 0;
        var automationRunningCount = 0;
        var automationApprovalCount = 0;
        var terminalScrollSpeed = TerminalWheel.NormalizeSpeed(stateStore.Load()?.Ui?.TerminalScrollSpeed);
        // Text selection by dragging inside a card: highlighted while dragging, copied on mouse-up, and the
        // highlight + "복사되었습니다." toast stay for a moment afterwards.
        PaneDrag? paneDrag = null;   // drag in progress
        PaneDrag? selView = null;    // selection currently highlighted
        TerminalPane? toastPane = null;
        var toastUntil = 0L;
        var wsScroll = 0;
        var agentScroll = 0;
        var showSidebar = true;
        var focus = FocusRegion.Sidebar;
        var prefixActive = false;
        ImeModeSwitcher.Saved? prefixImeRestore = null; // IME mode to restore when the Ctrl+B prefix ends

        // Ctrl+B w / a: the arrow keys move the sidebar selection through workspaces ("ws") or agents ("agent");
        // Enter switches to the selected one, Esc (or any other key) leaves everything as it was. Nothing is opened
        // on the way: passing over a workspace must not start its terminal, resume its agent or mark it seen.
        string? navSection = null;
        List<string> navKeys = [];
        var navIndex = -1;
        var navStartIndex = -1;       // selection to put back when the walk is cancelled
        var navHidSidebar = false;    // the sidebar was hidden and is shown only for the walk

        // Right-click menu on a sidebar entry.
        (int X, int Y, List<(string Label, Action Run)> Items, int Selected)? contextMenu = null;
        // Ctrl+B , : inline rename of the focused pane alias (addressable as project/pane).
        TerminalPane? renamingPane = null;
        var renameBuffer = new StringBuilder();
        // Startup overlay listing detached daemon sessions (ClientCount == 0) so the user can attach or kill them.
        (List<DaemonSessionInfo> Sessions, int Selected)? detachedOverlay = null;

        TuiTileNode? rootTile = null;
        TerminalPane? focusedPane = null;

        // The cards of the workspace on screen are also written to ~/.pylon/layouts.json (key = the workspace's board
        // key), so `pylon card open` and the desktop app place cards in the same layout.
        var layoutStore = new WorkspaceLayoutStore();
        string? layoutKey = null;
        var splitCounter = 0;
        var renderLock = new object();
        var dirty = true;
        var isRefreshing = 0;
        var screenPainter = new TuiIncrementalPainter();

        (int TopH, int DividerRow, int BottomStart, int BottomH) SidebarSplit(int bodyHeight)
        {
            var topH = (int)Math.Round(bodyHeight * sidebarSplitRatio);
            topH = Math.Clamp(topH, Math.Min(2, bodyHeight), Math.Max(Math.Min(2, bodyHeight), bodyHeight - 3));
            var dividerRow = topH;
            var bottomStart = dividerRow + 1;
            return (topH, dividerRow, bottomStart, Math.Max(0, bodyHeight - bottomStart));
        }

        // Maps a sidebar row to an index in `entries` (-1 for the divider / empty rows).
        int SidebarEntryIndexAtRow(List<SidebarEntry> list, int row, int bodyHeight)
        {
            var (topH, dividerRow, bottomStart, bottomH) = SidebarSplit(bodyHeight);
            if (row < topH)
            {
                var n = wsScroll + row;
                var count = 0;
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].Section != "ws") continue;
                    if (count++ == n) return i;
                }
                return -1;
            }

            if (row == dividerRow || row >= bottomStart + bottomH)
            {
                return -1;
            }

            var m = agentScroll + (row - bottomStart);
            var c = 0;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Section != "agent") continue;
                if (c++ == m) return i;
            }
            return -1;
        }

        void GetWorkspaceBounds(out int wsX, out int wsY, out int wsW, out int wsH, out int leftW, out int bodyHeight)
        {
            var width = Math.Max(30, Console.WindowWidth);
            var height = Math.Max(8, Console.WindowHeight);
            // Bottom frame reserves 2 rows: horizontal divider (bodyHeight) + status bar (bodyHeight + 1).
            bodyHeight = Math.Max(4, height - 2);
            var maxSidebarW = Math.Clamp(width / 2, MinSidebarWidth, Math.Max(MinSidebarWidth, width - 20));
            leftW = showSidebar ? Math.Clamp(sidebarWidth, Math.Min(MinSidebarWidth, maxSidebarW), maxSidebarW) : 0;
            wsX = showSidebar ? leftW + 1 : 0; // 0-based column after vertical divider
            wsY = 0;
            wsW = Math.Max(12, width - wsX);
            wsH = bodyHeight;
        }

        List<PaneRect> ComputeLayout(TuiTileNode? node, int x, int y, int w, int h, List<SplitDivider>? dividers = null)
        {
            var result = new List<PaneRect>();
            if (node is null || w <= 0 || h <= 0)
            {
                return result;
            }

            if (node.IsLeaf && node.Pane is not null)
            {
                result.Add(new PaneRect(node.Pane, x, y, w, h));
                return result;
            }

            if (node.Axis == SplitAxis.Vertical)
            {
                var firstW = Math.Clamp((w - 1) / 2, 1, Math.Max(1, w - 2));
                var secondW = Math.Max(1, w - firstW - 1);
                dividers?.Add(new SplitDivider(x + firstW, y, h, SplitAxis.Vertical));
                result.AddRange(ComputeLayout(node.First, x, y, firstW, h, dividers));
                result.AddRange(ComputeLayout(node.Second, x + firstW + 1, y, secondW, h, dividers));
            }
            else if (node.Axis == SplitAxis.Horizontal)
            {
                var firstH = Math.Clamp((h - 1) / 2, 2, Math.Max(2, h - 3));
                var secondH = Math.Max(2, h - firstH - 1);
                dividers?.Add(new SplitDivider(x, y + firstH, w, SplitAxis.Horizontal));
                result.AddRange(ComputeLayout(node.First, x, y, w, firstH, dividers));
                result.AddRange(ComputeLayout(node.Second, x, y + firstH + 1, w, secondH, dividers));
            }

            return result;
        }

        var ptyResizeCoalescer = new TuiPtyResizeCoalescer();

        void FlushPendingPtySizes()
        {
            List<TerminalPane> panes;
            lock (renderLock)
            {
                panes = EnumeratePanes(rootTile).ToList();
            }

            foreach (var pane in panes)
            {
                pane.FlushPtySize();
            }
        }

        bool IsMultiPaneLocked() => rootTile is not null && !rootTile.IsLeaf;

        void SyncAllPaneSizes(bool flushPtyNow = true)
        {
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            lock (renderLock)
            {
                var rects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
                var showHeader = rects.Count > 1;
                foreach (var pr in rects)
                {
                    // Single pane hides the top header bar; split panes show a 1-row tab header.
                    pr.Pane.ApplyLocalSize(pr.Width, pr.Pane.ContentRowsFor(pr.Height, showHeader));
                }
            }

            if (flushPtyNow)
            {
                FlushPendingPtySizes();
            }
            else
            {
                ptyResizeCoalescer.NoteLocalResize(Environment.TickCount64);
            }
        }

        // Wheel over a card scrolls THAT card only: forwarded to the app when it tracks the mouse
        // (Claude Code/Codex fullscreen TUIs), arrow keys on an alternate screen without mouse mode,
        // otherwise the card's own scrollback.
        async Task ScrollPaneAsync(PaneRect pr, int mouseX, int mouseY, int notches)
        {
            var pane = pr.Pane;
            string? forward = null;
            lock (renderLock)
            {
                var buf = pane.Buffer;
                var up = notches > 0;
                var count = Math.Clamp(Math.Abs(notches), 1, 10);
                if (buf.MouseTrackingEnabled)
                {
                    var headerRows = IsMultiPaneLocked() ? 1 : 0;
                    var col = Math.Clamp(mouseX - pr.X + 1, 1, buf.Cols);
                    var row = Math.Clamp(mouseY - pr.Y - headerRows + 1, 1, buf.Rows);
                    forward = TerminalWheel.MouseReports(up, col, row, count, buf.MouseSgrEncoding, terminalScrollSpeed);
                }
                else if (buf.IsAlternateScreen)
                {
                    forward = TerminalWheel.AlternateScreenArrows(up, count, buf.AppCursorKeys, terminalScrollSpeed);
                }
                else if (buf.ScrollViewport(TerminalWheel.ScrollbackDelta(up ? count : -count, terminalScrollSpeed)))
                {
                    dirty = true;
                }
            }

            if (forward is not null)
            {
                await pane.Session.SendInputAsync(forward);
            }
        }

        // Left click inside a card's content (row 0 of the rect is the tab header only in multi-pane mode).
        // Only the live screen is clickable; a scrolled-back view shows rows that no longer match what the app draws.
        async Task ClickInPaneAsync(PaneRect pr, int mouseX, int mouseY, bool ctrl)
        {
            var pane = pr.Pane;
            string? keys = null;
            string? open = null;
            lock (renderLock)
            {
                var buf = pane.Buffer;
                var headerRows = IsMultiPaneLocked() ? 1 : 0;
                var col = mouseX - pr.X;
                var row = mouseY - pr.Y - headerRows;
                if (buf.ScrollOffset != 0 || col < 0 || row < 0 || col >= buf.Cols || row >= buf.Rows)
                {
                    return;
                }

                if (buf.MouseTrackingEnabled)
                {
                    keys = buf.MouseSgrEncoding
                        ? $"\x1b[<0;{col + 1};{row + 1}M\x1b[<0;{col + 1};{row + 1}m"
                        : $"\x1b[M{(char)32}{(char)(32 + Math.Min(col + 1, 223))}{(char)(32 + Math.Min(row + 1, 223))}" +
                          $"\x1b[M{(char)35}{(char)(32 + Math.Min(col + 1, 223))}{(char)(32 + Math.Min(row + 1, 223))}";
                }
                else if (ctrl)
                {
                    if (TerminalLinks.FindAt(buf, row, col) is { } link)
                    {
                        open = TerminalLinks.ToOpenTarget(link, pane.WorkingDirectory);
                    }
                }
                else
                {
                    keys = TerminalClick.KeysFor(buf, row, col);
                }
            }

            if (open is not null)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(open) { UseShellExecute = true });
                }
                catch (Exception)
                {
                    // No handler for this target: nothing to do for a click.
                }
            }
            else if (keys is not null)
            {
                await pane.Session.SendInputAsync(keys);
            }
        }

        TerminalPane CreatePane(string title, string workingDir, string sessionKey, int cols, int rows, string? startupCommand = null, string? boardKey = null)
        {
            (cols, rows) = TuiPaneDimensions.Align(cols, rows);
            var buf = new VtScreenBuffer(cols, rows);

            // Same identity the WPF terminal tabs give their shells, so agent hooks record this run
            // against the exact worktree (not just a best-effort cwd match).
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PYLON_SESSION"] = "1"
            };
            if (boardKey is not null && boardKey.StartsWith("wt:", StringComparison.OrdinalIgnoreCase))
            {
                env["PYLON_WORKTREE_ID"] = boardKey[3..];
            }

            var session = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                workingDir,
                env,
                StartupCommand: startupCommand,
                InitialCols: buf.Cols,
                InitialRows: buf.Rows,
                SessionKey: sessionKey));

            var pane = new TerminalPane(title, workingDir, sessionKey, session, buf) { BoardKey = boardKey };
            if (PylonNestedSessionGuard.IsSelfSessionAttach(sessionKey))
            {
                buf.Feed($"\r\n[Pylon] Skipped attaching to current terminal session '{sessionKey}' to prevent a recursive loop.\r\n");
                return pane;
            }

            // Hold output until Start() returns so the attach replay is fed at the snapshot's dimensions
            // and any live post-attach output (from ReadLoopAsync) is fed separately at the effective PTY size.
            var attachReady = false;
            var sawInitialReplay = false;
            string? initialReplay = null;
            var heldLiveOutput = new StringBuilder();

            void ApplyPaneOutput(string chunk, bool allowTerminalReplies = true)
            {
                var before = pane.ActiveAgent;
                pane.Presence.OnOutput(chunk);
                var agentChanged = before != pane.ActiveAgent;

                var oscCwd = TerminalTranscriptBuffer.TryExtractOscWorkingDirectory(chunk);
                string? promptCwd;
                List<string>? replies = null;
                lock (renderLock)
                {
                    if (allowTerminalReplies)
                    {
                        pane.Buffer.Feed(chunk, reply => (replies ??= []).Add(reply));
                    }
                    else
                    {
                        pane.Buffer.Feed(chunk);
                    }

                    promptCwd = oscCwd is null ? pane.Buffer.ShellPromptFolder() : null;
                    pane.StatusTracker.UpdateFromScreen(pane.Buffer, pane.ActiveAgent, pane.WorkingDirectory);
                    dirty = true;
                }

                if (replies is { Count: > 0 })
                {
                    var replyPayload = string.Concat(replies);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await pane.Session.SendInputAsync(replyPayload);
                        }
                        catch
                        {
                            // Ignore transient pipe/shutdown races on synthetic capability replies.
                        }
                    });
                }

                var effectiveCwd = oscCwd ?? promptCwd;
                if (!string.IsNullOrWhiteSpace(effectiveCwd) &&
                    !string.Equals(effectiveCwd, pane.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(effectiveCwd))
                {
                    pane.WorkingDirectory = effectiveCwd;
                }

                if (agentChanged)
                {
                    _ = Task.Run(ReloadEntriesAsync);
                }
            }

            session.OutputReceived += (_, chunk) =>
            {
                if (string.IsNullOrEmpty(chunk)) return;

                lock (renderLock)
                {
                    if (!attachReady)
                    {
                        if (!sawInitialReplay && session.WasReattached)
                        {
                            sawInitialReplay = true;
                            initialReplay = chunk;
                        }
                        else
                        {
                            heldLiveOutput.Append(chunk);
                        }
                        return;
                    }
                }

                ApplyPaneOutput(chunk);
            };

            session.EffectiveSizeChanged += (_, size) =>
            {
                lock (renderLock)
                {
                    pane.ApplyEffectivePtySize(size.Cols, size.Rows);
                    dirty = true;
                }
            };

            session.Start();

            string? replay;
            lock (renderLock)
            {
                var (snapCols, snapRows) = TuiPaneDimensions.SizeForSnapshot(cols, rows, session.SnapshotCols, session.SnapshotRows);
                if (session.SnapshotCols > 0 && session.SnapshotRows > 0)
                {
                    pane.Buffer.Resize(snapCols, snapRows);
                }

                replay = initialReplay;
                initialReplay = null;
            }

            if (!string.IsNullOrEmpty(replay))
            {
                ApplyPaneOutput(replay, allowTerminalReplies: false);
            }

            string leftover;
            var sizeChangedOnAttach = false;
            lock (renderLock)
            {
                leftover = heldLiveOutput.ToString();
                heldLiveOutput.Clear();

                pane.NoteSentDesiredSize(cols, rows);
                if (session.EffectiveCols > 0 && session.EffectiveRows > 0)
                {
                    pane.ApplyEffectivePtySize(session.EffectiveCols, session.EffectiveRows);
                    if (session.SnapshotCols > 0 && session.SnapshotRows > 0)
                    {
                        sizeChangedOnAttach =
                            TuiPaneDimensions.ClampCols(session.EffectiveCols) != TuiPaneDimensions.ClampCols(session.SnapshotCols) ||
                            TuiPaneDimensions.ClampRows(session.EffectiveRows) != TuiPaneDimensions.ClampRows(session.SnapshotRows);
                    }
                }
                else
                {
                    pane.ApplyLocalSize(cols, rows);
                }

                attachReady = true;
                dirty = true;
            }

            if (leftover.Length > 0)
            {
                ApplyPaneOutput(leftover);
            }

            pane.FlushPtySize();
            if (session.WasReattached && !sizeChangedOnAttach)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(80);
                    if (session.IsRunning)
                    {
                        session.RequestRedraw();
                    }
                });
            }
            if (!session.WasReattached)
            {
                pane.Presence.OnLaunchCommand(startupCommand);
                pane.StatusTracker.OnLaunchCommand(startupCommand);
                pane.StatusTracker.SetActiveAgent(pane.ActiveAgent, pane.WorkingDirectory);
            }
            else if (!pane.ActiveAgent.HasValue &&
                     !string.IsNullOrWhiteSpace(session.InitialActiveAgent) &&
                     AgentTypeMetadata.TryParseAgentType(session.InitialActiveAgent, out var daemonAgent))
            {
                pane.Presence.OnHookAgent(daemonAgent);
                pane.StatusTracker.SetActiveAgent(pane.ActiveAgent, pane.WorkingDirectory);
            }
            else if (pane.ActiveAgent.HasValue)
            {
                pane.StatusTracker.SetActiveAgent(pane.ActiveAgent, pane.WorkingDirectory);
            }

            if (!string.IsNullOrWhiteSpace(startupCommand))
            {
                _ = ResumeIfReattachedToIdleShellAsync(pane, startupCommand);
            }

            return pane;
        }

        // The daemon ignores StartupCommand when the session key already exists (it just re-attaches).
        // If what we re-attached to is an idle shell (agent already exited), run the resume ourselves;
        // if an agent is still running there, leave it alone.
        async Task ResumeIfReattachedToIdleShellAsync(TerminalPane pane, string resumeCommand)
        {
            try
            {
                var deadline = Environment.TickCount64 + 5000;
                while (!pane.Session.IsRunning && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(50);
                }

                // Let the replay + resize redraw land before inspecting the screen.
                await Task.Delay(700);
                if (!pane.Session.IsRunning || !pane.Session.WasReattached)
                {
                    return;
                }

                bool idleShell;
                lock (renderLock)
                {
                    idleShell = pane.ActiveAgent is null && pane.Buffer.IsAtShellPrompt();
                }

                if (idleShell)
                {
                    pane.Presence.OnLaunchCommand(resumeCommand);
                    pane.StatusTracker.OnLaunchCommand(resumeCommand);
                    pane.StatusTracker.SetActiveAgent(pane.ActiveAgent, pane.WorkingDirectory);
                    await pane.Session.SendInputAsync(resumeCommand + "\r");
                }
            }
            catch
            {
                // Pane closed while checking.
            }
        }

        // Reopen the workspace last viewed here or in the WPF app, with every terminal already running
        // for it (its WPF tabs, earlier splits) laid out as cards.
        async Task RestoreLastViewAsync()
        {
            try
            {
                var last = LastViewStore.Read();
                if (last is null) return;

                var keys = new List<string>();
                if (!string.IsNullOrWhiteSpace(last.WorktreeId)) keys.Add(AgentActivityBoard.WorktreeKey(last.WorktreeId));
                keys.Add(AgentActivityBoard.ProjectKey(last.ProjectId));

                SidebarEntry? entry = null;
                string? boardKey = null;
                lock (renderLock)
                {
                    foreach (var key in keys)
                    {
                        var idx = entries.FindIndex(e => !e.IsHeader && e.Section == "ws" &&
                                                         string.Equals(e.BoardKey, key, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            selectedIndex = idx;
                            entry = entries[idx];
                            boardKey = key;
                            break;
                        }
                    }
                }

                if (entry is null || boardKey is null) return;

                AttachEntry(entry);

                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 500);
                HashSet<string> onScreen;
                lock (renderLock)
                {
                    onScreen = new HashSet<string>(EnumeratePanes(rootTile).Select(p => p.SessionKey), StringComparer.OrdinalIgnoreCase);
                }

                // Only terminals the restored layout does not show yet; one already on screen would get a second card.
                var others = sessions
                    .Where(s => s.IsRunning &&
                                !onScreen.Contains(s.SessionKey) &&
                                string.Equals(AgentActivityBoard.ResolveBoardKeyForDirectory(s.WorkingDirectory, knownProjects, knownWorktrees), boardKey, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.CreatedAt)
                    .Take(3)
                    .ToList();

                var mainPane = focusedPane;
                var axis = SplitAxis.Vertical;
                foreach (var session in others)
                {
                    SplitFocusedPane(axis, session);
                    axis = axis == SplitAxis.Vertical ? SplitAxis.Horizontal : SplitAxis.Vertical;
                }

                lock (renderLock)
                {
                    if (mainPane is not null) focusedPane = mainPane;
                    focus = FocusRegion.Terminal;
                    dirty = true;
                }
            }
            catch
            {
                // Start on the plain sidebar if anything about the hint is stale.
            }
        }

        void OpenContextMenu(SidebarEntry entry, int mouseX, int mouseY)
        {
            var items = new List<(string Label, Action Run)>
            {
                ("터미널 열기", () => AttachEntry(entry))
            };

            contextMenu = (mouseX, mouseY, items, 0);
            dirty = true;
        }

        void DetachAllPanes(TuiTileNode? node)
        {
            if (node is null) return;
            if (node.IsLeaf && node.Pane is not null)
            {
                node.Pane.Session.Detach();
                return;
            }
            DetachAllPanes(node.First);
            DetachAllPanes(node.Second);
        }

        TuiTileNode? FindLeafNode(TuiTileNode? node, TerminalPane target)
        {
            if (node is null) return null;
            if (node.IsLeaf) return ReferenceEquals(node.Pane, target) ? node : null;
            return FindLeafNode(node.First, target) ?? FindLeafNode(node.Second, target);
        }

        // Layout only: the caller decides whether the removed card's session ends or stays in the daemon.
        bool RemoveLeaf(ref TuiTileNode? node, TerminalPane target, out TerminalPane? fallbackFocus)
        {
            fallbackFocus = null;
            if (node is null) return false;
            if (node.IsLeaf)
            {
                if (ReferenceEquals(node.Pane, target))
                {
                    node = null;
                    return true;
                }
                return false;
            }

            if (node.First is { IsLeaf: true } f && ReferenceEquals(f.Pane, target))
            {
                node = node.Second;
                fallbackFocus = FirstLeafPane(node);
                return true;
            }

            if (node.Second is { IsLeaf: true } s && ReferenceEquals(s.Pane, target))
            {
                node = node.First;
                fallbackFocus = FirstLeafPane(node);
                return true;
            }

            var firstChild = node.First;
            if (RemoveLeaf(ref firstChild, target, out fallbackFocus))
            {
                node.First = firstChild;
                return true;
            }

            var secondChild = node.Second;
            if (RemoveLeaf(ref secondChild, target, out fallbackFocus))
            {
                node.Second = secondChild;
                return true;
            }

            return false;
        }

        IEnumerable<TerminalPane> EnumeratePanes(TuiTileNode? node)
        {
            if (node is null) yield break;
            if (node.IsLeaf)
            {
                if (node.Pane is not null) yield return node.Pane;
                yield break;
            }

            foreach (var p in EnumeratePanes(node.First)) yield return p;
            foreach (var p in EnumeratePanes(node.Second)) yield return p;
        }

        TerminalPane? FirstLeafPane(TuiTileNode? node)
        {
            if (node is null) return null;
            if (node.IsLeaf) return node.Pane;
            return FirstLeafPane(node.First) ?? FirstLeafPane(node.Second);
        }

        LayoutNode? TileToLayout(TuiTileNode? node)
        {
            if (node is null) return null;
            if (node.IsLeaf && node.Pane is { } p)
            {
                return LayoutNode.Slot(p.SessionKey, p.Title, p.WorkingDirectory,
                    AgentActivityBoard.ParseKey(p.BoardKey).WorktreeId, p.LaunchCommand, p.PaneName);
            }

            var first = TileToLayout(node.First);
            var second = TileToLayout(node.Second);
            if (first is null) return second;
            if (second is null) return first;
            return LayoutNode.Join(node.Axis == SplitAxis.Vertical ? LayoutNode.Row : LayoutNode.Column, first, second);
        }

        // Shape + sessions only (titles and sizes do not matter when deciding whether the screen is up to date).
        static string LayoutSignature(LayoutNode? n) => n is null
            ? string.Empty
            : n.IsSplit
                ? $"{n.Split![0]}({LayoutSignature(n.First)},{LayoutSignature(n.Second)})"
                : (n.SessionKey ?? "_").ToLowerInvariant();

        // The cards on screen, as the workspace's layout.
        void SaveLayout(bool syncPaneNames = false)
        {
            var key = layoutKey;
            if (key is null) return;
            LayoutNode? snapshot;
            lock (renderLock)
            {
                snapshot = TileToLayout(rootTile);
            }

            try
            {
                // Same cards in the same places: keep what is saved (the app's split sizes ride along in it),
                // copying updated pane aliases onto the existing tree when requested.
                layoutStore.Update(key, old =>
                {
                    if (old is not null && snapshot is not null &&
                        WorkspaceLayoutOps.Signature(old) == WorkspaceLayoutOps.Signature(snapshot))
                    {
                        if (!syncPaneNames)
                        {
                            return old;
                        }

                        var copy = old.Clone();
                        var namesByKey = snapshot.Slots()
                            .Where(s => !string.IsNullOrWhiteSpace(s.SessionKey))
                            .ToDictionary(s => s.SessionKey!, s => s.PaneName, StringComparer.OrdinalIgnoreCase);
                        foreach (var slot in copy.Slots())
                        {
                            if (!string.IsNullOrWhiteSpace(slot.SessionKey) &&
                                namesByKey.TryGetValue(slot.SessionKey, out var name))
                            {
                                slot.PaneName = name;
                            }
                        }

                        return copy;
                    }

                    return snapshot;
                });
            }
            catch (IOException)
            {
                // Another process holds the file; the next change writes it again.
            }
        }

        // The workspace's saved layout, drawn: cards already on screen stay, new slots get a card (started with the
        // slot's launch command when its session does not exist yet), cards no longer in the layout let go.
        // Returns false when there was nothing to draw or the screen already matches.
        bool ApplySavedLayout(out bool retryLater)
        {
            retryLater = false;
            var key = layoutKey;
            if (key is null) return false;

            LayoutNode? saved;
            try
            {
                saved = layoutStore.Load(key);
            }
            catch (IOException)
            {
                retryLater = true;
                return false;
            }

            if (saved is null) return false;

            string current;
            List<TerminalPane> have;
            lock (renderLock)
            {
                current = LayoutSignature(TileToLayout(rootTile));
                have = EnumeratePanes(rootTile).ToList();
            }

            if (LayoutSignature(saved) == current)
            {
                var namesByKey = saved.Slots()
                    .Where(s => !string.IsNullOrWhiteSpace(s.SessionKey))
                    .ToDictionary(s => s.SessionKey!, s => DaemonSessionResolver.NormalizePaneName(s.PaneName), StringComparer.OrdinalIgnoreCase);
                var nameChanged = false;
                lock (renderLock)
                {
                    foreach (var p in have)
                    {
                        if (namesByKey.TryGetValue(p.SessionKey, out var nextName) &&
                            !string.Equals(p.PaneName, nextName, StringComparison.Ordinal))
                        {
                            p.PaneName = nextName;
                            nameChanged = true;
                        }
                    }

                    if (nameChanged)
                    {
                        dirty = true;
                    }
                }

                return nameChanged;
            }

            GetWorkspaceBounds(out _, out _, out var wsW, out var wsH, out _, out _);
            var panes = new Dictionary<string, TerminalPane>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in have) panes.TryAdd(p.SessionKey, p);
            var fallbackDir = have.FirstOrDefault()?.WorkingDirectory ?? Environment.CurrentDirectory;

            var used = new HashSet<TerminalPane>();
            TuiTileNode? Build(LayoutNode n)
            {
                if (n.IsSplit)
                {
                    var first = Build(n.First!);
                    var second = Build(n.Second!);
                    if (first is null) return second;
                    if (second is null) return first;
                    return new TuiTileNode
                    {
                        Axis = n.Split == LayoutNode.Row ? SplitAxis.Vertical : SplitAxis.Horizontal,
                        First = first,
                        Second = second
                    };
                }

                if (string.IsNullOrWhiteSpace(n.SessionKey)) return null;
                if (panes.TryGetValue(n.SessionKey, out var shown) && used.Contains(shown)) return null; // a session twice: its first place
                if (!panes.TryGetValue(n.SessionKey, out var pane))
                {
                    pane = CreatePane(n.Title ?? n.SessionKey, n.WorkingDirectory ?? fallbackDir, n.SessionKey,
                        Math.Max(TuiPaneDimensions.MinCols, (wsW - 1) / 2), Math.Max(TuiPaneDimensions.MinRows, (wsH - 1) / 2 - 1), n.LaunchCommand, key);
                    pane.LaunchCommand = n.LaunchCommand;
                    panes[n.SessionKey] = pane;
                }

                pane.PaneName = DaemonSessionResolver.NormalizePaneName(n.PaneName);
                used.Add(pane);
                return TuiTileNode.Leaf(pane);
            }

            var next = Build(saved);
            if (next is null) return false;

            lock (renderLock)
            {
                rootTile = next;
                foreach (var gone in have.Where(p => !used.Contains(p)))
                {
                    gone.Session.Detach();
                }

                if (focusedPane is null || !used.Contains(focusedPane))
                {
                    focusedPane = FirstLeafPane(rootTile);
                }
            }

            SyncAllPaneSizes();
            dirty = true;
            return true;
        }

        void SplitFocusedPane(SplitAxis axis, DaemonSessionInfo? existingSession = null)
        {
            if (focusedPane is null || rootTile is null)
            {
                return;
            }

            var targetNode = FindLeafNode(rootTile, focusedPane);
            if (targetNode is null)
            {
                return;
            }

            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            var existingRects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
            var curRect = existingRects.FirstOrDefault(r => ReferenceEquals(r.Pane, focusedPane));
            var newCols = axis == SplitAxis.Vertical ? Math.Max(TuiPaneDimensions.MinCols, (curRect.Width - 1) / 2) : Math.Max(TuiPaneDimensions.MinCols, curRect.Width);
            var newRows = axis == SplitAxis.Horizontal ? Math.Max(TuiPaneDimensions.MinRows, (curRect.Height - 1) / 2 - 1) : Math.Max(TuiPaneDimensions.MinRows, curRect.Height - 1);

            splitCounter++;
            TerminalPane newPane;
            if (existingSession is not null)
            {
                // Mirror a terminal that's already open for this workspace (a WPF tab, an earlier split…).
                var label = existingSession.ActiveAgent ?? existingSession.ShellDisplayName;
                newPane = CreatePane($"{focusedPane.Title} · {label}", existingSession.WorkingDirectory, existingSession.SessionKey, newCols, newRows, boardKey: focusedPane.BoardKey);
            }
            else
            {
                string? promptDir;
                lock (renderLock)
                {
                    promptDir = focusedPane.Buffer.ShellPromptFolder();
                }

                var targetDir = !string.IsNullOrWhiteSpace(promptDir) && Directory.Exists(promptDir)
                    ? promptDir
                    : focusedPane.WorkingDirectory;
                // The counter starts over with every run, so skip keys a card of this layout (here or in the app) holds.
                HashSet<string> taken;
                lock (renderLock)
                {
                    taken = new HashSet<string>(EnumeratePanes(rootTile).Select(p => p.SessionKey), StringComparer.OrdinalIgnoreCase);
                }

                var splitKey = $"{focusedPane.SessionKey}:split:{splitCounter}";
                while (taken.Contains(splitKey))
                {
                    splitKey = $"{focusedPane.SessionKey}:split:{++splitCounter}";
                }
                newPane = CreatePane($"{focusedPane.Title} #{splitCounter + 1}", targetDir, splitKey, newCols, newRows, boardKey: focusedPane.BoardKey);
            }

            lock (renderLock)
            {
                var originalPane = targetNode.Pane!;
                targetNode.Pane = null;
                targetNode.Axis = axis;
                targetNode.First = TuiTileNode.Leaf(originalPane);
                targetNode.Second = TuiTileNode.Leaf(newPane);
                focusedPane = newPane;
                focus = FocusRegion.Terminal;
            }

            SyncAllPaneSizes();
            dirty = true;
            SaveLayout();
        }

        // Another card next to `origin`, on the side `zone` names. The person's focus stays where it was.
        TerminalPane? OpenPaneBeside(TerminalPane origin, TileDropZone zone, string title, string? startupCommand)
        {
            var axis = zone is TileDropZone.Left or TileDropZone.Right ? SplitAxis.Vertical : SplitAxis.Horizontal;
            var newFirst = zone is TileDropZone.Left or TileDropZone.Top;

            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            PaneRect curRect;
            string? originPromptDir;
            lock (renderLock)
            {
                curRect = ComputeLayout(rootTile, wsX, wsY, wsW, wsH).FirstOrDefault(r => ReferenceEquals(r.Pane, origin));
                originPromptDir = origin.Buffer.ShellPromptFolder();
            }

            var originDir = !string.IsNullOrWhiteSpace(originPromptDir) && Directory.Exists(originPromptDir)
                ? originPromptDir
                : origin.WorkingDirectory;
            var newCols = axis == SplitAxis.Vertical ? Math.Max(TuiPaneDimensions.MinCols, (curRect.Width - 1) / 2) : Math.Max(TuiPaneDimensions.MinCols, curRect.Width);
            var newRows = axis == SplitAxis.Horizontal ? Math.Max(TuiPaneDimensions.MinRows, (curRect.Height - 1) / 2 - 1) : Math.Max(TuiPaneDimensions.MinRows, curRect.Height - 1);
            var pane = CreatePane(title, originDir, $"card:{Guid.NewGuid():N}", newCols, newRows, startupCommand, origin.BoardKey);
            pane.LaunchCommand = startupCommand;

            lock (renderLock)
            {
                var node = FindLeafNode(rootTile, origin);
                if (node is null)
                {
                    // The origin closed while the card was starting.
                    pane.Session.Dispose();
                    return null;
                }

                var originLeaf = TuiTileNode.Leaf(node.Pane!);
                var newLeaf = TuiTileNode.Leaf(pane);
                node.Pane = null;
                node.Axis = axis;
                node.First = newFirst ? newLeaf : originLeaf;
                node.Second = newFirst ? originLeaf : newLeaf;
            }

            SyncAllPaneSizes();
            dirty = true;
            SaveLayout();
            return pane;
        }

        // `pylon card open` from an agent in one of the cards shown here: another card beside it (an existing one
        // that way is reused). Creating a new worktree with --branch is desktop-app only.
        Task<AgentHookEventResponse> OpenCardForAgentAsync(AgentHookEventRequest req)
        {
            static AgentHookEventResponse Fail(string message) =>
                new(false, null, WorktreeRunStatus.Idle, Message: message);

            var handoff = req.HandoffFile?.Trim();
            if (!string.IsNullOrWhiteSpace(handoff) && !File.Exists(handoff))
            {
                return Task.FromResult(Fail($"넘길 요약 파일이 없습니다: {handoff}"));
            }

            var shell = CardOpenRules.IsShell(req.AgentType);
            var wantsBranch = !string.IsNullOrWhiteSpace(req.BranchName);
            if (wantsBranch)
            {
                return Task.FromResult(Fail("TUI에서는 --branch로 새 워크트리를 만들 수 없습니다. 데스크톱 앱에서 실행하거나 --dir을 사용해 주세요."));
            }

            if (shell && !string.IsNullOrWhiteSpace(handoff))
            {
                return Task.FromResult(Fail("--shell은 --dir과만 쓸 수 있고 --handoff와는 함께 쓸 수 없습니다."));
            }

            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            List<PaneRect> rects;
            lock (renderLock)
            {
                rects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
            }

            var origin = rects.Select(r => r.Pane).FirstOrDefault(p =>
                string.Equals(p.SessionKey, req.OriginKey, StringComparison.OrdinalIgnoreCase));
            if (origin is null)
            {
                return Task.FromResult(Fail(AgentReviewRules.OriginNotHereMessage));
            }

            var originWorktreeId = AgentActivityBoard.ParseKey(origin.BoardKey).WorktreeId;
            var agent = AgentTypeMetadata.TryParseAgentType(req.AgentType, out var parsed)
                ? parsed
                : origin.ActiveAgent
                  ?? knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, originWorktreeId, StringComparison.OrdinalIgnoreCase))?.RunAgentType
                  ?? AgentType.Claude;
            var badge = AgentTypeMetadata.ToBadgeText(agent);

            var zone = CardOpenRules.ParseDirection(req.Direction);
            if (zone == TileDropZone.Center)
            {
                return Task.FromResult(Fail("방향은 left / right / up / down 중 하나여야 합니다."));
            }

            var neighbor = CardOpenRules.FindNeighbor(
                rects.Select(r => (r.Pane, r.X, r.Y, r.Width, r.Height)).ToList(), origin, zone);
            if (neighbor is not null)
            {
                return Task.FromResult(new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle,
                    Message: $"그 방향에 있는 카드를 재사용합니다: {neighbor.Title}", SessionKey: neighbor.SessionKey));
            }

            string? launch = null;
            if (!shell)
            {
                launch = CardOpenRules.BuildLaunchCommand(agent, handoff);
                if (launch is null)
                {
                    return Task.FromResult(Fail(CardOpenRules.UnsupportedAgentMessage(agent)));
                }
            }

            var pane = OpenPaneBeside(origin, zone, $"{origin.Title} · {(shell ? "shell" : badge)}", launch);
            return Task.FromResult(pane is null
                ? Fail("카드를 여는 사이에 요청한 카드가 닫혔습니다.")
                : new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle,
                    Message: $"새 카드를 열었습니다 ({(shell ? "shell" : badge)}, {req.Direction}, 기준 카드: {origin.Title} [{origin.SessionKey}]).", SessionKey: pane.SessionKey));
        }

        void CloseFocusedPane()
        {
            if (focusedPane is null || rootTile is null)
            {
                return;
            }

            var closedPane = focusedPane;
            TerminalPane? nextFocus;
            lock (renderLock)
            {
                RemoveLeaf(ref rootTile, focusedPane, out nextFocus);
                focusedPane = nextFocus;
                if (focusedPane is null)
                {
                    showSidebar = true;
                    focus = FocusRegion.Sidebar;
                }
            }

            SyncAllPaneSizes();
            dirty = true;
            SaveLayout();
            _ = EndClosedPaneSessionAsync(closedPane, removedFromSharedLayout: focusedPane is not null);
        }

        // Closing a card ends its shell (and any agent in it) like closing a tab in the app, unless the app
        // still shows the same session: then only this card lets go, so the app's terminal keeps running.
        // When removedFromSharedLayout is true, SaveLayout removed this pane from layouts.json so the app will
        // drop its view too — kill it directly instead of both sides detaching and leaking an orphan session.
        // Quitting the TUI is different: every card detaches so the sessions can be picked up again.
        async Task EndClosedPaneSessionAsync(TerminalPane pane, bool removedFromSharedLayout)
        {
            if (removedFromSharedLayout)
            {
                pane.Session.Dispose(); // tells the daemon to kill the session
            }
            else
            {
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
                var info = sessions.FirstOrDefault(s => string.Equals(s.SessionKey, pane.SessionKey, StringComparison.OrdinalIgnoreCase));
                if (info is { ClientCount: > 1 })
                {
                    pane.Session.Detach();
                }
                else
                {
                    pane.Session.Dispose(); // tells the daemon to kill the session
                }
            }
        }

        void MoveSpatialFocus(string direction)
        {
            if (focus == FocusRegion.Sidebar)
            {
                if (direction == "right")
                {
                    if (focusedPane is not null)
                    {
                        focus = FocusRegion.Terminal;
                        dirty = true;
                    }
                    else if (selectedIndex >= 0 && selectedIndex < entries.Count && !entries[selectedIndex].IsHeader)
                    {
                        AttachEntry(entries[selectedIndex]);
                    }
                }
                return;
            }

            if (focusedPane is null || rootTile is null)
            {
                if (direction == "left")
                {
                    showSidebar = true;
                    focus = FocusRegion.Sidebar;
                    dirty = true;
                }
                return;
            }

            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            List<PaneRect> rects;
            lock (renderLock)
            {
                rects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
            }

            var curIdx = rects.FindIndex(r => ReferenceEquals(r.Pane, focusedPane));
            if (curIdx < 0) return;
            var cur = rects[curIdx];
            var curCx = cur.X + cur.Width / 2.0;
            var curCy = cur.Y + cur.Height / 2.0;

            TerminalPane? best = null;
            var bestScore = double.MaxValue;
            for (var i = 0; i < rects.Count; i++)
            {
                if (i == curIdx) continue;
                var r = rects[i];
                var cx = r.X + r.Width / 2.0;
                var cy = r.Y + r.Height / 2.0;
                var dx = cx - curCx;
                var dy = cy - curCy;

                var valid = direction switch
                {
                    "left" => dx < -1,
                    "right" => dx > 1,
                    "up" => dy < -1,
                    "down" => dy > 1,
                    _ => false
                };
                if (!valid) continue;

                var primary = direction is "left" or "right" ? Math.Abs(dx) : Math.Abs(dy);
                var secondary = direction is "left" or "right" ? Math.Abs(dy) : Math.Abs(dx);
                var score = primary + secondary * 2.0;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = r.Pane;
                }
            }

            if (best is not null)
            {
                focusedPane = best;
                dirty = true;
            }
            else if (direction == "left")
            {
                showSidebar = true;
                focus = FocusRegion.Sidebar;
                SyncAllPaneSizes();
                dirty = true;
            }
        }

        // Dot colors mirror the WPF DarkTheme semantic status keys (waiting / review / failed / running / idle).
        static string StatusColorAnsi(string statusColorKey) => statusColorKey switch
        {
            "waiting" => FgWait,
            "review" => FgReview,
            "failed" => FgFail,
            "running" => FgRun,
            _ => FgMuted
        };

        static string AccentAnsi(string accentKey) => accentKey switch
        {
            "waiting" => FgWait,
            "review" => FgReview,
            "running" => FgRun,
            _ => FgMuted
        };

        static string AgentGroupLabel(AgentActivityBucket bucket) => bucket switch
        {
            AgentActivityBucket.WaitingForUser => "wait",
            AgentActivityBucket.NeedsReview => "review",
            AgentActivityBucket.Running => "run",
            _ => "idle"
        };

        // Blank, non-selectable row used to give the sidebar some breathing room.
        static SidebarEntry Spacer(string section) =>
            new(section, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true);

        // Branch on its own line under the name (long worktree names + branches don't fit on one row).
        static void AddBranchLine(List<SidebarEntry> list, string indent, string? branch)
        {
            if (string.IsNullOrWhiteSpace(branch)) return;
            list.Add(new SidebarEntry("ws", indent + branch, string.Empty, FgBranch, string.Empty, string.Empty,
                WorktreeRunStatus.Idle, IsHeader: true, IsDetail: true));
        }

        // Saved branch (including "HEAD" for non-git folders, matching the GUI sidebar).
        static string? KnownBranch(string? saved) =>
            string.IsNullOrWhiteSpace(saved) ? null : saved.Trim();

        // The branch actually checked out right now (reads .git/HEAD, works for worktrees too).
        static string? CurrentBranch(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var gitDir = GitHeadWatcherService.ResolveGitDir(path);
            return gitDir is null ? null : GitHeadWatcherService.TryReadBranchFromHeadFile(Path.Combine(gitDir, "HEAD"));
        }

        // ● colored = agent status needing attention/running, ○ = an agent is open there, · = no agent.
        // (A plain shell left open doesn't count: that's not an agent.)
        (string Glyph, string Color) WorkspaceDot(string? statusColorKey, bool hasLiveAgent) =>
            statusColorKey is null or "idle"
                ? (hasLiveAgent ? "○" : "·", FgMuted)
                : ("●", StatusColorAnsi(statusColorKey));

        async Task ReloadEntriesAsync()
        {
            if (Interlocked.CompareExchange(ref isRefreshing, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var persisted = stateStore.Load();
                var daemonSessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 350);
                var automationSnapshot = await PylonTerminalDaemonClient.GetAutomationStatusAsync(timeoutMs: 350);
                var nextAutomationRunning = automationSnapshot?.RunningCount ?? 0;
                var nextAutomationApprovals = automationSnapshot?.PendingApprovalCount ?? 0;
                var activeByKey = daemonSessions
                    .GroupBy(s => s.SessionKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var activeByDir = daemonSessions
                    .Where(s => s.IsRunning)
                    .GroupBy(s => NormalizePath(s.WorkingDirectory), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                (string Key, DaemonSessionInfo? Session) ResolveSessionForDir(string normDir, string? worktreeId = null)
                {
                    // Worktrees share "wt-resume:<id>" with the desktop app; project roots share "pwsh:<dir>".
                    if (!string.IsNullOrWhiteSpace(worktreeId))
                    {
                        var wtKey = TerminalSessionKey.ForWorktree(worktreeId);
                        if (activeByKey.TryGetValue(wtKey, out var exactWt))
                        {
                            return (exactWt.SessionKey, exactWt);
                        }
                    }

                    var pwshKey = TerminalSessionKey.ForFolder(normDir);
                    if (activeByKey.TryGetValue(pwshKey, out var exact))
                    {
                        return (exact.SessionKey, exact);
                    }

                    if (activeByDir.TryGetValue(normDir, out var candidates) && candidates.Count > 0)
                    {
                        var preferred = candidates
                            .OrderBy(s => s.SessionKey.Contains(":split", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                            .ThenBy(s => s.SessionKey.StartsWith("card:", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                            .ThenByDescending(s => !string.IsNullOrWhiteSpace(s.ActiveAgent))
                            .ThenBy(s => s.CreatedAt)
                            .First();
                        return (preferred.SessionKey, preferred);
                    }

                    var canonicalKey = !string.IsNullOrWhiteSpace(worktreeId)
                        ? TerminalSessionKey.ForWorktree(worktreeId)
                        : pwshKey;
                    return (canonicalKey, null);
                }

                // Scratch pads are GUI-only (Chat UI) and intentionally hidden from the TUI sidebar
                // (both workspaces and agents sections), matching both GroupId and on-disk .memory/bot.json.
                static bool IsScratchProject(ProjectModel p) =>
                    string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                    || ScratchFolder.IsScratch(p.RootPath);

                var projects = (persisted?.Projects ?? [])
                    .Where(p => !IsScratchProject(p))
                    .ToList();
                var projectsById = projects.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
                var worktrees = (persisted?.Worktrees ?? [])
                    .Where(w => projectsById.ContainsKey(w.ProjectId))
                    .ToList();
                knownProjects = projects;
                knownWorktrees = worktrees;

                // Same rule as the app (AgentResume): resume unless the user ended the agent.
                var resumeContexts = new WorktreeContextService();

                // Live agents = every daemon session running an agent (WPF tabs included), then our own cards.
                var liveAgents = AgentActivityBoard.MapDaemonAgents(daemonSessions, projects, worktrees);
                string? viewedKey;
                List<TerminalPane> openPanes;
                lock (renderLock)
                {
                    openPanes = EnumeratePanes(rootTile).ToList();
                    foreach (var pane in openPanes)
                    {
                        if (activeByKey.TryGetValue(pane.SessionKey, out var liveInfo) &&
                            DaemonSessionResolver.NormalizePaneName(liveInfo.PaneName) is { } daemonPaneName &&
                            !string.Equals(pane.PaneName, daemonPaneName, StringComparison.Ordinal))
                        {
                            pane.PaneName = daemonPaneName;
                            dirty = true;
                        }

                        if (pane.ActiveAgent.HasValue && !string.IsNullOrWhiteSpace(pane.BoardKey))
                        {
                            liveAgents[pane.BoardKey] = pane.ActiveAgent.Value;
                        }
                    }

                    viewedKey = focus == FocusRegion.Terminal ? focusedPane?.BoardKey : null;
                }

                // Best-effort transcript sync for open TUI panes (fills model/effort when hooks write transcripts).
                foreach (var pane in openPanes)
                {
                    if (!pane.ActiveAgent.HasValue || string.IsNullOrWhiteSpace(pane.BoardKey))
                    {
                        continue;
                    }

                    var (wtId, projId) = AgentActivityBoard.ParseKey(pane.BoardKey);
                    var transcriptPath = wtId is not null
                        ? worktrees.FirstOrDefault(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase))?.RunTranscriptPath
                        : projId is not null
                            ? projects.FirstOrDefault(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase))?.RunTranscriptPath
                            : null;
                    if (string.IsNullOrWhiteSpace(transcriptPath))
                    {
                        continue;
                    }

                    var usage = WorktreeContextService.ExtractContextUsage(transcriptPath, pane.ActiveAgent.Value, sessionId: null);
                    if (usage is not null && pane.StatusTracker.OnHookTelemetry(null, usage.ModelName, usage.Effort))
                    {
                        dirty = true;
                    }
                }

                HashSet<string> reviewedNow;
                lock (reviewLock)
                {
                    var cutoff = Environment.TickCount64 - 15_000;
                    foreach (var stale in locallyReviewed.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                    {
                        locallyReviewed.Remove(stale);
                    }

                    reviewedNow = new HashSet<string>(locallyReviewed.Keys, StringComparer.OrdinalIgnoreCase);
                }

                var groups = AgentActivityBoard.Build(projects, worktrees, liveAgents, reviewedNow);

                // Finished while you're looking at it: no review needed (same rule as the WPF sidebar).
                if (viewedKey is not null &&
                    groups.Any(g => g.Bucket == AgentActivityBucket.NeedsReview &&
                                    g.Items.Any(i => string.Equals(i.Key, viewedKey, StringComparison.OrdinalIgnoreCase))))
                {
                    MarkReviewed(viewedKey);
                }

                var statusByKey = groups
                    .SelectMany(g => g.Items)
                    .ToDictionary(item => item.Key, item => item.StatusColorKey, StringComparer.OrdinalIgnoreCase);

                var next = new List<SidebarEntry>();

                // Scratch pads are already excluded from `projects` above.
                next.Add(new SidebarEntry("ws", "workspaces", string.Empty, FgMuted, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                next.Add(Spacer("ws"));
                foreach (var p in projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                {

                    var norm = NormalizePath(p.RootPath);
                    var (key, ds) = ResolveSessionForDir(norm);
                    var boardKey = AgentActivityBoard.ProjectKey(p.Id);
                    // The project row speaks for its worktrees too (same rule as the desktop sidebar).
                    var projectWorktreeKeys = worktrees
                        .Where(w => string.Equals(w.ProjectId, p.Id, StringComparison.OrdinalIgnoreCase))
                        .Select(w => AgentActivityBoard.WorktreeKey(w.Id))
                        .Append(boardKey)
                        .ToList();
                    var rolledUp = AgentStatusKeys.MostUrgent(
                        projectWorktreeKeys.Select(k => statusByKey.GetValueOrDefault(k) ?? AgentStatusKeys.Idle));
                    var (glyph, color) = WorkspaceDot(rolledUp, projectWorktreeKeys.Any(liveAgents.ContainsKey));
                    next.Add(new SidebarEntry("ws", p.Name, glyph, color, key, norm, p.RunStatus, IsHeader: false,
                        ResumeCommand: AgentResume.For(p, resumeContexts).Command, BoardKey: boardKey));
                    // Same column as the name ("▌ ● name" → text starts at col 4); worktrees show only their name.
                    AddBranchLine(next, "    ", CurrentBranch(p.RootPath) ?? KnownBranch(p.DefaultBranch));

                    foreach (var wt in worktrees
                        .Where(w => string.Equals(w.ProjectId, p.Id, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var wtPath = NormalizePath(string.IsNullOrWhiteSpace(wt.Path) ? p.RootPath : wt.Path);
                        var (wtKey, wtDs) = ResolveSessionForDir(wtPath, wt.Id);
                        var wtBoardKey = AgentActivityBoard.WorktreeKey(wt.Id);
                        var (wtGlyph, wtColor) = WorkspaceDot(statusByKey.GetValueOrDefault(wtBoardKey), liveAgents.ContainsKey(wtBoardKey));
                        // Worktrees: branch connector └ sits right before the dot, indented under the project name.
                        next.Add(new SidebarEntry("ws", wt.Name, wtGlyph, wtColor, wtKey, wtPath, wt.RunStatus, IsHeader: false,
                            ResumeCommand: AgentResume.For(wt, resumeContexts).Command, BoardKey: wtBoardKey, Indent: 2));
                    }
                }

                if (projects.Count == 0)
                {
                    var cwd = NormalizePath(Environment.CurrentDirectory);
                    var (key, ds) = ResolveSessionForDir(cwd);
                    next.Add(new SidebarEntry("ws", Path.GetFileName(cwd), "·", FgMuted, key, cwd, WorktreeRunStatus.Idle, IsHeader: false));
                }

                // Section 2: agents — same groups/order as the WPF sidebar, compact two-line layout.
                var nextRunCount = 0;
                var nextWaitCount = 0;
                var nextReviewCount = 0;
                next.Add(new SidebarEntry("agent", "agents", string.Empty, FgMuted, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                next.Add(Spacer("agent"));
                if (groups.Count == 0)
                {
                    next.Add(new SidebarEntry("agent", "  활성 에이전트 없음", string.Empty, FgMuted, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                }

                var firstGroup = true;
                foreach (var group in groups)
                {
                    if (group.Bucket == AgentActivityBucket.Running) nextRunCount += group.Items.Count;
                    else if (group.Bucket == AgentActivityBucket.WaitingForUser) nextWaitCount += group.Items.Count;
                    else if (group.Bucket == AgentActivityBucket.NeedsReview) nextReviewCount += group.Items.Count;

                    if (!firstGroup) next.Add(Spacer("agent"));
                    firstGroup = false;
                    next.Add(new SidebarEntry("agent", $" {AgentGroupLabel(group.Bucket)}", string.Empty, AccentAnsi(group.AccentKey), string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                    foreach (var item in group.Items)
                    {
                        WorktreeModel? wt = item.WorktreeId is null
                            ? null
                            : worktrees.FirstOrDefault(w => string.Equals(w.Id, item.WorktreeId, StringComparison.OrdinalIgnoreCase));
                        projectsById.TryGetValue(item.ProjectId, out var proj);
                        var dir = NormalizePath(!string.IsNullOrWhiteSpace(wt?.Path) ? wt!.Path : proj?.RootPath ?? string.Empty);
                        var (key, _) = ResolveSessionForDir(dir, wt?.Id);
                        var resume = wt is not null
                            ? AgentResume.For(wt, resumeContexts).Command
                            : proj is not null ? AgentResume.For(proj, resumeContexts).Command : null;
                        var label = !string.IsNullOrWhiteSpace(item.WorktreeName) ? item.WorktreeName : item.ProjectName;
                        next.Add(new SidebarEntry("agent", label, "●", StatusColorAnsi(item.StatusColorKey), key, dir,
                            wt?.RunStatus ?? proj?.RunStatus ?? WorktreeRunStatus.Idle, IsHeader: false, ResumeCommand: resume, BoardKey: item.Key));
                        if (item.AgentType.HasValue)
                        {
                            var agentName = AgentTypeMetadata.ToBadgeText(item.AgentType.Value).ToLowerInvariant();
                            next.Add(new SidebarEntry("agent", "    " + agentName, string.Empty, FgMuted, string.Empty, string.Empty,
                                WorktreeRunStatus.Idle, IsHeader: true, IsDetail: true));
                        }
                    }
                }

                var nextScrollSpeed = TerminalWheel.NormalizeSpeed(persisted?.Ui?.TerminalScrollSpeed);
                lock (renderLock)
                {
                    entries = next;
                    agentRunCount = nextRunCount;
                    agentWaitCount = nextWaitCount;
                    agentReviewCount = nextReviewCount;
                    automationRunningCount = nextAutomationRunning;
                    automationApprovalCount = nextAutomationApprovals;
                    terminalScrollSpeed = nextScrollSpeed;
                    if (entries.Count > 0)
                    {
                        if (selectedIndex < 0 || selectedIndex >= entries.Count || entries[selectedIndex].IsHeader)
                        {
                            selectedIndex = entries.FindIndex(e => !e.IsHeader);
                            if (selectedIndex < 0) selectedIndex = 0;
                        }
                    }
                    dirty = true;
                }
            }
            catch
            {
                // Ignore transient state/pipe errors.
            }
            finally
            {
                Interlocked.Exchange(ref isRefreshing, 0);
            }
        }

        void AttachEntry(SidebarEntry entry)
        {
            if (entry.IsHeader || string.IsNullOrWhiteSpace(entry.SessionKey))
            {
                return;
            }

            RecordLastView(entry.BoardKey);

            if (entry.BoardKey is not null &&
                entry.RunStatus is WorktreeRunStatus.Completed or WorktreeRunStatus.Failed)
            {
                MarkReviewed(entry.BoardKey);
            }

            // If already open in one of the panes, just focus it.
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            lock (renderLock)
            {
                var existing = ComputeLayout(rootTile, wsX, wsY, wsW, wsH)
                    .FirstOrDefault(r =>
                        string.Equals(r.Pane.SessionKey, entry.SessionKey, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(entry.BoardKey) &&
                         string.Equals(r.Pane.BoardKey, entry.BoardKey, StringComparison.OrdinalIgnoreCase)));
                if (existing.Pane is not null)
                {
                    focusedPane = existing.Pane;
                    focus = FocusRegion.Terminal;
                    dirty = true;
                    return;
                }

                DetachAllPanes(rootTile);
                rootTile = null;
                focusedPane = null;
                layoutKey = entry.BoardKey;
            }

            // Query live daemon sessions so we never spawn a duplicate session or overwrite a layout
            // that the desktop app opened/split since our last periodic sidebar refresh.
            IReadOnlyList<DaemonSessionInfo> liveSessions = Array.Empty<DaemonSessionInfo>();
            try
            {
                liveSessions = PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 350).GetAwaiter().GetResult();
            }
            catch
            {
            }

            var liveByKey = new HashSet<string>(
                liveSessions.Where(s => s.IsRunning).Select(s => s.SessionKey),
                StringComparer.OrdinalIgnoreCase);

            // If a saved layout for this workspace exists and either holds this entry's session or holds
            // live daemon sessions for this workspace, restore it directly without creating a throwaway
            // full-width pane first or clobbering the shared layout.
            var restored = false;
            if (layoutKey is not null)
            {
                try
                {
                    if (layoutStore.Load(layoutKey) is { } saved)
                    {
                        var slotKeys = saved.Slots()
                            .Select(s => s.SessionKey)
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            .ToList();
                        var holdsEntry = WorkspaceLayoutOps.FindSlot(saved, entry.SessionKey) is not null;
                        var holdsLiveSession = slotKeys.Any(k => liveByKey.Contains(k!));
                        if (holdsEntry || holdsLiveSession)
                        {
                            restored = ApplySavedLayout(out _);
                        }
                    }
                }
                catch (IOException)
                {
                }
            }

            if (restored)
            {
                lock (renderLock)
                {
                    focus = FocusRegion.Terminal;
                    dirty = true;
                }
                return;
            }

            // Pick a live session already running in this workspace (e.g. just opened by GUI) before creating a new key.
            var workspaceLive = liveSessions
                .Where(s => s.IsRunning &&
                            ((!string.IsNullOrWhiteSpace(entry.BoardKey) &&
                              string.Equals(AgentActivityBoard.ResolveBoardKeyForDirectory(s.WorkingDirectory, knownProjects, knownWorktrees), entry.BoardKey, StringComparison.OrdinalIgnoreCase)) ||
                             WorkspacePath.IsSame(s.WorkingDirectory, entry.WorkingDirectory)))
                .OrderBy(s => string.Equals(s.SessionKey, entry.SessionKey, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => TerminalSessionKey.IsAutomation(s.SessionKey) ? 0 : 1)
                .ThenBy(s => s.SessionKey.Contains(":split", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(s => s.SessionKey.StartsWith("card:", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(s => !string.IsNullOrWhiteSpace(s.ActiveAgent))
                .ThenBy(s => s.CreatedAt)
                .ToList();

            var primaryKey = workspaceLive.FirstOrDefault()?.SessionKey ?? entry.SessionKey;
            var primaryDir = workspaceLive.FirstOrDefault()?.WorkingDirectory ?? entry.WorkingDirectory;
            var pane = CreatePane(entry.Label.Trim(), primaryDir, primaryKey, Math.Max(TuiPaneDimensions.MinCols, wsW), Math.Max(TuiPaneDimensions.MinRows, wsH), startupCommand: entry.ResumeCommand, boardKey: entry.BoardKey);
            lock (renderLock)
            {
                rootTile = TuiTileNode.Leaf(pane);
                focusedPane = pane;
                focus = FocusRegion.Terminal;
            }

            // Mirror automation tabs first, then other already-running sessions (up to 3) if no shared layout existed yet.
            var others = workspaceLive.Skip(1)
                .OrderBy(s => TerminalSessionKey.IsAutomation(s.SessionKey) ? 0 : 1)
                .Take(Math.Max(3, workspaceLive.Count(s => TerminalSessionKey.IsAutomation(s.SessionKey))))
                .ToList();
            if (others.Count > 0)
            {
                var axis = SplitAxis.Vertical;
                foreach (var other in others)
                {
                    SplitFocusedPane(axis, other);
                    axis = axis == SplitAxis.Vertical ? SplitAxis.Horizontal : SplitAxis.Vertical;
                }

                lock (renderLock)
                {
                    focusedPane = pane;
                    focus = FocusRegion.Terminal;
                }
            }

            SaveLayout();
            dirty = true;
        }

        void AttachDetachedSession(DaemonSessionInfo session)
        {
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            var boardKey = AgentActivityBoard.ResolveBoardKeyForDirectory(session.WorkingDirectory, knownProjects, knownWorktrees);
            var folder = Path.GetFileName(session.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var title = TerminalSessionKey.TryGetAutomationName(session.SessionKey, out var automationName)
                ? automationName
                : string.IsNullOrWhiteSpace(session.PaneName)
                    ? (string.IsNullOrWhiteSpace(folder) ? session.SessionKey : folder)
                    : session.PaneName;

            lock (renderLock)
            {
                var existing = ComputeLayout(rootTile, wsX, wsY, wsW, wsH)
                    .FirstOrDefault(r => string.Equals(r.Pane.SessionKey, session.SessionKey, StringComparison.OrdinalIgnoreCase));
                if (existing.Pane is not null)
                {
                    focusedPane = existing.Pane;
                    focus = FocusRegion.Terminal;
                    dirty = true;
                    return;
                }

                DetachAllPanes(rootTile);
                rootTile = null;
                focusedPane = null;
            }

            var pane = CreatePane(title, session.WorkingDirectory, session.SessionKey, Math.Max(TuiPaneDimensions.MinCols, wsW), Math.Max(TuiPaneDimensions.MinRows, wsH), boardKey: boardKey);
            lock (renderLock)
            {
                rootTile = TuiTileNode.Leaf(pane);
                focusedPane = pane;
                focus = FocusRegion.Terminal;
                layoutKey = boardKey;
                dirty = true;
            }

            RecordLastView(boardKey);
        }

        string ResolvePaneBaseName(TerminalPane pane)
        {
            var (wtId, projId) = AgentActivityBoard.ParseKey(pane.BoardKey);
            if (wtId is not null)
            {
                var wt = knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(wt?.Name))
                {
                    return wt.Name.Trim();
                }
            }

            if (projId is not null)
            {
                var proj = knownProjects.FirstOrDefault(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(proj?.Name))
                {
                    return proj.Name.Trim();
                }
            }

            var folder = Path.GetFileName(pane.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                return folder;
            }

            var title = pane.Title?.Trim() ?? string.Empty;
            var dotIdx = title.IndexOf(" · ", StringComparison.Ordinal);
            if (dotIdx > 0) title = title[..dotIdx].Trim();
            var hashIdx = title.IndexOf(" #", StringComparison.Ordinal);
            if (hashIdx > 0) title = title[..hashIdx].Trim();
            return string.IsNullOrWhiteSpace(title) ? "terminal" : title;
        }

        string ActiveWorkspaceBreadcrumb()
        {
            var boardKey = focusedPane?.BoardKey;
            if (string.IsNullOrWhiteSpace(boardKey) && selectedIndex >= 0 && selectedIndex < entries.Count)
            {
                boardKey = entries[selectedIndex].BoardKey;
            }

            var (wtId, projId) = AgentActivityBoard.ParseKey(boardKey);
            if (wtId is not null)
            {
                var wt = knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase));
                var proj = wt is not null
                    ? knownProjects.FirstOrDefault(p => string.Equals(p.Id, wt.ProjectId, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (proj is not null && wt is not null) return $"{proj.Name} > {wt.Name}";
                if (wt is not null) return wt.Name;
            }

            if (projId is not null)
            {
                var proj = knownProjects.FirstOrDefault(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase));
                if (proj is not null) return proj.Name;
            }

            return focusedPane?.Title ?? "pylon";
        }

        void RenderScreen()
        {
            var width = Math.Max(30, Console.WindowWidth);
            var height = Math.Max(8, Console.WindowHeight);
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out var leftW, out var bodyHeight);

            var sb = new StringBuilder(width * height * 2);

            int cursorRow = -1;
            int cursorCol = -1;
            var dividers = new List<SplitDivider>();
            string breadcrumb;
            int runCount;
            int waitCount;
            int reviewCount;
            int automationRunning;
            int automationApprovals;
            int singlePaneScrollOffset = 0;

            lock (renderLock)
            {
                var snapEntries = entries;
                runCount = agentRunCount;
                waitCount = agentWaitCount;
                reviewCount = agentReviewCount;
                automationRunning = automationRunningCount;
                automationApprovals = automationApprovalCount;
                breadcrumb = ActiveWorkspaceBreadcrumb();

                var (topH, dividerRow, _, bottomH) = SidebarSplit(bodyHeight);
                var wsCount = snapEntries.Count(e => e.Section == "ws");
                var agentCount = snapEntries.Count(e => e.Section == "agent");
                if (selectedIndex >= 0 && selectedIndex < snapEntries.Count)
                {
                    var sel = snapEntries[selectedIndex];
                    var posInSection = snapEntries.Take(selectedIndex).Count(e => e.Section == sel.Section);
                    var hasDetailBelow = selectedIndex + 1 < snapEntries.Count && snapEntries[selectedIndex + 1].IsDetail;
                    var lastRow = posInSection + (hasDetailBelow ? 1 : 0);
                    if (sel.Section == "ws")
                    {
                        if (posInSection < wsScroll) wsScroll = posInSection;
                        else if (lastRow >= wsScroll + topH) wsScroll = lastRow - topH + 1;
                    }
                    else
                    {
                        if (posInSection < agentScroll) agentScroll = posInSection;
                        else if (lastRow >= agentScroll + bottomH) agentScroll = lastRow - bottomH + 1;
                    }
                }
                wsScroll = Math.Clamp(wsScroll, 0, Math.Max(0, wsCount - topH));
                agentScroll = Math.Clamp(agentScroll, 0, Math.Max(0, agentCount - bottomH));

                var rects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH, dividers);

                // Collect horizontal pane dividers touching the sidebar edge for clean T-junctions.
                var rightHorizAtRow = new HashSet<int>();
                foreach (var d in dividers)
                {
                    if (d.Axis == SplitAxis.Horizontal && d.X == wsX)
                    {
                        rightHorizAtRow.Add(d.Y);
                    }
                }

                // 1. Render Left Sidebar + vertical separator
                if (showSidebar)
                {
                    var sidebarEdgeColor = draggingSidebarWidth || focus == FocusRegion.Sidebar ? FgBorderFocus : FgBorder;
                    for (var row = 0; row < bodyHeight; row++)
                    {
                        sb.Append($"\x1b[{row + 1};1H");
                        if (row == dividerRow)
                        {
                            // Draggable horizontal divider between workspaces and agents.
                            var hDivColor = draggingSidebarDivider ? FgBorderFocus : FgBorder;
                            sb.Append(BgSurface).Append(hDivColor)
                              .Append(new string('─', leftW))
                              .Append("\x1b[0m");
                            var junction = rightHorizAtRow.Contains(row) ? '┼' : '┤';
                            sb.Append($"{sidebarEdgeColor}{junction}\x1b[0m");
                            continue;
                        }

                        var entryIdx = SidebarEntryIndexAtRow(snapEntries, row, bodyHeight);
                        if (entryIdx >= 0 && entryIdx < snapEntries.Count)
                        {
                            var item = snapEntries[entryIdx];
                            var isSel = entryIdx == selectedIndex && !item.IsHeader;
                            var isActive = focusedPane is not null &&
                                           !item.IsHeader &&
                                           string.Equals(focusedPane.SessionKey, item.SessionKey, StringComparison.OrdinalIgnoreCase);

                            if (item.IsDetail)
                            {
                                var ownerSelected = entryIdx - 1 == selectedIndex;
                                var bgDetail = ownerSelected ? BgHover : BgSurface;
                                var bar = ownerSelected ? $"{FgAccent}▌" : " ";
                                sb.Append(bgDetail).Append(bar).Append(item.DotAnsiColor)
                                  .Append(PadOrTruncatePlain(item.Label.Length > 0 ? item.Label[1..] : string.Empty, Math.Max(0, leftW - 1)))
                                  .Append("\x1b[0m");
                            }
                            else if (item.IsHeader)
                            {
                                sb.Append(BgSurface).Append(item.DotAnsiColor)
                                  .Append(PadOrTruncatePlain($" {item.Label}", leftW)).Append("\x1b[0m");
                            }
                            else
                            {
                                var bg = isSel ? BgHover : BgSurface;
                                var fg = isSel ? FgPrimary : (isActive ? FgAccent : FgSecondary);
                                var marker = isSel ? $"{FgAccent}▌" : " ";
                                sb.Append(bg).Append(marker).Append(' ');
                                var indent = Math.Min(item.Indent, Math.Max(0, leftW - 6));
                                if (indent > 0)
                                {
                                    // Tree connector └ under the parent project.
                                    sb.Append(FgMuted).Append(' ', Math.Max(0, indent - 2)).Append("└ ");
                                }
                                sb.Append(item.DotAnsiColor).Append(item.DotGlyph).Append(' ');
                                sb.Append(fg);
                                var labelWidth = Math.Max(0, leftW - 4 - indent);
                                sb.Append(PadOrTruncatePlain(item.Label, labelWidth));
                                sb.Append("\x1b[0m");
                            }
                        }
                        else
                        {
                            sb.Append(BgSurface).Append(new string(' ', leftW)).Append("\x1b[0m");
                        }

                        var edgeGlyph = rightHorizAtRow.Contains(row) ? '├' : '│';
                        sb.Append($"{sidebarEdgeColor}{edgeGlyph}\x1b[0m");
                    }
                }

                // 2. Render Workspace Area (empty, single borderless pane, or multi-pane with dividers)
                if (rects.Count == 0)
                {
                    var hintRow = Math.Max(0, bodyHeight / 2);
                    for (var row = 0; row < bodyHeight; row++)
                    {
                        sb.Append($"\x1b[{row + 1};{wsX + 1}H");
                        if (row == hintRow)
                        {
                            const string hint = "작업공간 또는 에이전트를 선택하세요  (Ctrl+B 단축키)";
                            var padLeft = Math.Max(1, (wsW - DisplayWidth(hint)) / 2);
                            sb.Append(FgMuted)
                              .Append(PadOrTruncatePlain(new string(' ', padLeft) + hint, wsW))
                              .Append("\x1b[0m");
                        }
                        else
                        {
                            sb.Append(new string(' ', wsW));
                        }
                    }
                }
                else
                {
                    var isMultiPane = rects.Count > 1;
                    var headerRows = isMultiPane ? 1 : 0;
                    for (var paneIdx = 0; paneIdx < rects.Count; paneIdx++)
                    {
                        var pr = rects[paneIdx];
                        var isPaneFocused = focus == FocusRegion.Terminal && ReferenceEquals(pr.Pane, focusedPane);
                        var paneContentW = pr.Width;
                        var paneContentH = pr.Pane.ContentRowsFor(pr.Height, showHeader: isMultiPane);
                        pr.Pane.ApplyLocalSize(paneContentW, paneContentH);
                        var renderW = paneContentW;
                        var renderH = Math.Min(pr.Pane.Buffer.Rows, paneContentH);
                        var scrolledBack = pr.Pane.Buffer.ScrollOffset;
                        var titleBg = isPaneFocused ? (isMultiPane ? BgElevated : BgSurface) : BgSurface;

                        if (!isMultiPane && scrolledBack > 0)
                        {
                            singlePaneScrollOffset = scrolledBack;
                        }

                        // Single pane hides the top header bar; split panes render a clean 1-row
                        // "project/pane" header (e.g. pylon/1, pylon/review) matching GUI and `pylon agent`.
                        if (isMultiPane)
                        {
                            sb.Append($"\x1b[{pr.Y + 1};{pr.X + 1}H");
                            var baseName = ResolvePaneBaseName(pr.Pane);
                            var paneAddress = DaemonSessionResolver.FormatPaneAddress(
                                baseName,
                                pr.Pane.PaneName,
                                paneIndex: paneIdx + 1,
                                paneCount: rects.Count);
                            var scrollTag = scrolledBack > 0 ? $"↑{scrolledBack}줄 " : string.Empty;
                            var scrollTagCols = DisplayWidth(scrollTag);

                            var titleFg = isPaneFocused ? FgPrimary : FgMuted;
                            sb.Append(titleBg);
                            sb.Append(isPaneFocused ? $"{FgAccent}▌" : " ");

                            var showScroll = scrollTagCols > 0 && pr.Width >= scrollTagCols + 8;
                            var leftBudget = Math.Max(0, pr.Width - 1 - (showScroll ? scrollTagCols + 1 : 0));
                            var fittedLeft = TruncatePlain($" {paneAddress}", leftBudget, out var leftCols);
                            sb.Append(titleFg).Append(fittedLeft);

                            var padCols = Math.Max(0, pr.Width - 1 - leftCols - (showScroll ? scrollTagCols : 0));
                            if (padCols > 0)
                            {
                                sb.Append(titleBg).Append(' ', padCols);
                            }

                            if (showScroll)
                            {
                                sb.Append(FgWait).Append(scrollTag);
                            }

                            sb.Append("\x1b[0m");
                        }

                        // Terminal content rows (borderless). Clipped to pane bounds and padded when ConPTY
                        // is constrained to a smaller effective size by another attached client.
                        for (var r = 0; r < renderH; r++)
                        {
                            sb.Append($"\x1b[{pr.Y + 1 + headerRows + r};{pr.X + 1}H");
                            var selFrom = -1;
                            var selTo = -1;
                            if (selView is { } sv && ReferenceEquals(sv.Pane, pr.Pane))
                            {
                                sv.GetRange(out var sr, out var sc, out var er, out var ec);
                                if (r >= sr && r <= er)
                                {
                                    selFrom = r == sr ? sc : 0;
                                    selTo = r == er ? ec : renderW - 1;
                                }
                            }
                            pr.Pane.Buffer.RenderRow(sb, r, renderW, selFrom, selTo);
                        }

                        for (var r = renderH; r < paneContentH; r++)
                        {
                            sb.Append($"\x1b[{pr.Y + 1 + headerRows + r};{pr.X + 1}H");
                            sb.Append(' ', renderW);
                        }

                        if (ReferenceEquals(toastPane, pr.Pane) && Environment.TickCount64 < toastUntil)
                        {
                            const string toastText = " 복사되었습니다. ";
                            var toastW = DisplayWidth(toastText);
                            if (pr.Width >= toastW + 2)
                            {
                                var toastRow = pr.Y + headerRows + paneContentH;
                                sb.Append($"\x1b[{toastRow};{pr.X + 1 + (pr.Width - toastW) / 2}H{BgElevated}{FgPrimary}{toastText}\x1b[0m");
                            }
                        }

                        if (isPaneFocused && scrolledBack == 0 && pr.Pane.Buffer.CursorVisible &&
                            pr.Pane.Buffer.CursorRow < renderH && pr.Pane.Buffer.CursorCol < renderW)
                        {
                            cursorRow = Math.Clamp(pr.Y + 1 + headerRows + pr.Pane.Buffer.CursorRow, pr.Y + 1 + headerRows, pr.Y + headerRows + paneContentH);
                            cursorCol = Math.Clamp(pr.X + 1 + pr.Pane.Buffer.CursorCol, pr.X + 1, pr.X + pr.Width);
                        }
                    }

                    // Draw 1-cell dividers between split cards (only when 2+ cards exist).
                    if (dividers.Count > 0)
                    {
                        var masks = new Dictionary<(int X, int Y), int>();
                        foreach (var d in dividers)
                        {
                            if (d.Axis == SplitAxis.Vertical)
                            {
                                for (var r = d.Y; r < d.Y + d.Length; r++)
                                {
                                    masks[(d.X, r)] = masks.GetValueOrDefault((d.X, r)) | 0b0011; // Up | Down
                                }
                            }
                            else
                            {
                                for (var c = d.X; c < d.X + d.Length; c++)
                                {
                                    masks[(c, d.Y)] = masks.GetValueOrDefault((c, d.Y)) | 0b1100; // Left | Right
                                }
                            }
                        }

                        sb.Append(FgBorder);
                        foreach (var ((dx, dy), mask) in masks)
                        {
                            var glyph = mask switch
                            {
                                0b1111 => '┼',
                                0b1011 => '├',
                                0b0111 => '┤',
                                0b1110 => '┬',
                                0b1101 => '┴',
                                0b0011 => '│',
                                _ => '─'
                            };
                            sb.Append($"\x1b[{dy + 1};{dx + 1}H{glyph}");
                        }
                        sb.Append("\x1b[0m");
                    }
                }
            }

            // 3. Bottom horizontal separator (row = bodyHeight)
            var bottomVertJoin = new HashSet<int>();
            foreach (var d in dividers)
            {
                if (d.Axis == SplitAxis.Vertical && d.Y + d.Length == bodyHeight)
                {
                    bottomVertJoin.Add(d.X);
                }
            }

            sb.Append($"\x1b[{bodyHeight + 1};1H{FgBorder}");
            for (var x = 0; x < width; x++)
            {
                if (showSidebar && x == leftW) sb.Append('┼');
                else if (bottomVertJoin.Contains(x)) sb.Append('┴');
                else sb.Append('─');
            }
            sb.Append("\x1b[0m");

            // 4. Persistent bottom status bar (row = bodyHeight + 1, 1-based: height)
            // Left (sidebar width): focused workspace path
            // Right (workspace width): left-aligned Ctrl+B / prompt / input space + right-aligned agent status counts
            sb.Append($"\x1b[{bodyHeight + 2};1H{BgSurface}");
            int rightStartX;
            int rightWidth;
            if (showSidebar)
            {
                var leftFg = focus == FocusRegion.Terminal ? FgPrimary : FgSecondary;
                sb.Append(leftFg).Append(PadOrTruncatePlain($" {breadcrumb}", leftW));
                sb.Append(FgBorder).Append('│');
                rightStartX = wsX;
                rightWidth = Math.Max(1, width - rightStartX);
            }
            else
            {
                var crumb = $" {breadcrumb} ";
                var crumbCols = Math.Min(DisplayWidth(crumb), Math.Max(4, width / 3));
                sb.Append(FgPrimary).Append(PadOrTruncatePlain(crumb, crumbCols));
                sb.Append(FgBorder).Append('│');
                rightStartX = crumbCols + 1;
                rightWidth = Math.Max(1, width - rightStartX);
            }

            // Build right-aligned agent status summary (e.g. "1 RUN   1 WAIT")
            var statusParts = new List<(string Text, string Color)>();
            if (runCount > 0) statusParts.Add(($"{runCount} RUN", FgRun));
            if (waitCount > 0) statusParts.Add(($"{waitCount} WAIT", FgWait));
            if (reviewCount > 0) statusParts.Add(($"{reviewCount} REVIEW", FgReview));
            foreach (var badge in AutomationAmbientStatus.Badges(new AutomationRuntimeSnapshot(
                         0, DateTimeOffset.MinValue, automationRunning > 0 ? [new AutomationActiveRun("x", "x", "", "", DateTimeOffset.MinValue, null)] : [],
                         automationApprovals > 0 ? Enumerable.Range(0, automationApprovals).Select(i => new AutomationApprovalRequest(i.ToString(), "", "", "", "", "", DateTimeOffset.MinValue)).ToList() : [],
                         0, 0, 0, 0)))
            {
                statusParts.Add((badge.Text, badge.Kind == "auto" ? FgRun : FgWait));
            }

            var statusPlainLen = 0;
            for (var i = 0; i < statusParts.Count; i++)
            {
                if (i > 0) statusPlainLen += 3;
                statusPlainLen += DisplayWidth(statusParts[i].Text);
            }
            if (statusPlainLen > 0) statusPlainLen += 1; // right padding

            // Determine left-aligned message/command space inside the right area.
            var hideStatusForMessage = prefixActive || renamingPane is not null;
            var msgSpace = hideStatusForMessage
                ? rightWidth
                : Math.Max(0, rightWidth - (statusPlainLen > 0 ? statusPlainLen + 2 : 0));

            if (renamingPane is not null)
            {
                var promptText = $"  패널 이름: {renameBuffer}█   (Enter 저장 · 빈 값 초기화 · Esc 취소)";
                sb.Append(BgElevated).Append(FgAccent).Append(PadOrTruncatePlain(promptText, msgSpace));
            }
            else if (prefixActive)
            {
                sb.Append(BgElevated).Append(FgAccent).Append("  Ctrl+B")
                  .Append(FgSecondary)
                  .Append(PadOrTruncatePlain("  v 세로 · - 가로 · , 이름 · x 닫기 · ↑↓←→ 이동 · w 작업공간 · a 에이전트 · L 사이드바 · r 다시그리기 · Q 종료", Math.Max(0, msgSpace - 8)));
            }
            else if (navSection is not null)
            {
                var walkLabel = navSection == "ws" ? "  [workspaces]" : "  [agents]";
                var walkText = walkLabel + "  ↑↓ 고르기 · Enter 전환 · Esc 취소";
                sb.Append(FgAccent).Append(PadOrTruncatePlain(walkText, msgSpace));
            }
            else if (singlePaneScrollOffset > 0)
            {
                sb.Append(FgWait).Append(PadOrTruncatePlain($"  ↑{singlePaneScrollOffset}줄 (입력 시 복귀)", msgSpace));
            }
            else
            {
                sb.Append(FgMuted).Append(PadOrTruncatePlain("  Ctrl+B", msgSpace));
            }

            if (!hideStatusForMessage)
            {
                var gap = rightWidth - msgSpace - statusPlainLen;
                if (gap > 0) sb.Append(BgSurface).Append(new string(' ', gap));
                if (statusParts.Count > 0)
                {
                    sb.Append(BgSurface);
                    for (var i = 0; i < statusParts.Count; i++)
                    {
                        if (i > 0) sb.Append("   ");
                        sb.Append(statusParts[i].Color).Append(statusParts[i].Text);
                    }
                    sb.Append(' ');
                }
            }
            sb.Append("\x1b[0m");

            if (contextMenu is { } menu)
            {
                var menuW = menu.Items.Max(i => DisplayWidth(i.Label)) + 4;
                var mx = Math.Clamp(menu.X, 0, Math.Max(0, width - menuW - 1));
                var my = Math.Clamp(menu.Y, 0, Math.Max(0, height - menu.Items.Count - 3));
                sb.Append($"\x1b[{my + 1};{mx + 1}H{BgElevated}{FgBorder}╭{new string('─', menuW - 2)}╮");
                for (var i = 0; i < menu.Items.Count; i++)
                {
                    var sel = i == menu.Selected;
                    sb.Append($"\x1b[{my + 2 + i};{mx + 1}H{BgElevated}{FgBorder}│");
                    sb.Append(sel ? $"{BgHover}{FgPrimary}" : $"{BgElevated}{FgSecondary}");
                    sb.Append(PadOrTruncatePlain($" {menu.Items[i].Label}", menuW - 2));
                    sb.Append($"{BgElevated}{FgBorder}│");
                }
                sb.Append($"\x1b[{my + 2 + menu.Items.Count};{mx + 1}H{BgElevated}{FgBorder}╰{new string('─', menuW - 2)}╯\x1b[0m");
            }

            if (detachedOverlay is { } det && det.Sessions.Count > 0 && width >= 30 && height >= 8)
            {
                var boxW = Math.Clamp(width - 6, 28, 78);
                var maxVisible = Math.Clamp(height - 7, 1, 10);
                var visibleCount = Math.Min(det.Sessions.Count, maxVisible);
                var scrollStart = Math.Clamp(det.Selected - visibleCount + 1, 0, Math.Max(0, det.Sessions.Count - visibleCount));
                var boxH = visibleCount + 4; // top border + title + items + footer + bottom border (title in top, footer in row before bottom)
                var bx = Math.Max(0, (width - boxW) / 2);
                var by = Math.Max(0, (height - boxH) / 2);
                var innerW = boxW - 2;

                var header = $" 연결되지 않은 세션 ({det.Sessions.Count}) ";
                var dashCount = Math.Max(0, innerW - DisplayCols(header) - 1);
                sb.Append($"\x1b[{by + 1};{bx + 1}H{BgElevated}{FgBorderFocus}╭─{FgPrimary}{header}{FgBorderFocus}{new string('─', dashCount)}╮");

                for (var i = 0; i < visibleCount; i++)
                {
                    var idx = scrollStart + i;
                    var s = det.Sessions[idx];
                    var sel = idx == det.Selected;
                    var folder = Path.GetFileName(s.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var name = string.IsNullOrWhiteSpace(folder) ? s.SessionKey : folder;
                    var agentTag = string.IsNullOrWhiteSpace(s.ActiveAgent) ? string.Empty : $" [{s.ActiveAgent}]";
                    var rowText = $" {(sel ? "▸" : " ")} {name}{agentTag}  {s.WorkingDirectory}";
                    sb.Append($"\x1b[{by + 2 + i};{bx + 1}H{BgElevated}{FgBorderFocus}│");
                    sb.Append(sel ? $"{BgHover}{FgPrimary}" : $"{BgElevated}{FgSecondary}");
                    sb.Append(PadOrTruncatePlain(rowText, innerW));
                    sb.Append($"{BgElevated}{FgBorderFocus}│");
                }

                sb.Append($"\x1b[{by + 2 + visibleCount};{bx + 1}H{BgElevated}{FgBorderFocus}├{new string('─', innerW)}┤");
                const string hint = " Enter 붙기 · x 종료 · X 모두 종료 · Esc 유지";
                sb.Append($"\x1b[{by + 3 + visibleCount};{bx + 1}H{BgElevated}{FgBorderFocus}│{FgMuted}{PadOrTruncatePlain(hint, innerW)}{FgBorderFocus}│");
                sb.Append($"\x1b[{by + 4 + visibleCount};{bx + 1}H{BgElevated}{FgBorderFocus}╰{new string('─', innerW)}╯\x1b[0m");
            }

            var cursorVisible = cursorRow > 0 && cursorCol > 0 && !prefixActive && renamingPane is null && detachedOverlay is null;
            var layoutKey = $"{width}x{height}|sb:{showSidebar}|lw:{leftW}|div:{dividers.Count}|menu:{contextMenu is not null}|rename:{renamingPane is not null}|overlay:{detachedOverlay is not null}";
            var frame = TuiScreenFrame.FromAnsi(width, height, sb.ToString(), cursorRow, cursorCol, cursorVisible);
            var paint = screenPainter.Paint(frame, layoutKey);
            if (paint is not null)
            {
                Console.Write(paint);
            }
        }

        FileSystemWatcher? stateWatcher = null;
        try
        {
            var stateDir = Path.GetDirectoryName(stateStore.StateFilePath);
            var stateFileName = Path.GetFileName(stateStore.StateFilePath);
            if (!string.IsNullOrWhiteSpace(stateDir) && !string.IsNullOrWhiteSpace(stateFileName))
            {
                Directory.CreateDirectory(stateDir);
                stateWatcher = new FileSystemWatcher(stateDir, stateFileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler onStateFileChanged = (_, _) => _ = Task.Run(ReloadEntriesAsync);
                RenamedEventHandler onStateFileRenamed = (_, _) => _ = Task.Run(ReloadEntriesAsync);
                stateWatcher.Changed += onStateFileChanged;
                stateWatcher.Created += onStateFileChanged;
                stateWatcher.Renamed += onStateFileRenamed;
            }
        }
        catch
        {
            stateWatcher?.Dispose();
            stateWatcher = null;
        }

        // Another screen changed the workspace's cards: draw the saved layout after a brief debounce
        // so atomic file writes settle and rapid splits coalesce cleanly.
        var layoutReloadDueTick = 0L;
        FileSystemWatcher? layoutWatcher = null;
        try
        {
            var layoutDir = Path.GetDirectoryName(layoutStore.FilePath);
            if (!string.IsNullOrWhiteSpace(layoutDir))
            {
                Directory.CreateDirectory(layoutDir);
                layoutWatcher = new FileSystemWatcher(layoutDir, Path.GetFileName(layoutStore.FilePath))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                // FileSystemWatcher raises on a thread-pool thread. Mutating panes/focus there races
                // the input loop (garbled typing on pane switch); the loop drains this timestamp instead.
                void ScheduleLayoutReload() => Interlocked.Exchange(ref layoutReloadDueTick, Environment.TickCount64 + 120);
                FileSystemEventHandler onLayoutChanged = (_, _) => ScheduleLayoutReload();
                RenamedEventHandler onLayoutRenamed = (_, _) => ScheduleLayoutReload();
                layoutWatcher.Changed += onLayoutChanged;
                layoutWatcher.Created += onLayoutChanged;
                layoutWatcher.Renamed += onLayoutRenamed;
            }
        }
        catch
        {
            layoutWatcher?.Dispose();
            layoutWatcher = null;
        }

        // `pylon card open` reaches this screen through its own pipe (listed in ~/.pylon/frontends).
        var cardServer = new PylonFrontendPipeServer(OpenCardForAgentAsync, "tui");
        cardServer.Start();

        try
        {
            Console.Write("\x1b[?1049h\x1b[2J\x1b[H");
            await ReloadEntriesAsync();
            await RestoreLastViewAsync();

            var running = true;
            var lastRefreshTick = Environment.TickCount64;
            var windowSize = new TuiWindowSizeTracker(Console.WindowWidth, Console.WindowHeight);
            var inputRecords = new Win32Console.INPUT_RECORD[256];

            void ApplyHostResize(bool force)
            {
                var changed = windowSize.Observe(Console.WindowWidth, Console.WindowHeight);
                if (!changed && !force)
                {
                    return;
                }

                // Relayout and repaint immediately so the frame tracks the drag; ConPTY IPC is coalesced.
                SyncAllPaneSizes(flushPtyNow: false);
                screenPainter.Invalidate();
                dirty = true;
            }

            void NoteOutOfDatePtySizes()
            {
                bool stale;
                lock (renderLock)
                {
                    stale = EnumeratePanes(rootTile).Any(p => p.PtySizeOutOfDate);
                }

                if (stale)
                {
                    ptyResizeCoalescer.NoteLocalResize(Environment.TickCount64);
                }
            }

            async Task PasteIntoFocusedPaneAsync(string text)
            {
                if (focus != FocusRegion.Terminal || focusedPane is null || string.IsNullOrEmpty(text))
                {
                    return;
                }

                bool bracketed;
                lock (renderLock)
                {
                    if (focusedPane.Buffer.ScrollOffset > 0)
                    {
                        focusedPane.Buffer.ResetViewport();
                        dirty = true;
                    }

                    bracketed = focusedPane.Buffer.UsesBracketedPaste;
                }

                var payload = TerminalPaste.Encode(text, bracketed);
                if (string.IsNullOrEmpty(payload))
                {
                    return;
                }

                var agentBefore = focusedPane.ActiveAgent;
                focusedPane.Presence.OnInput(payload);
                var statusChanged = focusedPane.StatusTracker.OnInput(payload)
                    | focusedPane.StatusTracker.SetActiveAgent(focusedPane.ActiveAgent, focusedPane.WorkingDirectory);
                if (statusChanged)
                {
                    dirty = true;
                }
                if (agentBefore != focusedPane.ActiveAgent)
                {
                    _ = Task.Run(ReloadEntriesAsync);
                }

                await focusedPane.Session.SendInputAsync(payload);
            }

            while (running)
            {
                if (Environment.TickCount64 - lastRefreshTick > 3000)
                {
                    lastRefreshTick = Environment.TickCount64;
                    _ = Task.Run(ReloadEntriesAsync);
                    // Fallback check in case FileSystemWatcher missed an atomic rename of layouts.json.
                    if (layoutKey is not null && Interlocked.Read(ref layoutReloadDueTick) == 0)
                    {
                        Interlocked.Exchange(ref layoutReloadDueTick, Environment.TickCount64);
                    }
                }

                if (toastUntil != 0 && Environment.TickCount64 >= toastUntil)
                {
                    toastUntil = 0;
                    toastPane = null;
                    selView = null;
                    dirty = true;
                }

                var dueTick = Interlocked.Read(ref layoutReloadDueTick);
                if (dueTick != 0 && Environment.TickCount64 >= dueTick &&
                    Interlocked.CompareExchange(ref layoutReloadDueTick, 0, dueTick) == dueTick)
                {
                    try
                    {
                        ApplySavedLayout(out var retryLater);
                        if (retryLater)
                        {
                            Interlocked.Exchange(ref layoutReloadDueTick, Environment.TickCount64 + 150);
                        }
                    }
                    catch
                    {
                    }
                }

                ApplyHostResize(force: false);

                if (ptyResizeCoalescer.ShouldFlush(Environment.TickCount64))
                {
                    FlushPendingPtySizes();
                }

                if (dirty)
                {
                    dirty = false;
                    RenderScreen();
                    NoteOutOfDatePtySizes();
                }

                var count = Win32Console.ReadAvailableInputs(consoleScope.StdIn, inputRecords);
                if (count == 0)
                {
                    await Task.Delay(ptyResizeCoalescer.HasPending ? 8 : 16);
                    continue;
                }

                for (var i = 0; i < count && running; i++)
                {
                    var rec = inputRecords[i];

                    if (rec.EventType == Win32Console.WINDOW_BUFFER_SIZE_EVENT)
                    {
                        ApplyHostResize(force: true);
                        if (dirty)
                        {
                            dirty = false;
                            RenderScreen();
                            NoteOutOfDatePtySizes();
                        }
                        continue;
                    }

                    if (rec.EventType == Win32Console.MOUSE_EVENT)
                    {
                        var m = rec.MouseEvent;
                        GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out var leftW, out var bodyHeight);

                        if (m.dwEventFlags == Win32Console.MOUSE_WHEELED)
                        {
                            var delta = (short)(m.dwButtonState >> 16);
                            var step = delta > 0 ? -1 : 1;
                            if (showSidebar && m.dwMousePosition.X < leftW)
                            {
                                var section = m.dwMousePosition.Y < SidebarSplit(bodyHeight).DividerRow ? "ws" : "agent";
                                selectedIndex = MoveSelectionInSection(entries, selectedIndex, step, section);
                                dirty = true;
                            }
                            else if (m.dwMousePosition.Y < bodyHeight)
                            {
                                List<PaneRect> wheelRects;
                                lock (renderLock)
                                {
                                    wheelRects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
                                }

                                var wheelHeaderRows = wheelRects.Count > 1 ? 1 : 0;
                                var target = wheelRects.FirstOrDefault(r =>
                                    r.Pane is not null &&
                                    m.dwMousePosition.X >= r.X && m.dwMousePosition.X < r.X + r.Width &&
                                    m.dwMousePosition.Y >= r.Y + wheelHeaderRows &&
                                    m.dwMousePosition.Y < r.Y + wheelHeaderRows + r.Pane.Buffer.Rows);
                                if (target.Pane is not null && delta != 0)
                                {
                                    var notches = Math.Max(1, Math.Abs(delta) / 120) * (delta > 0 ? 1 : -1);
                                    await ScrollPaneAsync(target, m.dwMousePosition.X, m.dwMousePosition.Y, notches);
                                }
                            }
                            continue;
                        }

                        var leftDown = (m.dwButtonState & Win32Console.FROM_LEFT_1ST_BUTTON_PRESSED) != 0;
                        var rightDown = (m.dwButtonState & Win32Console.RIGHTMOST_BUTTON_PRESSED) != 0;

                        if (contextMenu is { } openMenu && m.dwEventFlags == 0 && (leftDown || rightDown))
                        {
                            contextMenu = null;
                            dirty = true;
                            var menuW = openMenu.Items.Max(i => DisplayWidth(i.Label)) + 4;
                            var mx = Math.Clamp(openMenu.X, 0, Math.Max(0, Console.WindowWidth - menuW - 1));
                            var my = Math.Clamp(openMenu.Y, 0, Math.Max(0, Console.WindowHeight - openMenu.Items.Count - 3));
                            var row = m.dwMousePosition.Y - my - 1;
                            if (leftDown && m.dwMousePosition.X > mx && m.dwMousePosition.X < mx + menuW - 1 &&
                                row >= 0 && row < openMenu.Items.Count)
                            {
                                openMenu.Items[row].Run();
                            }
                            continue;
                        }

                        if (m.dwEventFlags == 0 && rightDown && showSidebar && m.dwMousePosition.X < leftW && m.dwMousePosition.Y < bodyHeight)
                        {
                            var idx = SidebarEntryIndexAtRow(entries, m.dwMousePosition.Y, bodyHeight);
                            if (idx > 0 && idx < entries.Count && entries[idx].IsDetail) idx--;
                            if (idx >= 0 && idx < entries.Count && !entries[idx].IsHeader && entries[idx].BoardKey is not null)
                            {
                                selectedIndex = idx;
                                focus = FocusRegion.Sidebar;
                                OpenContextMenu(entries[idx], m.dwMousePosition.X + 1, m.dwMousePosition.Y);
                            }
                            continue;
                        }
                        if (paneDrag is { } drag && (m.dwEventFlags == Win32Console.MOUSE_MOVED || !leftDown))
                        {
                            PaneRect dragRect;
                            int dragHeaderRows;
                            lock (renderLock)
                            {
                                var dragRects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
                                dragHeaderRows = dragRects.Count > 1 ? 1 : 0;
                                dragRect = dragRects.FirstOrDefault(r => ReferenceEquals(r.Pane, drag.Pane));
                            }

                            if (dragRect.Pane is not null)
                            {
                                var buf = dragRect.Pane.Buffer;
                                var headCol = Math.Clamp(m.dwMousePosition.X - dragRect.X, 0, buf.Cols - 1);
                                var headRow = Math.Clamp(m.dwMousePosition.Y - dragRect.Y - dragHeaderRows, 0, buf.Rows - 1);
                                if (headCol != drag.HeadCol || headRow != drag.HeadRow)
                                {
                                    drag.HeadCol = headCol;
                                    drag.HeadRow = headRow;
                                    if (headCol != drag.AnchorCol || headRow != drag.AnchorRow)
                                    {
                                        drag.Moved = true;
                                    }
                                }
                            }

                            dirty = true;
                            if (leftDown)
                            {
                                continue;
                            }

                            // Mouse released.
                            paneDrag = null;
                            if (drag.Moved && dragRect.Pane is not null)
                            {
                                string text;
                                lock (renderLock)
                                {
                                    text = drag.ExtractText(dragRect.Pane.Buffer);
                                }

                                if (text.Length > 0 && WinClipboard.SetText(text))
                                {
                                    toastPane = drag.Pane;
                                    toastUntil = Environment.TickCount64 + 1400;
                                }
                                else
                                {
                                    selView = null;
                                }
                            }
                            else
                            {
                                selView = null;
                                if (drag.ClickWanted && dragRect.Pane is not null)
                                {
                                    await ClickInPaneAsync(dragRect, m.dwMousePosition.X, m.dwMousePosition.Y,
                                        (m.dwControlKeyState & (Win32Console.LEFT_CTRL_PRESSED | Win32Console.RIGHT_CTRL_PRESSED)) != 0);
                                }
                            }

                            continue;
                        }

                        if (draggingSidebarWidth)
                        {
                            if (!leftDown)
                            {
                                draggingSidebarWidth = false;
                            }
                            else if (m.dwEventFlags == Win32Console.MOUSE_MOVED)
                            {
                                var maxW = Math.Max(MinSidebarWidth, Console.WindowWidth / 2);
                                var nextW = Math.Clamp(m.dwMousePosition.X, MinSidebarWidth, maxW);
                                if (nextW != sidebarWidth)
                                {
                                    sidebarWidth = nextW;
                                    SyncAllPaneSizes();
                                }
                            }

                            dirty = true;
                            continue;
                        }

                        if (draggingSidebarDivider)
                        {
                            if (!leftDown)
                            {
                                draggingSidebarDivider = false;
                            }
                            else if (m.dwEventFlags == Win32Console.MOUSE_MOVED && bodyHeight > 0)
                            {
                                sidebarSplitRatio = Math.Clamp(m.dwMousePosition.Y / (double)bodyHeight, 0.1, 0.9);
                            }

                            dirty = true;
                            continue;
                        }

                        if (m.dwEventFlags == 0 && leftDown)
                        {
                            if (prefixActive)
                            {
                                prefixActive = false;
                                ImeModeSwitcher.Restore(prefixImeRestore);
                                prefixImeRestore = null;
                            }
                            if (showSidebar && m.dwMousePosition.X == leftW && m.dwMousePosition.Y < bodyHeight)
                            {
                                draggingSidebarWidth = true;
                                dirty = true;
                            }
                            else if (showSidebar && m.dwMousePosition.X < leftW && m.dwMousePosition.Y == SidebarSplit(bodyHeight).DividerRow)
                            {
                                draggingSidebarDivider = true;
                                dirty = true;
                            }
                            else if (showSidebar && m.dwMousePosition.X < leftW && m.dwMousePosition.Y < bodyHeight)
                            {
                                focus = FocusRegion.Sidebar;
                                var clickedIdx = SidebarEntryIndexAtRow(entries, m.dwMousePosition.Y, bodyHeight);
                                if (clickedIdx > 0 && clickedIdx < entries.Count && entries[clickedIdx].IsDetail)
                                {
                                    clickedIdx--; // branch / agent detail line belongs to the entry above
                                }
                                if (clickedIdx >= 0 && clickedIdx < entries.Count && !entries[clickedIdx].IsHeader)
                                {
                                    selectedIndex = clickedIdx;
                                    AttachEntry(entries[clickedIdx]);
                                }
                                else
                                {
                                    dirty = true;
                                }
                            }
                            else if (m.dwMousePosition.Y < bodyHeight)
                            {
                                List<PaneRect> rects;
                                lock (renderLock)
                                {
                                    rects = ComputeLayout(rootTile, wsX, wsY, wsW, wsH);
                                }

                                var hit = rects.FirstOrDefault(r =>
                                    m.dwMousePosition.X >= r.X && m.dwMousePosition.X < r.X + r.Width &&
                                    m.dwMousePosition.Y >= r.Y && m.dwMousePosition.Y < r.Y + r.Height);

                                if (hit.Pane is not null)
                                {
                                    // The first click on another card only focuses it, so it can't pick a menu option by accident.
                                    var wasFocused = focus == FocusRegion.Terminal && ReferenceEquals(focusedPane, hit.Pane);
                                    focusedPane = hit.Pane;
                                    focus = FocusRegion.Terminal;
                                    RecordLastView(hit.Pane.BoardKey);
                                    dirty = true;
                                    // Clicking on the tab header (when split) or footer row only focuses the card; drag/click starts in content rows.
                                    var hitHeaderRows = rects.Count > 1 ? 1 : 0;
                                    if (m.dwMousePosition.Y >= hit.Y + hitHeaderRows && m.dwMousePosition.Y < hit.Y + hitHeaderRows + hit.Pane.Buffer.Rows)
                                    {
                                        var startCol = Math.Clamp(m.dwMousePosition.X - hit.X, 0, hit.Pane.Buffer.Cols - 1);
                                        var startRow = Math.Clamp(m.dwMousePosition.Y - hit.Y - hitHeaderRows, 0, hit.Pane.Buffer.Rows - 1);
                                        paneDrag = new PaneDrag(hit.Pane, startRow, startCol, wasFocused);
                                        selView = paneDrag;
                                    }
                                    toastUntil = 0;
                                    toastPane = null;
                                }
                            }
                        }

                        continue;
                    }

                    if (rec.EventType != Win32Console.KEY_EVENT || rec.KeyEvent.bKeyDown == 0)
                    {
                        continue;
                    }

                    var ke = rec.KeyEvent;
                    var vk = ke.wVirtualKeyCode;
                    var scan = ke.wVirtualScanCode;

                    if (IsModifierOnlyVirtualKey(vk))
                    {
                        continue;
                    }

                    if (detachedOverlay is { } detNav)
                    {
                        var keyChar = rec.KeyEvent.UnicodeChar;
                        if (vk == Win32Console.VK_UP || keyChar == 'k')
                        {
                            var nextSel = Math.Clamp(detNav.Selected - 1, 0, detNav.Sessions.Count - 1);
                            detachedOverlay = detNav with { Selected = nextSel };
                        }
                        else if (vk == Win32Console.VK_DOWN || keyChar == 'j')
                        {
                            var nextSel = Math.Clamp(detNav.Selected + 1, 0, detNav.Sessions.Count - 1);
                            detachedOverlay = detNav with { Selected = nextSel };
                        }
                        else if (vk == Win32Console.VK_RETURN || keyChar is 'a' or 'A')
                        {
                            var target = detNav.Sessions[detNav.Selected];
                            detachedOverlay = null;
                            AttachDetachedSession(target);
                        }
                        else if (keyChar == 'X')
                        {
                            var toKill = detNav.Sessions.ToList();
                            detachedOverlay = null;
                            _ = Task.Run(async () =>
                            {
                                foreach (var s in toKill)
                                {
                                    await PylonTerminalDaemonClient.KillSessionAsync(s.SessionKey);
                                }
                                await ReloadEntriesAsync();
                            });
                        }
                        else if (keyChar is 'x' or 'd' || vk == Win32Console.VK_DELETE)
                        {
                            var target = detNav.Sessions[detNav.Selected];
                            detNav.Sessions.RemoveAt(detNav.Selected);
                            detachedOverlay = detNav.Sessions.Count == 0
                                ? null
                                : (detNav.Sessions, Math.Clamp(detNav.Selected, 0, detNav.Sessions.Count - 1));
                            _ = Task.Run(async () =>
                            {
                                await PylonTerminalDaemonClient.KillSessionAsync(target.SessionKey);
                                await ReloadEntriesAsync();
                            });
                        }
                        else if (vk == Win32Console.VK_ESCAPE || keyChar is 'q' or 'Q')
                        {
                            detachedOverlay = null;
                        }

                        dirty = true;
                        continue;
                    }

                    if (contextMenu is { } menuNav)
                    {
                        if (vk == Win32Console.VK_UP || vk == Win32Console.VK_DOWN)
                        {
                            var nextSel = Math.Clamp(menuNav.Selected + (vk == Win32Console.VK_UP ? -1 : 1), 0, menuNav.Items.Count - 1);
                            contextMenu = menuNav with { Selected = nextSel };
                        }
                        else
                        {
                            contextMenu = null;
                            if (vk == Win32Console.VK_RETURN) menuNav.Items[menuNav.Selected].Run();
                        }

                        dirty = true;
                        continue;
                    }

                    var isCtrl = (ke.dwControlKeyState & (Win32Console.LEFT_CTRL_PRESSED | Win32Console.RIGHT_CTRL_PRESSED)) != 0;
                    var ch = ke.UnicodeChar;
                    var isCtrlB = (isCtrl && (vk == Win32Console.VK_B || scan == Win32Console.SCAN_B)) || ch == '\x02';

                    if (navSection is not null)
                    {
                        var delta = vk is Win32Console.VK_UP or Win32Console.VK_LEFT || scan is Win32Console.SCAN_UP or Win32Console.SCAN_LEFT ? -1
                            : vk is Win32Console.VK_DOWN or Win32Console.VK_RIGHT || scan is Win32Console.SCAN_DOWN or Win32Console.SCAN_RIGHT ? 1
                            : 0;
                        // The list can be reloaded during the walk, so the row is looked up by key each time.
                        int RowOf(int index) => index < 0 || index >= navKeys.Count ? -1 : entries.FindIndex(en =>
                            en.Section == navSection && !en.IsHeader && string.Equals(en.BoardKey, navKeys[index], StringComparison.OrdinalIgnoreCase));

                        if (delta == 0)
                        {
                            var chosen = vk == Win32Console.VK_RETURN ? RowOf(navIndex) : -1;
                            navSection = null;
                            if (navHidSidebar)
                            {
                                showSidebar = false;
                                navHidSidebar = false;
                                SyncAllPaneSizes();
                            }

                            if (chosen >= 0)
                            {
                                selectedIndex = chosen;
                                AttachEntry(entries[chosen]); // Enter: switch to it
                            }
                            else if (navStartIndex >= 0 && navStartIndex < entries.Count)
                            {
                                selectedIndex = navStartIndex; // Esc or any other key: nothing changes
                            }

                            if (focusedPane is not null) focus = FocusRegion.Terminal;
                            dirty = true;
                            continue;
                        }

                        navIndex = KeyboardNavOrder.Step(navKeys.Count, navIndex, delta);
                        var target = RowOf(navIndex);
                        if (target >= 0)
                        {
                            selectedIndex = target; // only the highlight moves
                        }

                        dirty = true;
                        continue;
                    }

                    if (renamingPane is { } renameTarget)
                    {
                        if (vk == Win32Console.VK_ESCAPE || scan == Win32Console.SCAN_ESC)
                        {
                            renamingPane = null;
                            renameBuffer.Clear();
                        }
                        else if (vk == Win32Console.VK_RETURN)
                        {
                            var normalized = DaemonSessionResolver.NormalizePaneName(renameBuffer.ToString());
                            lock (renderLock)
                            {
                                renameTarget.PaneName = normalized;
                            }

                            renamingPane = null;
                            renameBuffer.Clear();
                            SaveLayout(syncPaneNames: true);
                            var targetKey = renameTarget.SessionKey;
                            _ = Task.Run(() => PylonTerminalDaemonClient.RenameSessionAsync(targetKey, normalized));
                        }
                        else if (vk == Win32Console.VK_BACK)
                        {
                            if (renameBuffer.Length > 0)
                            {
                                renameBuffer.Length--;
                            }
                        }
                        else if (ch >= 0x20 && !char.IsControl(ch) && ch is not '/' and not '\\' && renameBuffer.Length < 32)
                        {
                            renameBuffer.Append(ch);
                        }

                        dirty = true;
                        continue;
                    }

                    // Prefix mode (Ctrl+B) — 100% IME-independent via hardware scan code + VK + Hangul/ASCII fallback
                    if (prefixActive)
                    {
                        prefixActive = false;
                        ImeModeSwitcher.Restore(prefixImeRestore);
                        prefixImeRestore = null;

                        if (vk == Win32Console.VK_ESCAPE || scan == Win32Console.SCAN_ESC || isCtrlB)
                        {
                            dirty = true;
                            continue;
                        }

                        if ((vk == Win32Console.VK_OEM_COMMA || scan == Win32Console.SCAN_COMMA || ch == ',') && focusedPane is not null)
                        {
                            renamingPane = focusedPane;
                            renameBuffer.Clear();
                            if (!string.IsNullOrWhiteSpace(focusedPane.PaneName))
                            {
                                renameBuffer.Append(focusedPane.PaneName);
                            }
                            dirty = true;
                            continue;
                        }

                        if (vk == Win32Console.VK_Q || scan == Win32Console.SCAN_Q || ch is 'q' or 'Q' or 'ㅂ' or 'ㅃ')
                        {
                            running = false;
                            break;
                        }

                        if (vk == Win32Console.VK_V || scan == Win32Console.SCAN_V || ch is 'v' or 'V' or 'ㅍ')
                        {
                            SplitFocusedPane(SplitAxis.Vertical);
                            continue;
                        }

                        if (vk == Win32Console.VK_OEM_MINUS || vk == Win32Console.VK_SUBTRACT ||
                            scan == Win32Console.SCAN_MINUS || scan == Win32Console.SCAN_NUM_MINUS || ch == '-')
                        {
                            SplitFocusedPane(SplitAxis.Horizontal);
                            continue;
                        }

                        if (vk == Win32Console.VK_X || scan == Win32Console.SCAN_X || ch is 'x' or 'X' or 'ㅌ')
                        {
                            CloseFocusedPane();
                            continue;
                        }

                        var walkWorkspaces = vk == Win32Console.VK_W || scan == Win32Console.SCAN_W || ch is 'w' or 'W' or 'ㅈ' or 'ㅉ';
                        var walkAgents = vk == Win32Console.VK_A || scan == Win32Console.SCAN_A || ch is 'a' or 'A' or 'ㅁ';
                        if (walkWorkspaces || walkAgents)
                        {
                            navSection = walkWorkspaces ? "ws" : "agent";
                            navKeys = entries
                                .Where(en => en.Section == navSection && !en.IsHeader && en.BoardKey is not null)
                                .Select(en => en.BoardKey!)
                                .ToList();
                            var current = selectedIndex >= 0 && selectedIndex < entries.Count ? entries[selectedIndex].BoardKey : focusedPane?.BoardKey;
                            navIndex = navKeys.FindIndex(k => string.Equals(k, current, StringComparison.OrdinalIgnoreCase));
                            navStartIndex = selectedIndex;
                            if (!showSidebar)
                            {
                                // The walk happens in the sidebar: show it until the walk ends.
                                showSidebar = true;
                                navHidSidebar = true;
                                SyncAllPaneSizes();
                            }

                            dirty = true;
                            continue;
                        }

                        if (vk == Win32Console.VK_L || scan == Win32Console.SCAN_L || ch is 'l' or 'L' or 'ㅣ')
                        {
                            showSidebar = !showSidebar;
                            if (!showSidebar && focusedPane is not null)
                            {
                                focus = FocusRegion.Terminal;
                            }
                            SyncAllPaneSizes();
                            dirty = true;
                            continue;
                        }

                        if (vk == Win32Console.VK_R || scan == Win32Console.SCAN_R || ch is 'r' or 'R' or 'ㄱ' or 'ㄲ')
                        {
                            screenPainter.Invalidate();
                            focusedPane?.Session.RequestRedraw();
                            dirty = true;
                            continue;
                        }

                        if (vk == Win32Console.VK_LEFT || scan == Win32Console.SCAN_LEFT)
                        {
                            MoveSpatialFocus("left");
                            continue;
                        }

                        if (vk == Win32Console.VK_RIGHT || scan == Win32Console.SCAN_RIGHT)
                        {
                            MoveSpatialFocus("right");
                            continue;
                        }

                        if (vk == Win32Console.VK_UP || scan == Win32Console.SCAN_UP)
                        {
                            MoveSpatialFocus("up");
                            continue;
                        }

                        if (vk == Win32Console.VK_DOWN || scan == Win32Console.SCAN_DOWN)
                        {
                            MoveSpatialFocus("down");
                            continue;
                        }

                        dirty = true;
                        continue;
                    }

                    if (isCtrlB)
                    {
                        prefixActive = true;
                        // Hangul IME would hold the next letter in composition (needs two presses) — switch to English for the prefix.
                        prefixImeRestore = ImeModeSwitcher.ForceAlphanumeric();
                        dirty = true;
                        continue;
                    }

                    if (focus == FocusRegion.Terminal && focusedPane is not null)
                    {
                        var pasteCtrl = (ke.dwControlKeyState & (Win32Console.LEFT_CTRL_PRESSED | Win32Console.RIGHT_CTRL_PRESSED)) != 0;
                        var pasteAlt = (ke.dwControlKeyState & (Win32Console.LEFT_ALT_PRESSED | Win32Console.RIGHT_ALT_PRESSED)) != 0;
                        if (TuiPasteBurst.IsClipboardPasteShortcut(vk, pasteCtrl, pasteAlt))
                        {
                            var clip = WinClipboard.GetText();
                            if (!string.IsNullOrEmpty(clip))
                            {
                                await PasteIntoFocusedPaneAsync(clip);
                            }
                            continue;
                        }

                        if (TryCollectMultilinePasteBurst(inputRecords, i, count, out var burstText, out var consumed))
                        {
                            await PasteIntoFocusedPaneAsync(burstText);
                            i += consumed - 1;
                            continue;
                        }
                    }

                    if (focus == FocusRegion.Sidebar)
                    {
                        if (vk is Win32Console.VK_Q or Win32Console.VK_ESCAPE)
                        {
                            running = false;
                            break;
                        }

                        if (vk == Win32Console.VK_UP)
                        {
                            selectedIndex = MoveSelection(entries, selectedIndex, -1);
                            dirty = true;
                        }
                        else if (vk == Win32Console.VK_DOWN)
                        {
                            selectedIndex = MoveSelection(entries, selectedIndex, 1);
                            dirty = true;
                        }
                        else if (vk == Win32Console.VK_RETURN && selectedIndex >= 0 && selectedIndex < entries.Count)
                        {
                            AttachEntry(entries[selectedIndex]);
                        }
                        else if ((vk == Win32Console.VK_TAB || vk == Win32Console.VK_RIGHT) && focusedPane is not null)
                        {
                            focus = FocusRegion.Terminal;
                            dirty = true;
                        }
                        else if (vk == Win32Console.VK_R)
                        {
                            _ = Task.Run(ReloadEntriesAsync);
                        }
                    }
                    else if (focusedPane is not null)
                    {
                        // Typing returns a scrolled-back card to live output. (No local clear on agent launch:
                        // wiping only our model desyncs it from ConPTY and garbles the agent's first frame.)
                        TerminalKeyboardState keyboardState;
                        lock (renderLock)
                        {
                            if (focusedPane.Buffer.ScrollOffset > 0)
                            {
                                focusedPane.Buffer.ResetViewport();
                                dirty = true;
                            }

                            keyboardState = focusedPane.Buffer.KeyboardState;
                        }

                        var activeAgent = focusedPane.ActiveAgent;
                        string seq;
                        if (TryCollectVtKeySequence(inputRecords, i, count, keyboardState, activeAgent, out var translatedVt, out var vtConsumed))
                        {
                            seq = translatedVt;
                            i += vtConsumed - 1;
                        }
                        else
                        {
                            var effectiveVk = TerminalKeys.ResolveVirtualKey(vk, scan, ch);
                            var isShift = (ke.dwControlKeyState & Win32Console.SHIFT_PRESSED) != 0;
                            var isAlt = (ke.dwControlKeyState & (Win32Console.LEFT_ALT_PRESSED | Win32Console.RIGHT_ALT_PRESSED)) != 0;
                            if (!isShift &&
                                IsShiftFallbackKey(effectiveVk, ch) &&
                                Win32Console.IsShiftKeyPhysicallyDown())
                            {
                                isShift = true;
                            }

                            seq = TerminalKeys.EncodeKey(
                                effectiveVk,
                                scan,
                                ch,
                                ke.dwControlKeyState,
                                ctrl: isCtrl,
                                shift: isShift,
                                alt: isAlt,
                                keyboard: keyboardState,
                                activeAgent: activeAgent);
                        }

                        if (!string.IsNullOrEmpty(seq))
                        {
                            var agentBefore = focusedPane.ActiveAgent;
                            focusedPane.Presence.OnInput(seq);
                            var statusChanged = focusedPane.StatusTracker.OnInput(seq)
                                | focusedPane.StatusTracker.SetActiveAgent(focusedPane.ActiveAgent, focusedPane.WorkingDirectory);
                            if (statusChanged)
                            {
                                dirty = true;
                            }
                            if (agentBefore != focusedPane.ActiveAgent)
                            {
                                _ = Task.Run(ReloadEntriesAsync);
                            }

                            await focusedPane.Session.SendInputAsync(seq);
                        }
                    }
                }

                if (dirty)
                {
                    dirty = false;
                    RenderScreen();
                    NoteOutOfDatePtySizes();
                }
            }

            if (ptyResizeCoalescer.ShouldFlush(Environment.TickCount64, force: true))
            {
                FlushPendingPtySizes();
            }
        }
        finally
        {
            ImeModeSwitcher.Restore(prefixImeRestore);
            cardServer.Dispose();
            stateWatcher?.Dispose();
            layoutWatcher?.Dispose();
            DetachAllPanes(rootTile);

            try { Console.Write("\x1b[?7h\x1b[?25h\x1b[?1049l"); } catch { }
            try { consoleScope.Dispose(); } catch { }
            try { Console.TreatControlCAsInput = prevTreatCtrlC; } catch { }
            try { Console.OutputEncoding = prevOutEnc; } catch { }
            try { Console.InputEncoding = prevInEnc; } catch { }
        }

        return 0;
    }

    /// <summary>
    /// Collect a multi-line paste injected as consecutive KEY_EVENTs. Returns false for a lone
    /// Enter, Shift+Enter, Shift+Tab, or IME syllable so those keep their normal key path.
    /// </summary>
    private static bool TryCollectMultilinePasteBurst(
        Win32Console.INPUT_RECORD[] records,
        int start,
        int count,
        out string text,
        out int consumed)
    {
        text = string.Empty;
        consumed = 0;
        var chars = new StringBuilder();
        var i = start;
        while (i < count)
        {
            var rec = records[i];
            if (rec.EventType != Win32Console.KEY_EVENT)
            {
                break;
            }

            var ke = rec.KeyEvent;
            if (ke.bKeyDown == 0)
            {
                i++;
                continue;
            }

            if (IsModifierOnlyVirtualKey(ke.wVirtualKeyCode))
            {
                i++;
                continue;
            }

            var ctrl = (ke.dwControlKeyState & (Win32Console.LEFT_CTRL_PRESSED | Win32Console.RIGHT_CTRL_PRESSED)) != 0;
            var alt = (ke.dwControlKeyState & (Win32Console.LEFT_ALT_PRESSED | Win32Console.RIGHT_ALT_PRESSED)) != 0;
            var shift = (ke.dwControlKeyState & Win32Console.SHIFT_PRESSED) != 0;
            if (ctrl || alt)
            {
                break;
            }

            var ch = ke.UnicodeChar;
            if (ch == '\0' && ke.wVirtualKeyCode == Win32Console.VK_RETURN)
            {
                ch = '\r';
            }

            // Shift+Enter / Shift+Tab must stay on the TerminalKeys path, not become paste text.
            var effVk = TerminalKeys.ResolveVirtualKey(ke.wVirtualKeyCode, ke.wVirtualScanCode, ch);
            if (shift && (effVk == Win32Console.VK_RETURN || ch == '\r' ||
                          effVk == Win32Console.VK_TAB || ch == '\t'))
            {
                break;
            }

            if (!TuiPasteBurst.IsPasteTextChar(ch))
            {
                break;
            }

            chars.Append(ch == '\n' ? '\r' : ch);
            i++;
        }

        consumed = i - start;
        if (consumed <= 0 || !TuiPasteBurst.IsMultilineBurst(chars.ToString().AsSpan()))
        {
            consumed = 0;
            return false;
        }

        text = chars.ToString();
        return true;
    }

    /// <summary>
    /// Detects a VT/Kitty/modifyOtherKeys escape sequence delivered as raw character KEY_EVENTs
    /// (e.g. CSI Z, CSI 9;2u, CSI 27;2;9~ from an outer terminal) and translates it atomically
    /// according to the pane's active keyboard protocol.
    /// </summary>
    private static bool TryCollectVtKeySequence(
        Win32Console.INPUT_RECORD[] records,
        int start,
        int count,
        TerminalKeyboardState keyboard,
        AgentType? activeAgent,
        out string translated,
        out int consumed)
    {
        translated = string.Empty;
        consumed = 0;

        if (start >= count || records[start].EventType != Win32Console.KEY_EVENT ||
            records[start].KeyEvent.bKeyDown == 0 || records[start].KeyEvent.UnicodeChar != '\x1b')
        {
            return false;
        }

        Span<char> seq = stackalloc char[24];
        var len = 0;
        var i = start;
        var completed = false;
        while (i < count && len < seq.Length)
        {
            var rec = records[i];
            if (rec.EventType != Win32Console.KEY_EVENT)
            {
                break;
            }

            var ke = rec.KeyEvent;
            if (ke.bKeyDown == 0 || IsModifierOnlyVirtualKey(ke.wVirtualKeyCode))
            {
                i++;
                continue;
            }

            var ch = ke.UnicodeChar;
            if (ch == '\0')
            {
                break;
            }

            seq[len++] = ch;
            i++;

            if (len == 2 && ch != '[')
            {
                return false;
            }

            if (len >= 3 && ch >= '@' && ch <= '~')
            {
                completed = true;
                break;
            }
        }

        if (!completed)
        {
            return false;
        }

        if (!TerminalKeys.TryTranslateVtKeySequence(seq[..len], keyboard, activeAgent, out translated))
        {
            return false;
        }

        consumed = i - start;
        return true;
    }

    private static bool IsShiftFallbackKey(ushort vk, char ch) =>
        vk is Win32Console.VK_TAB or Win32Console.VK_RETURN or Win32Console.VK_BACK or Win32Console.VK_ESCAPE
            or Win32Console.VK_SPACE or Win32Console.VK_UP or Win32Console.VK_DOWN or Win32Console.VK_LEFT
            or Win32Console.VK_RIGHT or Win32Console.VK_HOME or Win32Console.VK_END or Win32Console.VK_INSERT
            or Win32Console.VK_DELETE or Win32Console.VK_PRIOR or Win32Console.VK_NEXT
        || (vk >= Win32Console.VK_F1 && vk <= Win32Console.VK_F12)
        || ch is '\t' or '\r';

    /// <summary>
    /// Builds a single-row ANSI footer for a TUI pane with right-aligned Mode badge, Model, and Effort.
    /// Guarantees the visible column count matches <paramref name="width"/> without overflowing narrow panes.
    /// </summary>
    internal static string BuildPaneFooterAnsi(int width, AgentSessionStatus status, string barBg = BgSurface)
    {
        if (width <= 0)
        {
            return string.Empty;
        }

        if (!status.HasAny)
        {
            return barBg + new string(' ', width) + "\x1b[0m";
        }

        var segments = new List<(string Text, string Style)>();

        if (status.HasMode && !string.IsNullOrWhiteSpace(status.ModeLabel))
        {
            var (fg, bg) = ModeBadgeAnsi(status.ModeColorKey);
            segments.Add(($" ● {status.ModeLabel} ", bg + fg));
        }

        var model = status.DisplayModel;
        if (!string.IsNullOrWhiteSpace(model))
        {
            if (segments.Count > 0)
            {
                segments.Add((" · ", barBg + FgMuted));
            }

            segments.Add((model, barBg + FgPrimary));
        }

        var effort = status.EffortLabel;
        if (!string.IsNullOrWhiteSpace(effort))
        {
            if (segments.Count > 0)
            {
                segments.Add((" · ", barBg + FgMuted));
            }

            segments.Add((effort, barBg + EffortAnsi(status.EffortColorKey)));
        }

        // Right margin of 1 column when space permits.
        const int rightMargin = 1;
        var available = Math.Max(0, width - rightMargin);
        var totalCols = segments.Sum(s => DisplayWidth(s.Text));

        // If the full footer is wider than the pane, trim from the left (keeping right-aligned mode/model/effort tidy).
        if (totalCols > available)
        {
            var sbPlain = new StringBuilder();
            foreach (var seg in segments)
            {
                sbPlain.Append(seg.Text);
            }

            var fitted = TailThatFits(sbPlain.ToString(), available);
            var pad = Math.Max(0, width - DisplayWidth(fitted) - rightMargin);
            var trail = Math.Max(0, width - pad - DisplayWidth(fitted));
            return $"{barBg}{new string(' ', pad)}{FgSecondary}{fitted}{new string(' ', trail)}\x1b[0m";
        }

        var leftPad = Math.Max(0, width - totalCols - rightMargin);
        var sb = new StringBuilder(width * 2);
        sb.Append(barBg);
        if (leftPad > 0)
        {
            sb.Append(' ', leftPad);
        }

        foreach (var (text, style) in segments)
        {
            sb.Append(style).Append(text);
        }

        sb.Append(barBg).Append(' ', Math.Max(0, width - leftPad - totalCols)).Append("\x1b[0m");
        return sb.ToString();
    }

    private static (string Fg, string Bg) ModeBadgeAnsi(string colorKey) => colorKey switch
    {
        "auto" => (FgModeAuto, BgModeAuto),
        "plan" => (FgModePlan, BgModePlan),
        "acceptEdits" => (FgModeAcceptEdits, BgModeAcceptEdits),
        "bypass" => (FgModeBypass, BgModeBypass),
        "dontAsk" => (FgModeDontAsk, BgModeDontAsk),
        "readOnly" => (FgModeReadOnly, BgModeReadOnly),
        _ => (FgModeDefault, BgModeDefault)
    };

    private static string EffortAnsi(string colorKey) => colorKey switch
    {
        "medium" => FgEffortMedium,
        "high" => FgEffortHigh,
        "xhigh" => FgEffortXHigh,
        "max" => FgEffortMax,
        "auto" => FgEffortAuto,
        _ => FgEffortLow
    };
    private static bool IsModifierOnlyVirtualKey(ushort vk) => vk is
        0x10 or 0x11 or 0x12 or 0x14 or 0x15 or 0x17 or 0x18 or 0x19 or
        0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    private static int MoveSelection(List<SidebarEntry> entries, int current, int delta)
    {
        if (entries.Count == 0) return 0;
        var idx = current;
        for (var step = 0; step < entries.Count; step++)
        {
            idx = ((idx + delta) % entries.Count + entries.Count) % entries.Count;
            if (!entries[idx].IsHeader) return idx;
        }
        return current;
    }

    private static int MoveSelectionInSection(List<SidebarEntry> entries, int current, int delta, string section)
    {
        var candidates = Enumerable.Range(0, entries.Count)
            .Where(i => !entries[i].IsHeader && entries[i].Section == section)
            .ToList();
        if (candidates.Count == 0) return current;

        var pos = candidates.IndexOf(current);
        if (pos < 0) return delta > 0 ? candidates[0] : candidates[^1];
        return candidates[Math.Clamp(pos + delta, 0, candidates.Count - 1)];
    }

    // Blank paths mean "here" in the TUI (a project without a recorded root opens where pylon was started).
    private static string NormalizePath(string path) =>
        WorkspacePath.Normalize(path) is { Length: > 0 } normalized ? normalized : Environment.CurrentDirectory;

    private static int DisplayCols(string text) => text.Sum(ch => IsWideChar(ch) ? 2 : 1);

    /// <summary>The end of <paramref name="text"/> that fits in <paramref name="cols"/> screen columns ("…" marks a cut start).</summary>
    private static string TailThatFits(string text, int cols)
    {
        if (DisplayCols(text) <= cols)
        {
            return text;
        }

        var used = 1; // the "…"
        var start = text.Length;
        while (start > 0 && used + (IsWideChar(text[start - 1]) ? 2 : 1) <= cols)
        {
            start--;
            used += IsWideChar(text[start]) ? 2 : 1;
        }

        return cols < 1 ? string.Empty : "…" + text[start..];
    }

    private static string TruncatePlain(string text, int maxWidth, out int usedCols)
    {
        usedCols = 0;
        if (maxWidth <= 0 || string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(maxWidth);
        foreach (var ch in text)
        {
            var chWidth = IsWideChar(ch) ? 2 : 1;
            if (usedCols + chWidth > maxWidth) break;
            sb.Append(ch);
            usedCols += chWidth;
        }
        return sb.ToString();
    }

    private static int DisplayWidth(string text) => text.Sum(c => IsWideChar(c) ? 2 : 1);

    private static string PadOrTruncatePlain(string text, int width)
    {
        if (width <= 0) return string.Empty;
        var sb = new StringBuilder(width);
        var cols = 0;
        foreach (var ch in text)
        {
            var chWidth = IsWideChar(ch) ? 2 : 1;
            if (cols + chWidth > width) break;
            sb.Append(ch);
            cols += chWidth;
        }
        if (cols < width) sb.Append(' ', width - cols);
        return sb.ToString();
    }

    private static bool IsWideChar(char c) =>
        (c >= 0x1100 && c <= 0x115F) ||
        (c >= 0x2E80 && c <= 0xA4CF) ||
        (c >= 0xAC00 && c <= 0xD7A3) ||
        (c >= 0xF900 && c <= 0xFAFF) ||
        (c >= 0xFE10 && c <= 0xFE6F) ||
        (c >= 0xFF00 && c <= 0xFF60);

    private static class WinClipboard
    {
        [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr mem);

        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;

        public static bool SetText(string text)
        {
            text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            var mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)((text.Length + 1) * 2));
            if (mem == IntPtr.Zero)
            {
                return false;
            }

            var ptr = GlobalLock(mem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(mem);
                return false;
            }

            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
            GlobalUnlock(mem);

            var opened = false;
            for (var i = 0; i < 10 && !(opened = OpenClipboard(IntPtr.Zero)); i++)
            {
                Thread.Sleep(15);
            }

            if (!opened)
            {
                GlobalFree(mem);
                return false;
            }

            try
            {
                EmptyClipboard();
                if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero)
                {
                    GlobalFree(mem);
                    return false;
                }

                return true; // the clipboard owns the memory now
            }
            finally
            {
                CloseClipboard();
            }
        }

        public static string? GetText()
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                return null;
            }

            var opened = false;
            for (var i = 0; i < 10 && !(opened = OpenClipboard(IntPtr.Zero)); i++)
            {
                Thread.Sleep(15);
            }

            if (!opened)
            {
                return null;
            }

            try
            {
                var handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                var ptr = GlobalLock(handle);
                if (ptr == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(ptr);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
    }

    private static class Win32Console
    {
        public const int STD_INPUT_HANDLE = -10;
        public const int STD_OUTPUT_HANDLE = -11;

        public const uint ENABLE_PROCESSED_INPUT = 0x0001;
        public const uint ENABLE_LINE_INPUT = 0x0002;
        public const uint ENABLE_ECHO_INPUT = 0x0004;
        public const uint ENABLE_WINDOW_INPUT = 0x0008;
        public const uint ENABLE_MOUSE_INPUT = 0x0010;
        public const uint ENABLE_QUICK_EDIT_MODE = 0x0040;
        public const uint ENABLE_EXTENDED_FLAGS = 0x0080;
        public const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;
        public const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

        public const ushort KEY_EVENT = 0x0001;
        public const ushort MOUSE_EVENT = 0x0002;
        public const ushort WINDOW_BUFFER_SIZE_EVENT = 0x0004;

        public const uint FROM_LEFT_1ST_BUTTON_PRESSED = 0x0001;
        public const uint RIGHTMOST_BUTTON_PRESSED = 0x0002;
        public const uint MOUSE_WHEELED = 0x0004;
        public const uint MOUSE_MOVED = 0x0001;

        public const uint RIGHT_CTRL_PRESSED = 0x0004;
        public const uint LEFT_CTRL_PRESSED = 0x0008;
        public const uint RIGHT_ALT_PRESSED = 0x0001;
        public const uint LEFT_ALT_PRESSED = 0x0002;
        public const uint SHIFT_PRESSED = 0x0010;

        public const ushort VK_BACK = 0x08;
        public const ushort VK_TAB = 0x09;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_ESCAPE = 0x1B;
        public const ushort VK_SPACE = 0x20;
        public const ushort VK_PRIOR = 0x21;
        public const ushort VK_NEXT = 0x22;
        public const ushort VK_END = 0x23;
        public const ushort VK_HOME = 0x24;
        public const ushort VK_LEFT = 0x25;
        public const ushort VK_UP = 0x26;
        public const ushort VK_RIGHT = 0x27;
        public const ushort VK_DOWN = 0x28;
        public const ushort VK_INSERT = 0x2D;
        public const ushort VK_DELETE = 0x2E;
        public const ushort VK_F1 = 0x70;
        public const ushort VK_F12 = 0x7B;
        public const ushort VK_B = 0x42;
        public const ushort VK_L = 0x4C;
        public const ushort VK_Q = 0x51;
        public const ushort VK_R = 0x52;
        public const ushort VK_V = 0x56;
        public const ushort VK_W = 0x57;
        public const ushort VK_N = 0x4E;
        public const ushort VK_A = 0x41;
        public const ushort VK_X = 0x58;
        public const ushort VK_SUBTRACT = 0x6D;
        public const ushort VK_OEM_COMMA = 0xBC;
        public const ushort VK_OEM_MINUS = 0xBD;

        // Hardware PS/2 Set-1 scan codes (100% invariant under Korean/English IME even when VK == VK_PROCESSKEY)
        public const ushort SCAN_ESC = 0x01;
        public const ushort SCAN_MINUS = 0x0C;
        public const ushort SCAN_TAB = 0x0F;
        public const ushort SCAN_Q = 0x10;
        public const ushort SCAN_W = 0x11;
        public const ushort SCAN_R = 0x13;
        public const ushort SCAN_A = 0x1E;
        public const ushort SCAN_L = 0x26;
        public const ushort SCAN_X = 0x2D;
        public const ushort SCAN_V = 0x2F;
        public const ushort SCAN_N = 0x31;
        public const ushort SCAN_B = 0x30;
        public const ushort SCAN_COMMA = 0x33;
        public const ushort SCAN_UP = 0x48;
        public const ushort SCAN_NUM_MINUS = 0x4A;
        public const ushort SCAN_LEFT = 0x4B;
        public const ushort SCAN_RIGHT = 0x4D;
        public const ushort SCAN_DOWN = 0x50;

        [StructLayout(LayoutKind.Sequential)]
        public struct COORD { public short X; public short Y; }

        [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
        public struct KEY_EVENT_RECORD
        {
            [FieldOffset(0)] public int bKeyDown;
            [FieldOffset(4)] public ushort wRepeatCount;
            [FieldOffset(6)] public ushort wVirtualKeyCode;
            [FieldOffset(8)] public ushort wVirtualScanCode;
            [FieldOffset(10)] public char UnicodeChar;
            [FieldOffset(12)] public uint dwControlKeyState;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSE_EVENT_RECORD
        {
            public COORD dwMousePosition;
            public uint dwButtonState;
            public uint dwControlKeyState;
            public uint dwEventFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOW_BUFFER_SIZE_RECORD { public COORD dwSize; }

        [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
        public struct INPUT_RECORD
        {
            [FieldOffset(0)] public ushort EventType;
            [FieldOffset(4)] public KEY_EVENT_RECORD KeyEvent;
            [FieldOffset(4)] public MOUSE_EVENT_RECORD MouseEvent;
            [FieldOffset(4)] public WINDOW_BUFFER_SIZE_RECORD WindowBufferSizeEvent;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNumberOfConsoleInputEvents(IntPtr hConsoleInput, out uint lpcNumberOfEvents);

        [DllImport("kernel32.dll", EntryPoint = "ReadConsoleInputW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ReadConsoleInput(IntPtr hConsoleInput, [Out] INPUT_RECORD[] lpBuffer, uint nLength, out uint lpNumberOfEventsRead);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public static bool IsShiftKeyPhysicallyDown() =>
            OperatingSystem.IsWindows() && (GetAsyncKeyState(0x10) & 0x8000) != 0;

        public sealed class ConsoleModeScope : IDisposable
        {
            public IntPtr StdIn { get; }
            private readonly IntPtr _stdOut;
            private readonly uint _origInMode;
            private readonly uint _origOutMode;
            private readonly bool _hasIn;
            private readonly bool _hasOut;

            public ConsoleModeScope(IntPtr stdIn, IntPtr stdOut, uint origInMode, bool hasIn, uint origOutMode, bool hasOut)
            {
                StdIn = stdIn;
                _stdOut = stdOut;
                _origInMode = origInMode;
                _hasIn = hasIn;
                _origOutMode = origOutMode;
                _hasOut = hasOut;
            }

            public void Dispose()
            {
                if (_hasIn && StdIn != IntPtr.Zero) ConsoleNative.SetConsoleMode(StdIn, _origInMode);
                if (_hasOut && _stdOut != IntPtr.Zero) ConsoleNative.SetConsoleMode(_stdOut, _origOutMode);
            }
        }

        public static ConsoleModeScope EnterRawMouseAndVtMode()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new ConsoleModeScope(IntPtr.Zero, IntPtr.Zero, 0, false, 0, false);
            }

            var stdIn = ConsoleNative.GetStdHandle(STD_INPUT_HANDLE);
            var stdOut = ConsoleNative.GetStdHandle(STD_OUTPUT_HANDLE);

            uint origIn = 0;
            var hasIn = stdIn != IntPtr.Zero && ConsoleNative.GetConsoleMode(stdIn, out origIn);
            if (hasIn)
            {
                var nextIn = (origIn & ~(ENABLE_QUICK_EDIT_MODE | ENABLE_PROCESSED_INPUT | ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_VIRTUAL_TERMINAL_INPUT))
                             | ENABLE_EXTENDED_FLAGS
                             | ENABLE_MOUSE_INPUT
                             | ENABLE_WINDOW_INPUT;
                ConsoleNative.SetConsoleMode(stdIn, nextIn);
            }

            uint origOut = 0;
            var hasOut = stdOut != IntPtr.Zero && ConsoleNative.GetConsoleMode(stdOut, out origOut);
            if (hasOut)
            {
                ConsoleNative.SetConsoleMode(stdOut, origOut | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
            }

            return new ConsoleModeScope(stdIn, stdOut, origIn, hasIn, origOut, hasOut);
        }

        public static int ReadAvailableInputs(IntPtr stdIn, INPUT_RECORD[] buffer)
        {
            if (!OperatingSystem.IsWindows() || stdIn == IntPtr.Zero) return 0;
            if (!GetNumberOfConsoleInputEvents(stdIn, out var available) || available == 0) return 0;
            var toRead = (uint)Math.Min(buffer.Length, available);
            return ReadConsoleInput(stdIn, buffer, toRead, out var read) ? (int)read : 0;
        }
    }
}
