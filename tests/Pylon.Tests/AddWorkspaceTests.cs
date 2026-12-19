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

/// <summary>Desktop Ctrl+B Shift+N opens the add-workspace dialog; TUI navigation helpers.</summary>
public sealed class AddWorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-addws-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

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
