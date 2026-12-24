using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

/// <summary>One live terminal per workspace: opening it again shows it; a closed one doesn't come back.</summary>
public sealed class WorkspaceTerminalReuseTests
{
    [Fact]
    public void Worktree_click_reuses_the_folders_terminal_and_a_closed_one_does_not_come_back()
    {
        var dir = Directory.CreateTempSubdirectory("pylon-wt-reuse-");
        try
        {
            var gitService = new GitService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
            var sessions = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var shell = new MainShellViewModel(
                state, api, dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService()),
                new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api),
                new RightInspectorViewModel(state, gitService, new FileSystemService(), new DiffService()));
            var wt = state.AddWorktree(new WorktreeCreateRequest("proj-checkout", "reuse", "feat/reuse", Path: dir.FullName));
            // A Claude conversation ran here and wasn't ended by the user (e.g. the app was closed).
            state.ApplyAgentHook(wt.Id, AgentHookFacts.From("stop", "claude", "sess-1", null, null, DateTimeOffset.Now));

            shell.ResumeWorktreeInTerminal(wt.Id);
            var agentTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal("claude --resume sess-1", agentTab.AgentLaunchCommand);

            // Resuming through the other path ("open terminal" with a resume command) reuses the same tab.
            Assert.Same(agentTab, shell.Workspace.OpenOrFocusPowerShell(dir.FullName, "reuse", startupCommand: "claude --resume sess-1"));

            // An explicit plain shell in the same folder is allowed: it runs no agent.
            var plain = shell.Workspace.OpenOrFocusPowerShell(dir.FullName, "shell");
            Assert.NotSame(agentTab, plain);
            Assert.Equal(2, sessions.CreatedSessions.Count);

            // Clicking the worktree again shows what is open; nothing new is started.
            shell.ResumeWorktreeInTerminal(wt.Id);
            Assert.Equal(2, sessions.CreatedSessions.Count);

            // Close the agent terminal: the next click shows the remaining terminal instead of resuming the agent again.
            shell.Workspace.CloseTabByUser(agentTab);
            Assert.True(sessions.CreatedSessions[0].IsDisposed);
            shell.ResumeWorktreeInTerminal(wt.Id);
            Assert.Same(plain, shell.Workspace.ActiveTab);
            Assert.Equal(2, sessions.CreatedSessions.Count);

            // Closing the agent's terminal ended it (the daemon reports session_end): with nothing left open,
            // the next click opens a plain terminal instead of resuming.
            shell.Workspace.CloseTabByUser(plain);
            state.ApplyAgentHook(wt.Id, AgentHookFacts.From(AgentRunRules.SessionEndEvent, "claude", null, null, null, DateTimeOffset.Now));
            shell.ResumeWorktreeInTerminal(wt.Id);
            Assert.Equal(3, sessions.CreatedSessions.Count);
            Assert.Null(Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab).AgentLaunchCommand);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Restored_worktree_tab_keeps_its_session_key_so_it_reattaches_instead_of_resuming_twice()
    {
        var root = Directory.CreateTempSubdirectory("pylon-wt-restore-");
        var projDir = Directory.CreateDirectory(Path.Combine(root.FullName, "Proj")).FullName;
        var wtDir = Directory.CreateDirectory(Path.Combine(root.FullName, "wt")).FullName;
        var statePath = Path.Combine(root.FullName, "state.json");
        try
        {
            var git = new FakeGitService();
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
            var proj = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
            var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt", "feat/wt", Path: wtDir));

            (MainShellViewModel Shell, FakePowerShellSessionFactory Sessions) Open(WorkspaceStateService s)
            {
                var sessions = new FakePowerShellSessionFactory();
                var shell = new MainShellViewModel(
                    s, api, dispatcher,
                    new LeftSidebarViewModel(s, new FakeFolderPickerService()),
                    new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
                    new RightInspectorViewModel(s, git, new FileSystemService(), new DiffService()),
                    gitService: git);
                return (shell, sessions);
            }

            var (shell1, _) = Open(state);
            shell1.ResumeWorktreeInTerminal(wt.Id);
            shell1.Shutdown();

            var (shell2, sessions2) = Open(new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath)));
            await shell2.InitializeAsync(restoreOpenTabs: true, autoOpenInitialTab: false);

            var restored = Assert.Single(shell2.Workspace.Tabs.OfType<TerminalTabViewModel>());
            Assert.Equal($"wt-resume:{wt.Id}", restored.TabKey);
            Assert.Equal($"wt-resume:{wt.Id}", Assert.Single(sessions2.CreatedSessions).Options.SessionKey);
            Assert.Equal(wt.Id, restored.WorktreeId);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Terminal_in_a_sibling_folder_belongs_to_its_own_project_not_the_one_sharing_the_name_prefix()
    {
        var root = Directory.CreateTempSubdirectory("pylon-sibling-");
        var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "EdgeManager")).FullName;
        var repoWeb = Directory.CreateDirectory(Path.Combine(root.FullName, "EdgeManagerWeb")).FullName;
        try
        {
            var gitService = new GitService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
            var first = await state.RegisterLocalProjectAsync(repo, activeWorkId: null);
            var second = await state.RegisterLocalProjectAsync(repoWeb, activeWorkId: null);
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var shell = new MainShellViewModel(
                state, api, dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService()),
                new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
                new RightInspectorViewModel(state, gitService, new FileSystemService(), new DiffService()));

            // "Open PowerShell" on the EdgeManagerWeb target: the tab's project is found from its folder.
            await shell.Inspector.LoadProjectAsync(second);
            shell.Inspector.OpenActiveTargetPowerShellCommand.Execute(null);

            var tab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal(second.Id, tab.ProjectId);
            Assert.NotEqual(first.Id, tab.ProjectId);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Automation_opens_a_new_tab_beside_the_folders_open_terminal()
    {
        var dir = Directory.CreateTempSubdirectory("pylon-auto-tab-");
        try
        {
            var gitService = new GitService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
            var sessions = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var workspace = new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api);
            var project = state.GetAllProjects().First(p => p.IsRealPath);

            var open = workspace.OpenOrFocusPowerShell(dir.FullName, "shell", projectId: project.Id);
            var automation = workspace.OpenAutomationTerminal(dir.FullName, "daily-brief", "claude -p", project.Id);

            Assert.NotSame(open, automation);
            Assert.Equal(2, workspace.Tabs.OfType<TerminalTabViewModel>().Count());
            Assert.True(TerminalSessionKey.IsAutomation(automation.TabKey));
            Assert.True(TerminalSessionKey.TryGetAutomationName(automation.TabKey, out var name));
            Assert.Equal("daily-brief", name);
            Assert.Equal("daily-brief", automation.Label);
            Assert.Equal("daily-brief", automation.Title);
            Assert.Equal(project.Id, automation.ProjectId);
            Assert.Equal("claude -p", automation.AgentLaunchCommand);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
