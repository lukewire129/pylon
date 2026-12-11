using Grove.Core.Core.Scratch;
using Grove.Core.Core.Services;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;

namespace Grove.Tests;

public sealed class EmptyWorkspaceActionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("grove-empty-action-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task EmptyWorkspace_ScratchPadStartsAChat_OtherProjectsOpenATerminal()
    {
        var plain = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;
        var pad = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var sessions = new FakePowerShellSessionFactory();
        var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(Path.Combine(_root, "state.json")));
        var plainProject = await state.RegisterLocalProjectAsync(plain, activeWorkId: null);
        var padProject = await state.RegisterLocalProjectAsync(pad, activeWorkId: null);
        var shell = new MainShellViewModel(
            state, api, dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService()),
            new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        shell.Sidebar.SelectedProjectId = plainProject.Id;
        Assert.Equal("터미널 열기", shell.EmptyWorkspaceActionLabel);

        shell.Sidebar.SelectedProjectId = padProject.Id;
        Assert.Equal("Chat 시작하기", shell.EmptyWorkspaceActionLabel);

        shell.OpenCurrentWorkspaceTerminalCommand.Execute(null);
        Assert.IsNotType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.NotNull(shell.Workspace.ActiveTab);
        Assert.Empty(sessions.CreatedSessions);
        shell.Shutdown();
    }

    [Fact]
    public void OpeningAChatThatIsInItsOwnWindow_BringsThatWindowForward_InsteadOfDoingNothing()
    {
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
        var folder = Directory.CreateDirectory(Path.Combine(_root, "chat")).FullName;
        var chat = workspace.OpenOrFocusAgentChat(folder, "chat", projectId: null);

        var activated = new List<(WorkspaceTabViewModel Tab, bool Return)>();
        workspace.ActivatePoppedOutTile = (tab, returnToWorkspace) => { activated.Add((tab, returnToWorkspace)); return true; };

        Assert.Same(chat, workspace.OpenOrFocusAgentChat(folder, "chat", projectId: null));
        Assert.Same(chat, workspace.OpenOrFocusAgentChat(folder, "chat", projectId: null, returnToWorkspace: true));
        Assert.Equal([(chat, false), (chat, true)], activated);
    }
}
