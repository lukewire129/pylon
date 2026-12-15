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
            // The view made again for it repaints the whole screen, not just output since it went away.
            Assert.Equal(firstScreen + "\x1b[?1049h╭ Claude Code ╮\r\n> ", wTab.AttachRendererAndTakeInitialOutput());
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
}
