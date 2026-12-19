using Pylon.Core.Terminal;
using System.Runtime.InteropServices;
using System.Text;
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
/// - Ctrl+B → w / a (pick a workspace / agent with the arrows, Enter switches), Shift+N (add a folder as a workspace)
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

        /// <summary>Agent running in this card (launch/typed command or its title; ends when the shell returns).</summary>
        public AgentPresenceTracker Presence { get; } = new(AgentPresenceTracker.DefaultPromptResetGracePeriod);
        public AgentType? ActiveAgent => Presence.ActiveAgent;
        private int _ptyCols;
        private int _ptyRows;

        public TerminalPane(string title, string workingDirectory, string sessionKey, DaemonPowerShellSession session, VtScreenBuffer buffer)
        {
            Title = title;
            WorkingDirectory = workingDirectory;
            SessionKey = sessionKey;
            Session = session;
            Buffer = buffer;
            _ptyCols = buffer.Cols;
            _ptyRows = buffer.Rows;
        }

        /// <summary>
        /// Resizes the local screen model and ConPTY to the SAME size. Any difference between the two makes
        /// the agent draw for one width while we lay it out for another (misplaced lines / cursor).
        /// Caller must hold the render lock.
        /// </summary>
        public void ApplySize(int cols, int rows)
        {
            Buffer.Resize(cols, rows);
            if (Buffer.Cols == _ptyCols && Buffer.Rows == _ptyRows)
            {
                return;
            }

            _ptyCols = Buffer.Cols;
            _ptyRows = Buffer.Rows;
            Session.Resize(_ptyCols, _ptyRows);
        }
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

    public static async Task<int> RunAsync()
    {
        var prevOutEnc = Console.OutputEncoding;
        var prevInEnc = Console.InputEncoding;
        var prevTreatCtrlC = Console.TreatControlCAsInput;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.TreatControlCAsInput = true;

        var consoleScope = Win32Console.EnterRawMouseAndVtMode();

        try
        {
            // Keep ~/.pylon/hooks/pylon-hook.ps1 updated so hooks route to pylon-pty-daemon in TUI-only mode.
            new PylonPluginInstallerService().EnsureHookScript();
        }
        catch
        {
            // Non-fatal if hook directory is read-only.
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

        // Bottom-line question/notice (e.g. "clean up this worktree?"). OnYes null = notice, any key dismisses.
        (string Title, string Message, Func<Task>? OnYes)? pendingPrompt = null;

        // Right-click menu on a sidebar entry, and a one-line text input (e.g. new branch name).
        (int X, int Y, List<(string Label, Action Run)> Items, int Selected)? contextMenu = null;
        (string Title, StringBuilder Text, Func<string, Task> Submit)? textInput = null;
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

        void SyncAllPaneSizes()
        {
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            lock (renderLock)
            {
                foreach (var pr in ComputeLayout(rootTile, wsX, wsY, wsW, wsH))
                {
                    // Single title row at top; no side/bottom box borders.
                    pr.Pane.ApplySize(pr.Width, Math.Max(1, pr.Height - 1));
                }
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
                    var col = Math.Clamp(mouseX - pr.X + 1, 1, buf.Cols);
                    var row = Math.Clamp(mouseY - pr.Y, 1, buf.Rows);
                    var button = up ? 64 : 65;
                    var one = buf.MouseSgrEncoding
                        ? $"\x1b[<{button};{col};{row}M"
                        : $"\x1b[M{(char)(32 + button)}{(char)(32 + Math.Min(col, 223))}{(char)(32 + Math.Min(row, 223))}";
                    forward = string.Concat(Enumerable.Repeat(one, count));
                }
                else if (buf.IsAlternateScreen)
                {
                    forward = string.Concat(Enumerable.Repeat(up ? "\x1b[A" : "\x1b[B", count * 3));
                }
                else if (buf.ScrollViewport((up ? 3 : -3) * count))
                {
                    dirty = true;
                }
            }

            if (forward is not null)
            {
                await pane.Session.SendInputAsync(forward);
            }
        }

        // Left click inside a card's content (row 0 of the rect is the title bar). Only the live screen is
        // clickable; a scrolled-back view shows rows that no longer match what the app draws.
        async Task ClickInPaneAsync(PaneRect pr, int mouseX, int mouseY, bool ctrl)
        {
            var pane = pr.Pane;
            string? keys = null;
            string? open = null;
            lock (renderLock)
            {
                var buf = pane.Buffer;
                var col = mouseX - pr.X;
                var row = mouseY - pr.Y - 1;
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

            session.OutputReceived += (_, chunk) =>
            {
                if (string.IsNullOrEmpty(chunk)) return;

                var before = pane.ActiveAgent;
                pane.Presence.OnOutput(chunk);
                var agentChanged = before != pane.ActiveAgent;

                var oscCwd = TerminalTranscriptBuffer.TryExtractOscWorkingDirectory(chunk);
                string? promptCwd;
                lock (renderLock)
                {
                    pane.Buffer.Feed(chunk);
                    promptCwd = oscCwd is null ? pane.Buffer.ShellPromptFolder() : null;
                    dirty = true;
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
            };

            session.Start();
            if (!session.WasReattached)
            {
                pane.Presence.OnLaunchCommand(startupCommand);
            }
            else if (!pane.ActiveAgent.HasValue &&
                     !string.IsNullOrWhiteSpace(session.InitialActiveAgent) &&
                     AgentTypeMetadata.TryParseAgentType(session.InitialActiveAgent, out var daemonAgent))
            {
                pane.Presence.OnHookAgent(daemonAgent);
            }

            if (!string.IsNullOrWhiteSpace(startupCommand))
            {
                _ = ResumeIfReattachedToIdleShellAsync(pane, startupCommand);
            }

            // Nudge ConPTY resize AFTER the async pipe finishes connecting so already-running sessions
            // redraw cleanly into the exact pane dimensions.
            // Use the pane's size at the time it fires (not the one it was created with): the window may have
            // settled to a different size meanwhile, and resizing ConPTY back to the stale one would leave it
            // out of step with the screen model.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(180);
                    if (!session.IsRunning) return;
                    if (buf.Cols > 14)
                    {
                        session.Resize(buf.Cols - 1, buf.Rows);
                        await Task.Delay(40);
                    }
                    if (!session.IsRunning) return;
                    session.Resize(buf.Cols, buf.Rows);
                }
                catch
                {
                    // Ignore if pane detached before nudge.
                }
            });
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

            var (wtId, projId) = AgentActivityBoard.ParseKey(entry.BoardKey);
            if (projId is not null && CurrentBranch(entry.WorkingDirectory) is not null)
            {
                var project = knownProjects.FirstOrDefault(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase));
                items.Add(("워크트리 추가…", () =>
                {
                    textInput = ($"'{project?.Name ?? entry.Label.Trim()}'에 만들 새 브랜치 이름", new StringBuilder(),
                        branch => CreateWorktreeAsync(projId, branch));
                    dirty = true;
                }));
            }

            if (wtId is not null)
            {
                var key = entry.BoardKey;
                items.Add(("워크트리 정리…", () => _ = OfferCleanupAfterCloseAsync(key, explicitRequest: true)));
            }

            contextMenu = (mouseX, mouseY, items, 0);
            dirty = true;
        }

        // The running app owns state.json, so it makes the worktree when it's up; otherwise this process does.
        // Either way this only registers the worktree. .pylon/setup.ps1 is not run here: there is no
        // confirmation UI, and an unapproved branch script must not start.
        async Task<AgentHookEventResponse> RequestWorktreeAsync(string projectId, string branch)
        {
            try
            {
                var response = await AgentReviewNotifier.SendToAppAsync(AgentReviewRules.CreateWorktreeEvent, null, projectId, branch);
                if (response is null)
                {
                    var localState = new WorkspaceStateService(new GitService(), seedData: null, new BotHarnessService(), new JsonAppStateStore());
                    response = AgentHookProcessor.CreateWorktree(localState,
                        new AgentHookEventRequest(AgentReviewRules.CreateWorktreeEvent, ProjectId: projectId, BranchName: branch));
                }

                return response;
            }
            catch (Exception ex)
            {
                return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"워크트리를 만들지 못했습니다: {ex.Message}");
            }
        }

        // New branch + worktree. The running app owns state.json, so it does the work when it's up;
        // otherwise this process creates and registers it directly. Then it opens like a click would.
        async Task CreateWorktreeAsync(string projectId, string branch)
        {
            branch = branch.Trim();
            if (branch.Length == 0) return;
            pendingPrompt = ("워크트리 추가", $"'{branch}' 만드는 중…", null);
            dirty = true;

            var response = await RequestWorktreeAsync(projectId, branch);

            pendingPrompt = ("워크트리 추가", response.Message ?? string.Empty, null);
            dirty = true;
            if (!response.Matched || string.IsNullOrWhiteSpace(response.WorktreeId)) return;

            await OpenWhenListedAsync(AgentActivityBoard.WorktreeKey(response.WorktreeId));
        }

        // The app persists asynchronously; wait until the new workspace shows up in state.json, then open it.
        async Task OpenWhenListedAsync(string key)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await ReloadEntriesAsync();
                SidebarEntry? created;
                lock (renderLock)
                {
                    created = entries.FirstOrDefault(e => !e.IsHeader && string.Equals(e.BoardKey, key, StringComparison.OrdinalIgnoreCase));
                    if (created is not null) selectedIndex = entries.IndexOf(created);
                }

                if (created is not null)
                {
                    AttachEntry(created);
                    return;
                }

                await Task.Delay(250);
            }
        }

        // Where "add a workspace" points when nothing is typed: the folder the focused shell stands in (read from
        // its prompt, so a cd counts), else the focused card's folder, else where pylon was started.
        string DefaultWorkspaceFolder()
        {
            if (focusedPane is { } pane)
            {
                string? atPrompt;
                lock (renderLock)
                {
                    atPrompt = pane.Buffer.ShellPromptFolder();
                }

                if (atPrompt is not null && Directory.Exists(atPrompt)) return atPrompt;
                if (Directory.Exists(pane.WorkingDirectory)) return pane.WorkingDirectory;
            }

            return Environment.CurrentDirectory;
        }

        // The last two folders of a path: the prompt line is one row, and the typed text has to fit beside it.
        static string ShortFolder(string folder)
        {
            var parts = folder.TrimEnd('\\', '/').Split('\\', '/');
            return parts.Length <= 3 ? folder : $"…\\{parts[^2]}\\{parts[^1]}";
        }

        // Ctrl+B Shift+N: registers a folder as a workspace (what the desktop's "작업공간 추가" does) and opens it.
        // The running app owns state.json, so it registers the folder when it's up; otherwise this process does.
        async Task AddWorkspaceAsync(string typed, string baseFolder)
        {
            string folder;
            try
            {
                var text = typed.Trim().Trim('"');
                if (text == "~" || text.StartsWith("~\\", StringComparison.Ordinal) || text.StartsWith("~/", StringComparison.Ordinal))
                {
                    text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
                }

                folder = Path.GetFullPath(text.Length == 0 ? baseFolder : text, baseFolder); // a relative path is relative to the shell
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                pendingPrompt = ("작업공간 추가", $"폴더 경로가 올바르지 않습니다: {typed}", null);
                dirty = true;
                return;
            }

            pendingPrompt = ("작업공간 추가", $"'{folder}' 추가하는 중…", null);
            dirty = true;

            AgentHookEventResponse response;
            try
            {
                var request = new AgentHookEventRequest(AgentReviewRules.AddWorkspaceEvent, Cwd: folder);
                var fromApp = await AgentReviewNotifier.SendRequestToAppAsync(request);
                if (fromApp is null)
                {
                    var localState = new WorkspaceStateService(new GitService(), seedData: null, new BotHarnessService(), new JsonAppStateStore());
                    fromApp = AgentHookProcessor.AddWorkspace(localState, request);
                    if (fromApp.Matched) localState.PersistNow(); // no app to save it for us
                }

                response = fromApp;
            }
            catch (Exception ex)
            {
                response = new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"작업공간을 추가하지 못했습니다: {ex.Message}");
            }

            pendingPrompt = ("작업공간 추가", response.Message ?? string.Empty, null);
            dirty = true;
            if (!response.Matched) return;

            var key = !string.IsNullOrWhiteSpace(response.WorktreeId) ? AgentActivityBoard.WorktreeKey(response.WorktreeId)
                : !string.IsNullOrWhiteSpace(response.ProjectId) ? AgentActivityBoard.ProjectKey(response.ProjectId)
                : null;
            if (key is not null) await OpenWhenListedAsync(key);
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
                    AgentActivityBoard.ParseKey(p.BoardKey).WorktreeId, p.LaunchCommand);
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
        void SaveLayout()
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
                // Same cards in the same places: keep what is saved (the app's split sizes ride along in it).
                layoutStore.Update(key, old =>
                    WorkspaceLayoutOps.Signature(old) == WorkspaceLayoutOps.Signature(snapshot) ? old : snapshot);
            }
            catch (IOException)
            {
                // Another process holds the file; the next change writes it again.
            }
        }

        // The workspace's saved layout, drawn: cards already on screen stay, new slots get a card (started with the
        // slot's launch command when its session does not exist yet), cards no longer in the layout let go.
        // Returns false when there was nothing to draw or the screen already matches.
        bool ApplySavedLayout()
        {
            var key = layoutKey;
            if (key is null) return false;

            LayoutNode? saved;
            try
            {
                saved = layoutStore.Load(key);
            }
            catch (IOException)
            {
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

            if (LayoutSignature(saved) == current) return false;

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
                        Math.Max(8, (wsW - 1) / 2), Math.Max(3, (wsH - 1) / 2 - 1), n.LaunchCommand, key);
                    pane.LaunchCommand = n.LaunchCommand;
                    panes[n.SessionKey] = pane;
                }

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
            var newCols = axis == SplitAxis.Vertical ? Math.Max(8, (curRect.Width - 1) / 2) : Math.Max(8, curRect.Width);
            var newRows = axis == SplitAxis.Horizontal ? Math.Max(3, (curRect.Height - 1) / 2 - 1) : Math.Max(3, curRect.Height - 1);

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
            var newCols = axis == SplitAxis.Vertical ? Math.Max(8, (curRect.Width - 1) / 2) : Math.Max(8, curRect.Width);
            var newRows = axis == SplitAxis.Horizontal ? Math.Max(3, (curRect.Height - 1) / 2 - 1) : Math.Max(3, curRect.Height - 1);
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

        // Starts an agent in a workspace's folder without showing it: the daemon keeps the session, the sidebar lists
        // it, and opening that workspace attaches to it. Returns false when the daemon did not take it.
        async Task<bool> StartDetachedSessionAsync(string sessionKey, string directory, string launchCommand, string? worktreeId)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PYLON_SESSION"] = "1" };
            if (worktreeId is not null)
            {
                env["PYLON_WORKTREE_ID"] = worktreeId;
            }

            var session = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                directory, env, StartupCommand: launchCommand, InitialCols: 120, InitialRows: 32, SessionKey: sessionKey));
            await Task.Run(session.Start);
            session.Detach();

            for (var attempt = 0; attempt < 10; attempt++)
            {
                var live = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 500);
                if (live.Any(x => x.IsRunning && string.Equals(x.SessionKey, sessionKey, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                await Task.Delay(200);
            }

            return false;
        }

        // `pylon card open` from an agent in one of the cards shown here: another card beside it (an existing one
        // that way is reused), or a new worktree whose agent starts in the background.
        async Task<AgentHookEventResponse> OpenCardForAgentAsync(AgentHookEventRequest req)
        {
            static AgentHookEventResponse Fail(string message) =>
                new(false, null, WorktreeRunStatus.Idle, Message: message);

            var handoff = req.HandoffFile?.Trim();
            if (!string.IsNullOrWhiteSpace(handoff) && !File.Exists(handoff))
            {
                return Fail($"넘길 요약 파일이 없습니다: {handoff}");
            }

            var shell = CardOpenRules.IsShell(req.AgentType);
            var wantsBranch = !string.IsNullOrWhiteSpace(req.BranchName);
            if (shell && (wantsBranch || !string.IsNullOrWhiteSpace(handoff)))
            {
                return Fail("--shell은 --dir과만 쓸 수 있고 --handoff와는 함께 쓸 수 없습니다.");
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
                return Fail(AgentReviewRules.OriginNotHereMessage);
            }

            var originWorktreeId = AgentActivityBoard.ParseKey(origin.BoardKey).WorktreeId;
            var agent = AgentTypeMetadata.TryParseAgentType(req.AgentType, out var parsed)
                ? parsed
                : origin.ActiveAgent
                  ?? knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, originWorktreeId, StringComparison.OrdinalIgnoreCase))?.RunAgentType
                  ?? AgentType.Claude;
            var badge = AgentTypeMetadata.ToBadgeText(agent);

            if (wantsBranch)
            {
                var projectId = AgentActivityBoard.ParseKey(origin.BoardKey).ProjectId;
                if (originWorktreeId is not null)
                {
                    projectId = knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, originWorktreeId, StringComparison.OrdinalIgnoreCase))?.ProjectId;
                }

                if (string.IsNullOrWhiteSpace(projectId))
                {
                    return Fail("새 작업을 만들 프로젝트를 알 수 없습니다. 프로젝트나 워크트리 터미널 안에서 실행해 주세요.");
                }

                var branchLaunch = CardOpenRules.BuildLaunchCommand(agent, handoff);
                if (branchLaunch is null)
                {
                    return Fail(CardOpenRules.UnsupportedAgentMessage(agent));
                }

                var created = await RequestWorktreeAsync(projectId, req.BranchName!);
                if (!created.Matched || string.IsNullOrWhiteSpace(created.WorktreeId))
                {
                    return created;
                }

                // The new worktree reaches state.json a moment later; its folder is what the session needs.
                string? path = null;
                for (var attempt = 0; attempt < 20 && path is null; attempt++)
                {
                    path = stateStore.Load()?.Worktrees.FirstOrDefault(w => string.Equals(w.Id, created.WorktreeId, StringComparison.OrdinalIgnoreCase))?.Path;
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        path = null;
                        await Task.Delay(250);
                    }
                }

                if (path is null)
                {
                    return Fail($"{created.Message} 다만 폴더를 찾지 못해 에이전트는 시작하지 못했습니다.");
                }

                var sessionKey = TerminalSessionKey.ForFolder(NormalizePath(path));
                if (!await StartDetachedSessionAsync(sessionKey, path, branchLaunch, created.WorktreeId))
                {
                    return Fail($"{created.Message} 다만 에이전트 세션을 시작하지 못했습니다.");
                }

                _ = Task.Run(ReloadEntriesAsync);
                return new AgentHookEventResponse(true, created.WorktreeId, WorktreeRunStatus.Idle,
                    Message: $"{created.Message}. {badge}를 시작했습니다 (사이드바에서 열 수 있습니다).",
                    ProjectId: projectId, SessionKey: sessionKey);
            }

            var zone = CardOpenRules.ParseDirection(req.Direction);
            if (zone == TileDropZone.Center)
            {
                return Fail("방향은 left / right / up / down 중 하나여야 합니다.");
            }

            var neighbor = CardOpenRules.FindNeighbor(
                rects.Select(r => (r.Pane, r.X, r.Y, r.Width, r.Height)).ToList(), origin, zone);
            if (neighbor is not null)
            {
                return new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle,
                    Message: $"그 방향에 있는 카드를 재사용합니다: {neighbor.Title}", SessionKey: neighbor.SessionKey);
            }

            string? launch = null;
            if (!shell)
            {
                launch = CardOpenRules.BuildLaunchCommand(agent, handoff);
                if (launch is null)
                {
                    return Fail(CardOpenRules.UnsupportedAgentMessage(agent));
                }
            }

            var pane = OpenPaneBeside(origin, zone, $"{origin.Title} · {(shell ? "shell" : badge)}", launch);
            return pane is null
                ? Fail("카드를 여는 사이에 요청한 카드가 닫혔습니다.")
                : new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle,
                    Message: $"새 카드를 열었습니다 ({(shell ? "shell" : badge)}, {req.Direction}, 기준 카드: {origin.Title} [{origin.SessionKey}]).", SessionKey: pane.SessionKey);
        }

        void CloseFocusedPane()
        {
            if (focusedPane is null || rootTile is null)
            {
                return;
            }

            var closedPane = focusedPane;
            var closedBoardKey = focusedPane.BoardKey;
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
            _ = EndClosedPaneSessionThenOfferCleanupAsync(closedPane, closedBoardKey, removedFromSharedLayout: focusedPane is not null);
        }

        // Closing a card ends its shell (and any agent in it) like closing a tab in the app, unless the app
        // still shows the same session: then only this card lets go, so the app's terminal keeps running.
        // When removedFromSharedLayout is true, SaveLayout removed this pane from layouts.json so the app will
        // drop its view too — kill it directly instead of both sides detaching and leaking an orphan session.
        // Quitting the TUI is different: every card detaches so the sessions can be picked up again.
        async Task EndClosedPaneSessionThenOfferCleanupAsync(TerminalPane pane, string? boardKey, bool removedFromSharedLayout)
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

            await OfferCleanupAfterCloseAsync(boardKey);
        }

        // Last card of a main repo closed: offer to drop it from the list (files untouched).
        // Non-main worktrees are never auto-cleaned when their last card closes; they are only cleaned up on
        // explicit request from the sidebar menu (same rules as the WPF app via WorkspaceCleanupService).
        async Task OfferCleanupAfterCloseAsync(string? boardKey, bool explicitRequest = false)
        {
            void Notice(string title, string message)
            {
                if (!explicitRequest) return;
                pendingPrompt = (title, message, null);
                dirty = true;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(boardKey)) return;
                if (explicitRequest)
                {
                    // Asked from the menu: close this workspace's cards first (their shells stay until confirmed).
                    lock (renderLock)
                    {
                        foreach (var pane in EnumeratePanes(rootTile).Where(p => string.Equals(p.BoardKey, boardKey, StringComparison.OrdinalIgnoreCase)).ToList())
                        {
                            RemoveLeaf(ref rootTile, pane, out var next);
                            pane.Session.Detach(); // shells end only if the cleanup is confirmed below
                            if (ReferenceEquals(focusedPane, pane)) focusedPane = next ?? FirstLeafPane(rootTile);
                        }

                        if (focusedPane is null) focus = FocusRegion.Sidebar;
                    }

                    SyncAllPaneSizes();
                    dirty = true;
                    SaveLayout();
                }

                lock (renderLock)
                {
                    if (EnumeratePanes(rootTile).Any(p => string.Equals(p.BoardKey, boardKey, StringComparison.OrdinalIgnoreCase))) return;
                }

                var (wtId, projId) = AgentActivityBoard.ParseKey(boardKey);
                var wt = wtId is null ? null : knownWorktrees.FirstOrDefault(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase));
                var project = knownProjects.FirstOrDefault(p => string.Equals(p.Id, wt?.ProjectId ?? projId, StringComparison.OrdinalIgnoreCase));
                if (project is null) return;
                if (wt is not null && WorkspaceCleanupService.IsMainCheckout(wt, project))
                {
                    if (explicitRequest)
                    {
                        Notice($"워크트리 '{wt.Name}' 정리", "main 저장소는 정리하지 않습니다.");
                        return;
                    }

                    wt = null;
                    boardKey = AgentActivityBoard.ProjectKey(project.Id);
                }

                // Closing the last terminal card of a non-main worktree never cleans up or removes the worktree automatically.
                if (wt is not null && !explicitRequest)
                {
                    return;
                }

                // Give the detach a moment, then see what's still running for this workspace.
                await Task.Delay(300);
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
                var mine = sessions
                    .Where(s => s.IsRunning && string.Equals(
                        AgentActivityBoard.ResolveBoardKeyForDirectory(s.WorkingDirectory, knownProjects, knownWorktrees),
                        boardKey, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (WorkspaceCleanupService.IsWorkspaceInUse(sessions, boardKey, knownProjects, knownWorktrees))
                {
                    Notice("정리 보류", "이 작업공간이 아직 다른 화면에 열려 있거나 에이전트가 실행 중이라 정리하지 않았습니다.");
                    return; // still open in the app, or an agent is working there
                }

                var cleanup = new WorkspaceCleanupService(new GitService());
                WorkspaceCleanupCheck check;
                if (wt is not null)
                {
                    check = await cleanup.CheckWorktreeAsync(wt, project);
                }
                else
                {
                    var wtCount = knownWorktrees.Count(w =>
                        string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                        !WorkspaceCleanupService.IsMainCheckout(w, project));
                    check = WorkspaceCleanupService.CheckProject(project, wtCount);
                }

                if (!check.CanProceed)
                {
                    if (check.Kind == WorkspaceCleanupKind.RemoveWorktree)
                    {
                        pendingPrompt = (check.Title, check.Message, null);
                        dirty = true;
                    }
                    return;
                }

                var targetWt = wt;
                async Task RunCleanupAsync()
                {
                    foreach (var s in mine)
                    {
                        await PylonTerminalDaemonClient.KillSessionAsync(s.SessionKey);
                    }

                    string message;
                    if (targetWt is not null)
                    {
                        var result = await cleanup.RemoveWorktreeAsync(targetWt, project);
                        if (result.Succeeded)
                        {
                            await AgentReviewNotifier.SendStateEventAsync(AgentReviewRules.ForgetWorktreeEvent, targetWt.Id, null);
                        }
                        message = result.Message;
                    }
                    else
                    {
                        await AgentReviewNotifier.SendStateEventAsync(AgentReviewRules.ForgetProjectEvent, null, project.Id);
                        message = $"작업공간 '{project.Name}'을(를) 목록에서 제거했습니다. (파일은 그대로)";
                    }

                    pendingPrompt = (check.Title, message, null);
                    dirty = true;
                    await ReloadEntriesAsync();
                }

                if (check.AsksFirst)
                {
                    pendingPrompt = (check.Title, check.Message, RunCleanupAsync);
                    dirty = true;
                }
                else
                {
                    await RunCleanupAsync(); // nothing would be lost: remove it now, then say what was done
                }
            }
            catch
            {
                // Cleanup is an offer; never break the UI over it.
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

        // Saved branch, unless it's a placeholder (non-git folders are stored as "HEAD").
        static string? KnownBranch(string? saved) =>
            string.IsNullOrWhiteSpace(saved) || saved.Trim().Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? null : saved.Trim();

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
                var activeByKey = daemonSessions
                    .GroupBy(s => s.SessionKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var activeByDir = daemonSessions
                    .GroupBy(s => NormalizePath(s.WorkingDirectory), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                (string Key, DaemonSessionInfo? Session) ResolveSessionForDir(string normDir)
                {
                    var pwshKey = TerminalSessionKey.ForFolder(normDir);
                    if (activeByKey.TryGetValue(pwshKey, out var exact))
                    {
                        return (exact.SessionKey, exact);
                    }
                    if (activeByDir.TryGetValue(normDir, out var byDir))
                    {
                        return (byDir.SessionKey, byDir);
                    }
                    return (pwshKey, null);
                }

                var projects = persisted?.Projects ?? [];
                var worktrees = persisted?.Worktrees ?? [];
                var projectsById = projects.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
                knownProjects = projects;
                knownWorktrees = worktrees;

                // Same rule as the app (AgentResume): resume unless the user ended the agent.
                var resumeContexts = new WorktreeContextService();

                // Live agents = every daemon session running an agent (WPF tabs included), then our own cards.
                var liveAgents = AgentActivityBoard.MapDaemonAgents(daemonSessions, projects, worktrees);
                string? viewedKey;
                lock (renderLock)
                {
                    foreach (var pane in EnumeratePanes(rootTile))
                    {
                        if (pane.ActiveAgent.HasValue && !string.IsNullOrWhiteSpace(pane.BoardKey))
                        {
                            liveAgents[pane.BoardKey] = pane.ActiveAgent.Value;
                        }
                    }

                    viewedKey = focus == FocusRegion.Terminal ? focusedPane?.BoardKey : null;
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

                // scratch / workspaces both live in the top pane (section "ws"), so click, arrow-walk and scrolling work for both.
                var scratchPads = projects.Where(p => ScratchFolder.IsScratch(p.RootPath)).ToList();
                if (scratchPads.Count > 0)
                {
                    next.Add(new SidebarEntry("ws", "scratch", string.Empty, FgMuted, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                    next.Add(Spacer("ws"));
                    // Pinned pads first, then the throwaway ones newest first (their names are timestamps).
                    foreach (var p in scratchPads
                        .OrderByDescending(p => ScratchFolder.IsPinned(p.RootPath))
                        .ThenBy(p => ScratchFolder.IsPinned(p.RootPath) ? p.Name : string.Empty, StringComparer.OrdinalIgnoreCase)
                        .ThenByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var norm = NormalizePath(p.RootPath);
                        var (key, _) = ResolveSessionForDir(norm);
                        var boardKey = AgentActivityBoard.ProjectKey(p.Id);
                        var (glyph, color) = WorkspaceDot(statusByKey.GetValueOrDefault(boardKey), liveAgents.ContainsKey(boardKey));
                        next.Add(new SidebarEntry("ws", p.Name, glyph, color, key, norm, p.RunStatus, IsHeader: false,
                            ResumeCommand: AgentResume.For(p, resumeContexts).Command, BoardKey: boardKey));
                    }

                    next.Add(Spacer("ws"));
                }

                next.Add(new SidebarEntry("ws", "workspaces", string.Empty, FgMuted, string.Empty, string.Empty, WorktreeRunStatus.Idle, IsHeader: true));
                next.Add(Spacer("ws"));
                foreach (var p in projects.Where(p => !ScratchFolder.IsScratch(p.RootPath)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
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
                        var (wtKey, wtDs) = ResolveSessionForDir(wtPath);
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
                        var (key, _) = ResolveSessionForDir(dir);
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

                lock (renderLock)
                {
                    entries = next;
                    agentRunCount = nextRunCount;
                    agentWaitCount = nextWaitCount;
                    agentReviewCount = nextReviewCount;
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
                    .FirstOrDefault(r => string.Equals(r.Pane.SessionKey, entry.SessionKey, StringComparison.OrdinalIgnoreCase));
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

            var pane = CreatePane(entry.Label.Trim(), entry.WorkingDirectory, entry.SessionKey, Math.Max(8, wsW), Math.Max(3, wsH - 1), startupCommand: entry.ResumeCommand, boardKey: entry.BoardKey);
            lock (renderLock)
            {
                rootTile = TuiTileNode.Leaf(pane);
                focusedPane = pane;
                focus = FocusRegion.Terminal;
                layoutKey = entry.BoardKey;
            }

            // A layout saved for this workspace (cards opened beside it, here or elsewhere) comes back with it;
            // without one, or one that no longer holds this session, the single card is the layout.
            var restored = false;
            if (layoutKey is not null)
            {
                try
                {
                    restored = layoutStore.Load(layoutKey) is { } saved
                        && WorkspaceLayoutOps.FindSlot(saved, entry.SessionKey) is not null
                        && ApplySavedLayout();
                }
                catch (IOException)
                {
                }
            }

            if (!restored) SaveLayout();
            dirty = true;
        }

        void AttachDetachedSession(DaemonSessionInfo session)
        {
            GetWorkspaceBounds(out var wsX, out var wsY, out var wsW, out var wsH, out _, out _);
            var boardKey = AgentActivityBoard.ResolveBoardKeyForDirectory(session.WorkingDirectory, knownProjects, knownWorktrees);
            var folder = Path.GetFileName(session.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var title = string.IsNullOrWhiteSpace(folder) ? session.SessionKey : folder;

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

            var pane = CreatePane(title, session.WorkingDirectory, session.SessionKey, Math.Max(8, wsW), Math.Max(3, wsH - 1), boardKey: boardKey);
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

        async Task LoadStartupDetachedOverlayAsync()
        {
            try
            {
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 400);
                if (sessions.Count == 0) return;

                HashSet<string> openKeys;
                lock (renderLock)
                {
                    openKeys = EnumeratePanes(rootTile)
                        .Select(p => p.SessionKey)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                }

                var detached = sessions
                    .Where(s => s.IsRunning && s.ClientCount == 0 && !openKeys.Contains(s.SessionKey))
                    .OrderBy(s => s.CreatedAt)
                    .ToList();
                if (detached.Count > 0)
                {
                    detachedOverlay = (detached, 0);
                    dirty = true;
                }
            }
            catch
            {
                // Ignore if daemon is not running yet.
            }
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
            sb.Append("\x1b[?25l\x1b[?7l");

            int cursorRow = -1;
            int cursorCol = -1;
            var dividers = new List<SplitDivider>();
            string breadcrumb;
            int runCount;
            int waitCount;
            int reviewCount;

            lock (renderLock)
            {
                var snapEntries = entries;
                runCount = agentRunCount;
                waitCount = agentWaitCount;
                reviewCount = agentReviewCount;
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
                    foreach (var pr in rects)
                    {
                        var isPaneFocused = focus == FocusRegion.Terminal && ReferenceEquals(pr.Pane, focusedPane);
                        pr.Pane.ApplySize(pr.Width, Math.Max(1, pr.Height - 1));
                        var contentW = pr.Pane.Buffer.Cols;
                        var contentH = pr.Pane.Buffer.Rows;
                        var scrolledBack = pr.Pane.Buffer.ScrollOffset;

                        // Minimal title row: agent kind only (no ● dot, no full path).
                        sb.Append($"\x1b[{pr.Y + 1};{pr.X + 1}H");
                        var agentLabel = pr.Pane.ActiveAgent.HasValue
                            ? AgentTypeMetadata.ToBadgeText(pr.Pane.ActiveAgent.Value).ToLowerInvariant()
                            : "shell";
                        var scrollBadge = scrolledBack > 0 ? $"  ↑{scrolledBack}줄 (입력 시 복귀)" : string.Empty;
                        var titleBg = isPaneFocused ? (isMultiPane ? BgElevated : BgSurface) : BgSurface;
                        var titleFg = isPaneFocused ? FgPrimary : FgMuted;
                        sb.Append(titleBg);
                        if (isMultiPane && isPaneFocused)
                        {
                            sb.Append(FgAccent).Append('▌').Append(titleFg)
                              .Append(PadOrTruncatePlain($" {agentLabel}{scrollBadge}", Math.Max(0, pr.Width - 1)));
                        }
                        else
                        {
                            sb.Append(titleFg)
                              .Append(PadOrTruncatePlain($" {agentLabel}{scrollBadge}", pr.Width));
                        }
                        sb.Append("\x1b[0m");

                        // Terminal content rows (borderless).
                        for (var r = 0; r < contentH; r++)
                        {
                            sb.Append($"\x1b[{pr.Y + 2 + r};{pr.X + 1}H");
                            var selFrom = -1;
                            var selTo = -1;
                            if (selView is { } sv && ReferenceEquals(sv.Pane, pr.Pane))
                            {
                                sv.GetRange(out var sr, out var sc, out var er, out var ec);
                                if (r >= sr && r <= er)
                                {
                                    selFrom = r == sr ? sc : 0;
                                    selTo = r == er ? ec : contentW - 1;
                                }
                            }
                            pr.Pane.Buffer.RenderRow(sb, r, contentW, selFrom, selTo);
                        }

                        if (ReferenceEquals(toastPane, pr.Pane) && Environment.TickCount64 < toastUntil)
                        {
                            const string toastText = " 복사되었습니다. ";
                            var toastW = DisplayWidth(toastText);
                            if (pr.Width >= toastW + 2)
                            {
                                sb.Append($"\x1b[{pr.Y + pr.Height};{pr.X + 1 + (pr.Width - toastW) / 2}H{BgElevated}{FgPrimary}{toastText}\x1b[0m");
                            }
                        }

                        if (isPaneFocused && scrolledBack == 0 && pr.Pane.Buffer.CursorVisible)
                        {
                            cursorRow = Math.Clamp(pr.Y + 2 + pr.Pane.Buffer.CursorRow, pr.Y + 2, pr.Y + pr.Height);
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

            var statusPlainLen = 0;
            for (var i = 0; i < statusParts.Count; i++)
            {
                if (i > 0) statusPlainLen += 3;
                statusPlainLen += DisplayWidth(statusParts[i].Text);
            }
            if (statusPlainLen > 0) statusPlainLen += 1; // right padding

            // Determine left-aligned message/command space inside the right area.
            var hideStatusForMessage = textInput is not null || pendingPrompt is not null || prefixActive;
            var msgSpace = hideStatusForMessage
                ? rightWidth
                : Math.Max(0, rightWidth - (statusPlainLen > 0 ? statusPlainLen + 2 : 0));

            if (textInput is { } input)
            {
                var head = $"  {input.Title}: ";
                const string inputKeys = "▏  [Enter] 확인  [Esc] 취소";
                var typedText = TailThatFits(input.Text.ToString(), Math.Max(0, msgSpace - DisplayCols(head) - DisplayCols(inputKeys)));
                sb.Append(BgElevated).Append(FgPrimary)
                  .Append(PadOrTruncatePlain(head + typedText + inputKeys, msgSpace));
            }
            else if (pendingPrompt is { } prompt)
            {
                var flat = prompt.Message.Replace("\r", string.Empty).Replace("\n\n", " · ").Replace("\n", " · ");
                var keys = prompt.OnYes is null ? "  [아무 키] 닫기" : "  [y] 진행  [n] 취소";
                sb.Append(BgElevated).Append(FgWait).Append("  ● ")
                  .Append(FgPrimary)
                  .Append(PadOrTruncatePlain($"{prompt.Title}: {flat}{keys}", Math.Max(0, msgSpace - 4)));
            }
            else if (prefixActive)
            {
                sb.Append(BgElevated).Append(FgAccent).Append("  Ctrl+B")
                  .Append(FgSecondary)
                  .Append(PadOrTruncatePlain("  v 세로 · - 가로 · x 닫기 · ↑↓←→ 이동 · w 작업공간 · a 에이전트 · Shift+N 추가 · L 사이드바 · Q 종료 · Esc 취소", Math.Max(0, msgSpace - 8)));
            }
            else if (navSection is not null)
            {
                var walkLabel = navSection == "ws" ? "  [workspaces]" : "  [agents]";
                var walkText = walkLabel + "  ↑↓ 고르기 · Enter 전환 · Esc 취소";
                sb.Append(FgAccent).Append(PadOrTruncatePlain(walkText, msgSpace));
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

            sb.Append("\x1b[?7h");
            if (cursorRow > 0 && cursorCol > 0 && !prefixActive && textInput is null && detachedOverlay is null)
            {
                sb.Append($"\x1b[{cursorRow};{cursorCol}H\x1b[?25h");
            }

            Console.Write(sb.ToString());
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

        // Another screen changed the workspace's cards: draw the saved layout.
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
                FileSystemEventHandler onLayoutChanged = (_, _) => _ = Task.Run(() => { try { ApplySavedLayout(); } catch { } });
                RenamedEventHandler onLayoutRenamed = (_, _) => _ = Task.Run(() => { try { ApplySavedLayout(); } catch { } });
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
            await LoadStartupDetachedOverlayAsync();

            var running = true;
            var lastRefreshTick = Environment.TickCount64;
            var lastWidth = Console.WindowWidth;
            var lastHeight = Console.WindowHeight;
            var inputRecords = new Win32Console.INPUT_RECORD[32];

            while (running)
            {
                if (Environment.TickCount64 - lastRefreshTick > 3000)
                {
                    lastRefreshTick = Environment.TickCount64;
                    _ = Task.Run(ReloadEntriesAsync);
                }

                if (toastUntil != 0 && Environment.TickCount64 >= toastUntil)
                {
                    toastUntil = 0;
                    toastPane = null;
                    selView = null;
                    dirty = true;
                }

                var curW = Console.WindowWidth;
                var curH = Console.WindowHeight;
                if (curW != lastWidth || curH != lastHeight)
                {
                    lastWidth = curW;
                    lastHeight = curH;
                    SyncAllPaneSizes();
                    dirty = true;
                }

                if (dirty)
                {
                    dirty = false;
                    RenderScreen();
                }

                var count = Win32Console.ReadAvailableInputs(consoleScope.StdIn, inputRecords);
                if (count == 0)
                {
                    await Task.Delay(16);
                    continue;
                }

                for (var i = 0; i < count && running; i++)
                {
                    var rec = inputRecords[i];

                    if (rec.EventType == Win32Console.WINDOW_BUFFER_SIZE_EVENT)
                    {
                        SyncAllPaneSizes();
                        dirty = true;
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

                                var target = wheelRects.FirstOrDefault(r =>
                                    m.dwMousePosition.X >= r.X && m.dwMousePosition.X < r.X + r.Width &&
                                    m.dwMousePosition.Y >= r.Y + 1 && m.dwMousePosition.Y < r.Y + r.Height);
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
                            lock (renderLock)
                            {
                                dragRect = ComputeLayout(rootTile, wsX, wsY, wsW, wsH).FirstOrDefault(r => ReferenceEquals(r.Pane, drag.Pane));
                            }

                            if (dragRect.Pane is not null)
                            {
                                var buf = dragRect.Pane.Buffer;
                                var headCol = Math.Clamp(m.dwMousePosition.X - dragRect.X, 0, buf.Cols - 1);
                                var headRow = Math.Clamp(m.dwMousePosition.Y - dragRect.Y - 1, 0, buf.Rows - 1);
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
                                    // Clicking on the title row only focuses the card; drag/click starts in content rows.
                                    if (m.dwMousePosition.Y >= hit.Y + 1)
                                    {
                                        var startCol = Math.Clamp(m.dwMousePosition.X - hit.X, 0, hit.Pane.Buffer.Cols - 1);
                                        var startRow = Math.Clamp(m.dwMousePosition.Y - hit.Y - 1, 0, hit.Pane.Buffer.Rows - 1);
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

                    if (textInput is { } typing)
                    {
                        if (vk == Win32Console.VK_ESCAPE)
                        {
                            textInput = null;
                        }
                        else if (vk == Win32Console.VK_RETURN)
                        {
                            textInput = null;
                            var value = typing.Text.ToString();
                            _ = Task.Run(() => typing.Submit(value));
                        }
                        else if (vk == Win32Console.VK_BACK)
                        {
                            if (typing.Text.Length > 0) typing.Text.Length--;
                        }
                        else if (!char.IsControl(rec.KeyEvent.UnicodeChar) && typing.Text.Length < 260)
                        {
                            typing.Text.Append(rec.KeyEvent.UnicodeChar);
                        }

                        dirty = true;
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

                    if (pendingPrompt is { } answering)
                    {
                        pendingPrompt = null;
                        dirty = true;
                        var yes = rec.KeyEvent.UnicodeChar is 'y' or 'Y' or 'ㅛ' || vk == 0x59;
                        if (answering.OnYes is not null && yes)
                        {
                            pendingPrompt = (answering.Title, "정리하는 중…", null);
                            var onYes = answering.OnYes;
                            _ = Task.Run(async () =>
                            {
                                try { await onYes(); }
                                catch (Exception ex) { pendingPrompt = (answering.Title, $"정리 실패: {ex.Message}", null); dirty = true; }
                            });
                        }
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

                        // Shift+N: add a workspace. There is no folder picker here, so the folder is typed on one line;
                        // left empty it is where the focused shell stands (the user cd'd there), else that card's folder.
                        // The desktop app does the same with its dialog (ExecutePrefixCommand "addWorkspace").
                        if ((vk == Win32Console.VK_N || scan == Win32Console.SCAN_N) &&
                            (ke.dwControlKeyState & Win32Console.SHIFT_PRESSED) != 0)
                        {
                            var baseFolder = DefaultWorkspaceFolder();
                            textInput = ($"추가할 작업공간 폴더 (비우면 {ShortFolder(baseFolder)})", new StringBuilder(),
                                typed => AddWorkspaceAsync(typed, baseFolder));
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
                        bool enhancedKeyboard;
                        lock (renderLock)
                        {
                            if (focusedPane.Buffer.ScrollOffset > 0)
                            {
                                focusedPane.Buffer.ResetViewport();
                                dirty = true;
                            }

                            enhancedKeyboard = focusedPane.Buffer.UsesEnhancedKeyboard;
                        }

                        var seq = TerminalKeys.FromKey(vk, ch, isCtrl,
                            shift: (ke.dwControlKeyState & Win32Console.SHIFT_PRESSED) != 0,
                            alt: (ke.dwControlKeyState & (Win32Console.LEFT_ALT_PRESSED | Win32Console.RIGHT_ALT_PRESSED)) != 0,
                            agentActive: TerminalKeys.UsesEscEnter(focusedPane.ActiveAgent) || enhancedKeyboard);
                        if (!string.IsNullOrEmpty(seq))
                        {
                            var agentBefore = focusedPane.ActiveAgent;
                            focusedPane.Presence.OnInput(seq);
                            if (agentBefore != focusedPane.ActiveAgent)
                            {
                                _ = Task.Run(ReloadEntriesAsync);
                            }

                            await focusedPane.Session.SendInputAsync(seq);
                        }
                    }
                }
            }
        }
        finally
        {
            ImeModeSwitcher.Restore(prefixImeRestore);
            cardServer.Dispose();
            stateWatcher?.Dispose();
            layoutWatcher?.Dispose();
            DetachAllPanes(rootTile);

            Console.Write("\x1b[?7h\x1b[?25h\x1b[?1049l");
            consoleScope.Dispose();
            Console.TreatControlCAsInput = prevTreatCtrlC;
            Console.OutputEncoding = prevOutEnc;
            Console.InputEncoding = prevInEnc;
        }

        return 0;
    }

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
        public const ushort VK_PRIOR = 0x21;
        public const ushort VK_NEXT = 0x22;
        public const ushort VK_END = 0x23;
        public const ushort VK_HOME = 0x24;
        public const ushort VK_LEFT = 0x25;
        public const ushort VK_UP = 0x26;
        public const ushort VK_RIGHT = 0x27;
        public const ushort VK_DOWN = 0x28;
        public const ushort VK_DELETE = 0x2E;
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
        public const ushort VK_OEM_MINUS = 0xBD;

        // Hardware PS/2 Set-1 scan codes (100% invariant under Korean/English IME even when VK == VK_PROCESSKEY)
        public const ushort SCAN_ESC = 0x01;
        public const ushort SCAN_MINUS = 0x0C;
        public const ushort SCAN_Q = 0x10;
        public const ushort SCAN_W = 0x11;
        public const ushort SCAN_A = 0x1E;
        public const ushort SCAN_L = 0x26;
        public const ushort SCAN_X = 0x2D;
        public const ushort SCAN_V = 0x2F;
        public const ushort SCAN_N = 0x31;
        public const ushort SCAN_B = 0x30;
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
