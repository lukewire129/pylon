using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Terminal;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Pylon.Core.Workers;
using Xunit;

namespace Pylon.Tests;

/// <summary>Ctrl+B Shift+N: a folder becomes a workspace (the desktop asks with a dialog, the TUI with one line).</summary>
public sealed class AddWorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-addws-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static AgentHookEventRequest Request(string? folder) => new(AgentReviewRules.AddWorkspaceEvent, Cwd: folder);

    [Fact]
    public void AFolder_BecomesAWorkspace_AndAddingItAgainReturnsTheSameOne()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = Folder("alpha");

        var first = AgentHookProcessor.AddWorkspace(state, Request(folder));
        Assert.True(first.Matched, first.Message);
        Assert.Null(first.WorktreeId);
        var project = Assert.Single(state.GetAllProjects());
        Assert.Equal(project.Id, first.ProjectId);
        Assert.Equal("alpha", project.Name);
        Assert.True(WorkspacePath.IsSame(project.RootPath, folder));

        // A trailing separator or quotes (pasted from Explorer) name the same folder.
        var again = AgentHookProcessor.AddWorkspace(state, Request($"\"{folder}{Path.DirectorySeparatorChar}\""));
        Assert.True(again.Matched, again.Message);
        Assert.Equal(project.Id, again.ProjectId);
        Assert.Contains("이미", again.Message);
        Assert.Single(state.GetAllProjects());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative\\folder")]
    public void AFolderThatIsNotAFullPath_IsRefused(string? folder)
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);

        Assert.False(AgentHookProcessor.AddWorkspace(state, Request(folder)).Matched);
        Assert.Empty(state.GetAllProjects());
    }

    [Fact]
    public void AMissingFolder_IsRefused()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);

        var response = AgentHookProcessor.AddWorkspace(state, Request(Path.Combine(_root, "nope")));
        Assert.False(response.Matched);
        Assert.Contains("폴더가 없습니다", response.Message);
        Assert.Empty(state.GetAllProjects());
    }

    [Fact]
    public void AFolderThatIsAlreadyAWorktree_AnswersWithThatWorktree()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var projectId = AgentHookProcessor.AddWorkspace(state, Request(Folder("alpha"))).ProjectId!;
        var worktree = state.AddWorktree(new WorktreeCreateRequest(projectId, "alpha-fix", "fix/a", Path: Folder("alpha-fix")));

        var response = AgentHookProcessor.AddWorkspace(state, Request(worktree.Path));
        Assert.True(response.Matched, response.Message);
        Assert.Equal(worktree.Id, response.WorktreeId);
        Assert.Single(state.GetAllProjects());
    }

    [Fact]
    public async Task Desktop_ShiftN_OpensTheAddWorkspaceDialog()
    {
        var git = new GitService();
        var state = new WorkspaceStateService(git, seedData: null);
        await state.RegisterLocalProjectAsync(Folder("alpha"), activeWorkId: null);
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var shell = new MainShellViewModel(
            state, api, dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService()),
            new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()));
        try
        {
            await shell.ApplyScopeAsync(WorkScopeOption.All);

            shell.ExecutePrefixCommand("addWorkspace");

            Assert.True(shell.Sidebar.IsAddProjectDialogOpen);
            Assert.Single(state.GetAllProjects());
        }
        finally
        {
            shell.Sidebar.CancelAddProjectCommand.Execute(null);
            shell.Shutdown();
        }
    }

    [Fact]
    public void WithoutTheDesktopApp_TheNewWorkspaceIsWrittenToTheStateFile()
    {
        var statePath = Path.Combine(_root, "state.json");
        var bots = new BotHarnessService(Path.Combine(_root, "bots"));
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null, bots, new JsonAppStateStore(statePath));

        Assert.True(AgentHookProcessor.AddWorkspace(state, Request(Folder("alpha"))).Matched);
        state.PersistNow();

        var reloaded = new WorkspaceStateService(new FakeGitService(), seedData: null, bots, new JsonAppStateStore(statePath));
        Assert.Equal("alpha", Assert.Single(reloaded.GetAllProjects()).Name);
    }

    [Fact]
    public void ShellPromptFolder_IsWhereTheShellStandsNow()
    {
        var screen = new VtScreenBuffer(80, 10);
        screen.Feed("PS C:\\repo> cd ..\\other\r\nPS C:\\other> ");
        Assert.Equal("C:\\other", screen.ShellPromptFolder());

        // Something already typed after the prompt does not hide the folder.
        screen.Feed("git st");
        Assert.Equal("C:\\other", screen.ShellPromptFolder());
    }

    [Fact]
    public void ShellPromptFolder_IsNull_WhenTheLineIsNotAPrompt()
    {
        var screen = new VtScreenBuffer(80, 10);
        Assert.Null(screen.ShellPromptFolder());

        screen.Feed("some output > redirected\r\n");
        Assert.Null(screen.ShellPromptFolder());

        screen.Feed("PS relative\\path> ");
        Assert.Null(screen.ShellPromptFolder());

        // An agent or editor on the alternate screen owns the display: whatever it draws is not our prompt.
        screen.Feed("\x1b[?1049h\x1b[HPS C:\\fake> ");
        Assert.Null(screen.ShellPromptFolder());
    }

    [Fact]
    public void TheWalk_GoesThroughScratchPadsFirst_ThenWorkspaces()
    {
        ProjectModel Project(string id) => new(id, id, Path.Combine(_root, id), "main", "", IsRealPath: false);
        var pads = new[] { new ScratchPadItem(Project("pad-b"), IsPinned: true), new ScratchPadItem(Project("pad-a"), IsPinned: false) };

        var order = KeyboardNavOrder.Workspaces(pads, []);

        Assert.Equal(["pad-b", "pad-a"], order.Select(o => o.Project.Id));
        Assert.All(order, o => Assert.Null(o.Worktree));
    }
}
