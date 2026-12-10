using Grove.Core.Core.Services;
using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;

namespace Grove.Tests;

/// <summary>Ctrl+B w / a: arrow keys walk workspaces / agents in sidebar order.</summary>
public class KeyboardNavTests
{
    [Theory]
    [InlineData(3, -1, 1, 0)]   // nothing selected: down starts at the top
    [InlineData(3, -1, -1, 2)]  // ...up starts at the bottom
    [InlineData(3, 2, 1, 0)]    // wraps around
    [InlineData(3, 0, -1, 2)]
    [InlineData(0, -1, 1, -1)]  // nothing to walk
    public void Step_wraps_around(int count, int current, int delta, int expected) =>
        Assert.Equal(expected, KeyboardNavOrder.Step(count, current, delta));

    [Fact]
    public async Task Walking_workspaces_opens_them_in_sidebar_order_and_ends_back_in_the_terminal()
    {
        var root = Directory.CreateTempSubdirectory("grove-nav-");
        try
        {
            var git = new GitService();
            var state = new WorkspaceStateService(git, seedData: null);
            var alpha = await state.RegisterLocalProjectAsync(Directory.CreateDirectory(Path.Combine(root.FullName, "Alpha")).FullName, activeWorkId: null);
            state.AddWorktree(new WorktreeCreateRequest(alpha.Id, "alpha-fix", "fix/a", Path: Directory.CreateDirectory(Path.Combine(root.FullName, "alpha-fix")).FullName));
            await state.RegisterLocalProjectAsync(Directory.CreateDirectory(Path.Combine(root.FullName, "Beta")).FullName, activeWorkId: null);

            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var shell = new MainShellViewModel(
                state, api, dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService()),
                new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
                new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()));
            await shell.ApplyScopeAsync(WorkScopeOption.All);

            var order = KeyboardNavOrder.Workspaces(shell.Sidebar.GroupedProjects);
            Assert.Equal(3, order.Count);

            string? Selected() => string.IsNullOrEmpty(shell.Sidebar.SelectedWorktreeId) ? shell.Sidebar.SelectedProjectId : shell.Sidebar.SelectedWorktreeId;
            string Id(int i) => order[i].Worktree?.Id ?? order[i].Project.Id;

            shell.ExecutePrefixCommand("navWorkspaces");
            Assert.True(shell.IsKeyboardNavActive);

            foreach (var (delta, expected) in new[] { (1, 0), (1, 1), (1, 2), (1, 0), (-1, 2) })
            {
                shell.StepKeyboardNav(delta);
                await Task.Delay(50);
                Assert.Equal(Id(expected), Selected());
                var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
                Assert.True(WorkspacePath.IsSame(terminal.InitialWorkingDirectory, order[expected].Worktree?.Path ?? order[expected].Project.RootPath));
            }

            shell.EndKeyboardNav();
            Assert.False(shell.IsKeyboardNavActive);
            shell.Shutdown(); // releases the folder watchers before the temp folder is deleted
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
