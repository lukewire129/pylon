using Pylon.Core.Services;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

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
    public async Task Walking_workspaces_only_moves_the_mark_and_Enter_switches()
    {
        var root = Directory.CreateTempSubdirectory("pylon-nav-");
        MainShellViewModel? shell = null;
        try
        {
            var git = new GitService();
            var state = new WorkspaceStateService(git, seedData: null);
            var alpha = await state.RegisterLocalProjectAsync(Directory.CreateDirectory(Path.Combine(root.FullName, "Alpha")).FullName, activeWorkId: null);
            state.AddWorktree(new WorktreeCreateRequest(alpha.Id, "alpha-fix", "fix/a", Path: Directory.CreateDirectory(Path.Combine(root.FullName, "alpha-fix")).FullName));
            await state.RegisterLocalProjectAsync(Directory.CreateDirectory(Path.Combine(root.FullName, "Beta")).FullName, activeWorkId: null);

            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            shell = new MainShellViewModel(
                state, api, dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService()),
                new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
                new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()));
            await shell.ApplyScopeAsync(WorkScopeOption.All);

            var order = KeyboardNavOrder.Workspaces(shell.Sidebar.GroupedProjects);
            Assert.Equal(3, order.Count);

            string? Selected() => string.IsNullOrEmpty(shell.Sidebar.SelectedWorktreeId) ? shell.Sidebar.SelectedProjectId : shell.Sidebar.SelectedWorktreeId;
            string Id(int i) => order[i].Worktree?.Id ?? order[i].Project.Id;

            string? Marked() => shell.Sidebar.NavCursorWorktreeId ?? shell.Sidebar.NavCursorProjectId;
            var selectedBefore = Selected();
            var tabsBefore = shell.Workspace.Tabs.Count;

            shell.ExecutePrefixCommand("navWorkspaces");
            Assert.True(shell.IsKeyboardNavActive);

            // The arrows walk the sidebar order and wrap around, but open nothing and select nothing.
            foreach (var (delta, expected) in new[] { (1, 0), (1, 1), (1, 2), (1, 0), (-1, 2) })
            {
                shell.StepKeyboardNav(delta);
                await Task.Delay(50);
                Assert.Equal(Id(expected), Marked());
                Assert.Equal(selectedBefore, Selected());
                Assert.Equal(tabsBefore, shell.Workspace.Tabs.Count);
            }

            // Esc (or any other key): the mark goes away and nothing changed.
            shell.EndKeyboardNav();
            await Task.Delay(50);
            Assert.False(shell.IsKeyboardNavActive);
            Assert.Null(Marked());
            Assert.Equal(selectedBefore, Selected());
            Assert.Equal(tabsBefore, shell.Workspace.Tabs.Count);

            // Enter: the marked workspace is opened.
            shell.ExecutePrefixCommand("navWorkspaces");
            shell.StepKeyboardNav(1);
            shell.StepKeyboardNav(1);
            var target = Marked();
            Assert.NotNull(target);
            Assert.NotEqual(selectedBefore, target);
            var targetIndex = Enumerable.Range(0, order.Count).Single(i => Id(i) == target);

            shell.EndKeyboardNav(commit: true);
            await Task.Delay(50);
            Assert.False(shell.IsKeyboardNavActive);
            Assert.Null(Marked());
            Assert.Equal(target, Selected());
            var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.True(WorkspacePath.IsSame(terminal.InitialWorkingDirectory,
                order[targetIndex].Worktree?.Path ?? order[targetIndex].Project.RootPath));
        }
        finally
        {
            // Always shut down so folder watchers, inspector git.exe, and background loads
            // release the temp worktree even when an assertion fails mid-test.
            shell?.Shutdown();
            DeleteTempDirectory(root.FullName);
        }
    }

    /// <summary>
    /// Windows can keep a directory locked for a short time after FileSystemWatcher.Dispose
    /// or after git.exe exits, even once Shutdown has cancelled the inspector load.
    /// </summary>
    private static void DeleteTempDirectory(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }
}
