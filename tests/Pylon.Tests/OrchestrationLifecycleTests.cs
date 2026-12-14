using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Xunit;

namespace Pylon.Tests;

public sealed class OrchestrationLifecycleTests
{
    [Fact]
    public async Task CompleteWorkAsync_WithTeardown_CompletesWorkAndRemovesWorktrees()
    {
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create());
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(
            new FakePowerShellSessionFactory(),
            dispatcher,
            new MarkdownRenderService(),
            api,
            new FileSystemService());
        var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(state, api, dispatcher, sidebar, workspace, inspector, gitService: git);

        var work = state.AddWork(new WorkCreateRequest("정리 테스트 작업", "완료 및 워크트리 제거"));
        var project = state.GetAllProjects().First();
        var wt = state.AddWorktree(new WorktreeCreateRequest(project.Id, "wt-teardown-1", "feat/teardown-1", Purpose: "임시 작업", WorkId: work.Id));

        var result = await shell.CompleteWorkAsync(work.Id, removeWorktrees: true);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.RemovedWorktreeCount);
        Assert.Equal(WorkStatus.Completed, state.GetWork(work.Id)!.Status);
        Assert.Null(state.GetWorktree(wt.Id));
        Assert.Contains(state.GetWork(work.Id)!.SafeActivityLog, a => a.Title == "작업 완료");
    }
}
