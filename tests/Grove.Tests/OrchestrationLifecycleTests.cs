using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.Core.Workers;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;
using Xunit;

namespace Grove.Tests;

public sealed class OrchestrationLifecycleTests
{
    [Fact]
    public async Task CompleteTicketAsync_WithTeardown_CompletesTicketAndRemovesWorktrees()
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

        var ticket = state.AddTicket(new TicketCreateRequest("정리 테스트 작업", "완료 및 워크트리 제거"));
        var project = state.GetAllProjects().First();
        var wt = state.AddWorktree(new WorktreeCreateRequest(project.Id, "wt-teardown-1", "feat/teardown-1", Purpose: "임시 작업", TicketId: ticket.Id));

        var result = await shell.CompleteTicketAsync(ticket.Id, removeWorktrees: true);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.RemovedWorktreeCount);
        Assert.Equal(WorkStatus.Completed, state.GetTicket(ticket.Id)!.Status);
        Assert.Null(state.GetWorktree(wt.Id));
        Assert.Contains(state.GetTicket(ticket.Id)!.SafeActivityLog, a => a.Title == "티켓 완료");
    }

    [Fact]
    public async Task OrchestrateApi_LiveEdgeAndEdgeManager_CreatesWorktreesUnderGroveWorks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"grove-orch-test-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        Directory.CreateDirectory(botsRoot);

        try
        {
            var liveEdgeDir = Path.Combine(tempRoot, "LiveEdge");
            var edgeManagerDir = Path.Combine(tempRoot, "EdgeManager");
            Directory.CreateDirectory(liveEdgeDir);
            Directory.CreateDirectory(edgeManagerDir);

            var git = new FakeGitService();
            var harness = new BotHarnessService(botsRoot);
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(), harness);
            await state.RegisterLocalProjectAsync(liveEdgeDir, activeTicketId: null);
            await state.RegisterLocalProjectAsync(edgeManagerDir, activeTicketId: null);

            using var host = new LocalApiHostService(state);
            await host.StartAsync(CancellationToken.None);

            try
            {
                using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
                http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, host.SessionToken);

                var resp = await http.PostAsJsonAsync("/api/orchestrate", new
                {
                    title = "LiveEdge - EdgeManager 연동 버그 조사",
                    summary = "두 프로젝트 간 통신 버그 점검",
                    autoRun = false,
                    tasks = new[]
                    {
                        new { project = "LiveEdge", prompt = "EdgeManager 연동 버그 조사" },
                        new { project = "EdgeManager", prompt = "LiveEdge 연동 버그 조사" }
                    }
                });

                Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

                var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                jsonOpts.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                var body = await resp.Content.ReadFromJsonAsync<OrchestrateResponse>(jsonOpts);

                Assert.NotNull(body);
                Assert.Equal(2, body!.Dispatches.Count);
                Assert.All(body.Dispatches, d => Assert.NotNull(d.Worktree));
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
