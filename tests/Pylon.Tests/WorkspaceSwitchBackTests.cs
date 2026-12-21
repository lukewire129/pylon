using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class WorkspaceSwitchBackTests
{
    [Fact]
    public async Task Going_to_another_project_and_back_shows_the_same_terminal()
    {
        var root = Directory.CreateTempSubdirectory("pylon-switchback-");
        var aDir = Directory.CreateDirectory(Path.Combine(root.FullName, "A")).FullName;
        var bDir = Directory.CreateDirectory(Path.Combine(root.FullName, "B")).FullName;
        var wDir = Directory.CreateDirectory(Path.Combine(root.FullName, "A-wt")).FullName;
        var statePath = Path.Combine(root.FullName, "state.json");
        try
        {
            var git = new FakeGitService();
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
            var a = await state.RegisterLocalProjectAsync(aDir, activeWorkId: null);
            var b = await state.RegisterLocalProjectAsync(bDir, activeWorkId: null);
            var w = state.AddWorktree(new WorktreeCreateRequest(a.Id, "wt", "feat/wt", Path: wDir));
            var sessions = new FakePowerShellSessionFactory();
            var shell = new MainShellViewModel(
                state, api, dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService()),
                new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
                new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);
            await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

            void Click(object target)
            {
                if (target is ProjectModel p) shell.Sidebar.SelectProjectCommand.Execute(p);
                else shell.Sidebar.SelectWorktreeCommand.Execute((WorktreeModel)target);
            }

            TerminalTabViewModel Shown()
            {
                var tab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
                Assert.Contains(tab, shell.Workspace.PrimaryTabs);
                return tab;
            }

            Click(w); var wTab = Shown();
            // The session starts on a background thread; its start banner must be in before the view takes the first screen.
            SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));
            // The view draws what the agent printed, then is thrown away when another workspace is shown.
            var firstScreen = wTab.AttachRendererAndTakeInitialOutput();
            sessions.CreatedSessions[0].EmitOutput("\x1b[?1049h╭ Claude Code ╮\r\n> ");
            wTab.DetachRenderer();
            Click(a); var aTab = Shown();
            Click(b); var bTab = Shown();
            Assert.Equal(3, sessions.CreatedSessions.Count);

            Click(w); Assert.Same(wTab, Shown());
            // The view made again for it repaints the whole screen from the live VT snapshot, not just output since it went away.
            var repainted = wTab.AttachRendererAndTakeInitialOutput();
            Assert.Contains("\x1b[?1049h", repainted);
            Assert.Contains("╭ Claude Code ╮", repainted);
            Assert.Contains("> ", repainted);
            Assert.Contains(firstScreen.Trim(), repainted);
            Click(b); Assert.Same(bTab, Shown());
            Click(a); Assert.Same(aTab, Shown());
            Click(w); Assert.Same(wTab, Shown());
            Assert.Equal(3, sessions.CreatedSessions.Count);

            // Switching back to a previously opened workspace must restore terminal keyboard focus.
            var aFocused = 0;
            var bFocused = 0;
            aTab.FocusTerminalRequested += (_, _) => aFocused++;
            bTab.FocusTerminalRequested += (_, _) => bFocused++;

            Click(a);
            Assert.True(aFocused > 0, "Expected terminal focus request when switching back to project A.");
            Click(b);
            Assert.True(bFocused > 0, "Expected terminal focus request when switching back to project B.");

            // If a view is not attached yet when the switch happens, the pending focus request is kept until attach.
            var pendingBefore = wTab.ConsumePendingFocusRequest();
            _ = pendingBefore;
            Click(w);
            Assert.True(wTab.ConsumePendingFocusRequest(), "Expected pending terminal focus request for unattached terminal view.");

            shell.Shutdown();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class FakeAreaView
    {
        public string CreatedForArea { get; init; } = string.Empty;
        public WorkspaceTileNode Root { get; set; } = null!;
        public bool Visible { get; set; }
    }

    private sealed class FakeWorkspaceTab(string key, string title)
        : WorkspaceTabViewModel(key, WorkspaceTabKind.PowerShellTerminal, title, string.Empty);

    [Fact]
    public void AreaTileHostCache_PreservesViewsAcrossSwitches_PrunesClosedAreas_AndEvictsLru()
    {
        var cache = new AreaTileHostCache<FakeAreaView>(maxCachedAreas: 2);
        var roots = new Dictionary<string, WorkspaceTileNode?>(StringComparer.OrdinalIgnoreCase)
        {
            ["proj-a"] = WorkspaceTileNode.CreateLeaf(new FakeWorkspaceTab("t:a", "A")),
            ["proj-b"] = WorkspaceTileNode.CreateLeaf(new FakeWorkspaceTab("t:b", "B")),
            ["proj-c"] = WorkspaceTileNode.CreateLeaf(new FakeWorkspaceTab("t:c", "C"))
        };

        List<(string AreaKey, FakeAreaView View)> Sync(string activeKey) => cache.Sync(
            activeKey,
            roots.TryGetValue(activeKey, out var r) ? r : null,
            key => roots.TryGetValue(key, out var found) ? found : null,
            (key, root) => new FakeAreaView { CreatedForArea = key, Root = root },
            (view, root) => view.Root = root,
            (view, visible) => view.Visible = visible);

        Assert.Empty(Sync("proj-a"));
        Assert.True(cache.TryGetView("proj-a", out var viewA));
        Assert.True(viewA.Visible);

        Assert.Empty(Sync("proj-b"));
        Assert.True(cache.TryGetView("proj-b", out var viewB));
        Assert.False(viewA.Visible);
        Assert.True(viewB.Visible);

        // Switching back to proj-a reuses the exact same view instance without recreating it.
        Assert.Empty(Sync("proj-a"));
        Assert.True(cache.TryGetView("proj-a", out var viewAAgain));
        Assert.Same(viewA, viewAAgain);
        Assert.True(viewA.Visible);
        Assert.False(viewB.Visible);

        // Opening proj-c exceeds maxCachedAreas (2): proj-b (LRU) is evicted, proj-a stays alive.
        var evicted = Sync("proj-c");
        var evictedEntry = Assert.Single(evicted);
        Assert.Equal("proj-b", evictedEntry.AreaKey);
        Assert.Same(viewB, evictedEntry.View);
        Assert.True(cache.TryGetView("proj-a", out _));
        Assert.True(cache.TryGetView("proj-c", out var viewC));
        Assert.True(viewC.Visible);
        Assert.False(viewA.Visible);

        // Closing all tiles of hidden proj-a in the background prunes its view on the next sync.
        roots["proj-a"] = null;
        var pruned = Sync("proj-c");
        var prunedEntry = Assert.Single(pruned);
        Assert.Equal("proj-a", prunedEntry.AreaKey);
        Assert.Same(viewA, prunedEntry.View);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void AreaTileHostCache_DefaultCap_EvictsHiddenAreasBeyondLimit()
    {
        var cache = new AreaTileHostCache<FakeAreaView>();
        Assert.Equal(4, cache.MaxCachedAreas);

        var roots = new Dictionary<string, WorkspaceTileNode?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 6; i++)
        {
            roots[$"proj-{i}"] = WorkspaceTileNode.CreateLeaf(new FakeWorkspaceTab($"t:{i}", $"P{i}"));
        }

        List<(string AreaKey, FakeAreaView View)> Sync(string activeKey) => cache.Sync(
            activeKey,
            roots[activeKey],
            key => roots.TryGetValue(key, out var found) ? found : null,
            (key, root) => new FakeAreaView { CreatedForArea = key, Root = root },
            (view, root) => view.Root = root,
            (view, visible) => view.Visible = visible);

        Assert.Empty(Sync("proj-0"));
        Assert.Empty(Sync("proj-1"));
        Assert.Empty(Sync("proj-2"));
        Assert.Empty(Sync("proj-3"));
        Assert.Equal(4, cache.Count);

        var evicted1 = Sync("proj-4");
        Assert.Equal("proj-0", Assert.Single(evicted1).AreaKey);
        Assert.Equal(4, cache.Count);

        var evicted2 = Sync("proj-5");
        Assert.Equal("proj-1", Assert.Single(evicted2).AreaKey);
        Assert.Equal(4, cache.Count);
    }

    [Fact]
    public void ReattachReplay_StripsTerminalQueries_AndPreservesAltScreen()
    {
        var sessions = new FakePowerShellSessionFactory();
        var dispatcher = new ImmediateUiDispatcher();
        var tab = new TerminalTabViewModel(
            "pwsh:test",
            "Test",
            Environment.CurrentDirectory,
            sessions,
            dispatcher,
            new Dictionary<string, string>());

        SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));
        var first = tab.AttachRendererAndTakeInitialOutputWithState();
        Assert.False(first.IsReattach);

        // Agent startup emits terminal queries (DSR, DA1/DA2, XTVERSION, DECRQM, Kitty query, OSC 10/11) alongside alt-screen UI.
        sessions.CreatedSessions[0].EmitOutput(
            "\x1b[?1049h\x1b[6n\x1b[c\x1b[>0c\x1b[>0q\x1b[?2026$p\x1b[?u\x1b]10;?\x07\x1b]11;?\x1b\\\x1b[32mHello TUI\x1b[0m");
        tab.DetachRenderer();

        var reattached = tab.AttachRendererAndTakeInitialOutputWithState();
        Assert.True(reattached.IsReattach);
        Assert.Contains("\x1b[?1049h", reattached.Output);
        Assert.Contains("Hello TUI", reattached.Output);
        Assert.Contains("32m", reattached.Output);
        Assert.DoesNotContain("\x1b[6n", reattached.Output);
        Assert.DoesNotContain("\x1b[c", reattached.Output);
        Assert.DoesNotContain("\x1b[>0c", reattached.Output);
        Assert.DoesNotContain("\x1b[>0q", reattached.Output);
        Assert.DoesNotContain("\x1b[?2026$p", reattached.Output);
        Assert.DoesNotContain("\x1b[?u", reattached.Output);
        Assert.DoesNotContain("\x1b]10;?", reattached.Output);
        Assert.DoesNotContain("\x1b]11;?", reattached.Output);

        tab.OnClosed();
    }

    [Fact]
    public void ReattachReplay_TurnsWin32InputModeBackOn_EvenWhenTheCappedReplayLostIt()
    {
        var sessions = new FakePowerShellSessionFactory();
        var tab = new TerminalTabViewModel(
            "pwsh:test",
            "Test",
            Environment.CurrentDirectory,
            sessions,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>());

        SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));
        tab.AttachRendererAndTakeInitialOutputWithState();

        // ConPTY turns the mode on once, at startup; enough output later pushes that out of the capped replay.
        var session = sessions.CreatedSessions[0];
        session.EmitOutput("\x1b[?9001h\x1b[?1004hPS> ");
        var line = new string('x', 1023) + "\n";
        for (var i = 0; i < 300; i++)
        {
            session.EmitOutput(line);
        }

        tab.DetachRenderer();
        var (output, isReattach, snapCols, snapRows) = tab.AttachRendererAndTakeSnapshot();

        Assert.True(isReattach);
        Assert.True(snapCols > 0 && snapRows > 0);
        Assert.Contains("\x1b[?1004h", output);
        Assert.Contains("\x1b[?9001h", output);

        tab.OnClosed();
    }

    [Fact]
    public void SplitTerminal_CopiesCurrentPaneWorkingDirectory_AfterCdPromptAndWhenAlreadySplit()
    {
        var root = Directory.CreateTempSubdirectory("pylon-split-cwd-");
        var subA = Directory.CreateDirectory(Path.Combine(root.FullName, "subA")).FullName;
        var subB = Directory.CreateDirectory(Path.Combine(root.FullName, "subB")).FullName;
        try
        {
            var sessions = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var tab = new TerminalTabViewModel(
                "pwsh:root",
                "Root",
                root.FullName,
                sessions,
                dispatcher,
                new Dictionary<string, string>());

            SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));

            // Standard PowerShell prompt (no OSC 9;9) after `cd subA` updates WorkingDirectory.
            sessions.CreatedSessions[0].EmitOutput($"\r\nPS {subA}> ");
            Assert.Equal(subA, tab.WorkingDirectory);

            // Splitting copies the current pane's folder (subA), not the initial project root.
            tab.SplitHorizontal();
            var child1 = Assert.IsType<TerminalTabViewModel>(tab.SplitPaneTerminal);
            Assert.Equal(subA, child1.WorkingDirectory);

            // Move child1 to subB via OSC 7 (e.g. Starship / Oh My Posh / Git Bash).
            SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 1 && sessions.CreatedSessions[1].IsRunning, TimeSpan.FromSeconds(5));
            var osc7Path = "/" + subB.Replace('\\', '/');
            sessions.CreatedSessions[1].EmitOutput($"\x1b]7;file://localhost{osc7Path}\x07");
            Assert.Equal(subB, child1.WorkingDirectory);

            // Splitting again from the front pane (`tab`, still at subA) splits that pane and inherits subA, not child1's subB.
            tab.SplitVertical();
            var child2 = Assert.IsType<TerminalTabViewModel>(tab.SplitPaneTerminal);
            Assert.NotSame(child1, child2);
            Assert.Equal(subA, child2.WorkingDirectory);

            tab.OnClosed();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoredTranscript_IsShownOnlyWhenTheShellWasNotKeptRunning(bool daemonKeptShell)
    {
        var sessions = new FakePowerShellSessionFactory { ReattachExisting = daemonKeptShell };
        var restored = new BotSessionState(
            "bot-1", Environment.CurrentDirectory, "saved history\r\n", null, false, DateTimeOffset.Now);
        var tab = new TerminalTabViewModel(
            "pwsh:restore",
            "Test",
            Environment.CurrentDirectory,
            sessions,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>(),
            restoredSession: restored);

        SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));
        var initial = tab.AttachRendererAndTakeInitialOutput();

        // The fake's start banner stands in for the daemon replay: it is always shown, the saved copy only once.
        Assert.Contains("fake-started", initial);
        Assert.Equal(!daemonKeptShell, initial.Contains("saved history"));
        Assert.Equal(!daemonKeptShell, initial.Contains("이전 세션 기록 복원"));
        tab.OnClosed();
    }

    [Fact]
    public void NewTerminal_LeavesTheSizeToTheView_AndRestartKeepsTheMeasuredSize()
    {
        var sessions = new FakePowerShellSessionFactory();
        var tab = new TerminalTabViewModel(
            "pwsh:size",
            "Test",
            Environment.CurrentDirectory,
            sessions,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>());

        Assert.Equal(0, sessions.CreatedSessions[0].Options.InitialCols);
        Assert.Equal(0, sessions.CreatedSessions[0].Options.InitialRows);

        tab.ResizeTerminal(87, 23);
        tab.RestartSession();
        Assert.Equal(87, sessions.CreatedSessions[^1].Options.InitialCols);
        Assert.Equal(23, sessions.CreatedSessions[^1].Options.InitialRows);

        // The restarted shell keeps the tab's key, so the tab finds it again after the app restarts.
        Assert.Equal("pwsh:size", sessions.CreatedSessions[^1].Options.SessionKey);
        Assert.True(sessions.CreatedSessions[^1].Options.ReplaceExisting);
        tab.OnClosed();
    }

    [Fact]
    public void ShellPromptAndOscCwd_ExtractPrefixedPowerShellCmdAndOsc7Paths()
    {
        var buf = new Pylon.Core.Terminal.VtScreenBuffer(120, 5);
        buf.Feed(@"(venv) PS C:\Users\dm\repo\sub> ");
        Assert.Equal(@"C:\Users\dm\repo\sub", buf.ShellPromptFolder());

        var cmdBuf = new Pylon.Core.Terminal.VtScreenBuffer(120, 5);
        cmdBuf.Feed(@"C:\Users\dm\repo\cmd>");
        Assert.Equal(@"C:\Users\dm\repo\cmd", cmdBuf.ShellPromptFolder());

        Assert.Equal(
            @"C:\Users\dm\my folder",
            TerminalTranscriptBuffer.TryExtractOscWorkingDirectory("\x1b]9;9;C:\\old\x07\x1b]7;file://PC/C:/Users/dm/my%20folder\x07"));
    }

    [Fact]
    public void CachedSwitchBack_ReloadsLiveSnapshotAtPreviousSize_ThenTracksNewVisibleSize()
    {
        var sessions = new FakePowerShellSessionFactory();
        var dispatcher = new ImmediateUiDispatcher();
        var tab = new TerminalTabViewModel(
            "pwsh:switch-reload",
            "Test",
            Environment.CurrentDirectory,
            sessions,
            dispatcher,
            new Dictionary<string, string>());

        SpinWait.SpinUntil(() => sessions.CreatedSessions.Count > 0 && sessions.CreatedSessions[0].IsRunning, TimeSpan.FromSeconds(5));
        var session = sessions.CreatedSessions[0];

        // Start on a narrow viewport (80x24) and render initial output.
        tab.AttachRendererAndTakeSnapshot();
        tab.ResizeTerminal(80, 24);
        session.EmitOutput("narrow-line\r\n");

        var liveChunksWhileHidden = new List<string>();
        tab.OutputChunkReceived += (_, chunk) => liveChunksWhileHidden.Add(chunk);

        // Switching to another space detaches the hidden renderer while VtScreenBuffer keeps tracking output.
        tab.DetachRenderer();
        session.EmitOutput("background-update\r\n");
        Assert.Empty(liveChunksWhileHidden);

        // Returning to the space reloads the live VT snapshot (still laid out at 80x24), then fits to enlarged 150x42.
        var (snapshot, isReattach, snapCols, snapRows) = tab.AttachRendererAndTakeSnapshot();
        Assert.True(isReattach);
        Assert.Equal(80, snapCols);
        Assert.Equal(24, snapRows);
        Assert.Contains("narrow-line", snapshot);
        Assert.Contains("background-update", snapshot);

        tab.ResizeTerminal(150, 42);
        session.EmitOutput("wide-line\r\n");
        Assert.Contains("wide-line\r\n", liveChunksWhileHidden);

        // Next switch-back reports the updated 150x42 dimensions in the snapshot.
        tab.DetachRenderer();
        var (secondSnapshot, secondReattach, secondCols, secondRows) = tab.AttachRendererAndTakeSnapshot();
        Assert.True(secondReattach);
        Assert.Equal(150, secondCols);
        Assert.Equal(42, secondRows);
        Assert.Contains("wide-line", secondSnapshot);

        tab.OnClosed();
    }
}
