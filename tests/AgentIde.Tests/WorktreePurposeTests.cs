using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Notifications;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class WorktreePurposeTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [Fact]
    public void SampleSeedWorktrees_HaveConcretePurpose_AndExposePurposeInTicketGraphNodes()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var worktrees = state.GetAllWorktrees();

        Assert.NotEmpty(worktrees);
        Assert.All(worktrees, wt => Assert.False(string.IsNullOrWhiteSpace(wt.Purpose)));

        var snapshot = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id);
        Assert.NotNull(snapshot);

        var wtNodes = snapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Worktree).ToList();
        Assert.NotEmpty(wtNodes);
        Assert.All(wtNodes, node => Assert.False(string.IsNullOrWhiteSpace(node.Purpose)));
    }

    [Fact]
    public async Task RightInspector_ShowsPurposeForWorktree_SupportsInlineEditAndCollapse_AndHidesForProject()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-wt-insp-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var store = new JsonAppStateStore(statePath);
            var git = new GitService();
            var fs = new FileSystemService();
            var harness = new BotHarnessService(Path.Combine(tempRoot, "bots"));
            var state = new WorkspaceStateService(git, seedData: null, harness, store);
            var api = new FakeLocalApiInfo();
            var dispatcher = new ImmediateUiDispatcher();
            var theme = new ThemeService();

            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness);
            var workspace = new WorkspaceTabsViewModel(
                new FakePowerShellSessionFactory(),
                dispatcher,
                new MarkdownRenderService(),
                api,
                fs,
                theme);
            var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());
            var shell = new MainShellViewModel(
                state,
                api,
                dispatcher,
                sidebar,
                workspace,
                inspector,
                theme,
                new BotNotificationsViewModel(state, api, dispatcher),
                harness);

            await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);

            // Ticket scope defaults to first worktree -> purpose card visible with assigned bot & purpose
            Assert.True(inspector.ShowWorktreePurposeCard);
            Assert.Equal("아키텍트봇", inspector.ActiveWorktreeAssignedBotName);
            Assert.False(string.IsNullOrWhiteSpace(inspector.ActiveWorktreePurpose));
            Assert.True(inspector.ShowWorktreePurposeBody);

            // Collapse and expand toggle
            inspector.ToggleWorktreePurposeExpandedCommand.Execute(null);
            Assert.False(inspector.IsWorktreePurposeExpanded);
            Assert.False(inspector.ShowWorktreePurposeBody);
            inspector.ToggleWorktreePurposeExpandedCommand.Execute(null);
            Assert.True(inspector.IsWorktreePurposeExpanded);

            // Inline edit -> saves to WorkspaceStateService, persists state.json, updates open TicketGraph HUD JSON
            inspector.BeginEditWorktreePurposeCommand.Execute(null);
            Assert.True(inspector.IsEditingWorktreePurpose);
            inspector.WorktreePurposeDraft = "결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적";
            inspector.SaveWorktreePurposeCommand.Execute(null);

            Assert.False(inspector.IsEditingWorktreePurpose);
            Assert.Equal("결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적", inspector.ActiveWorktreePurpose);
            Assert.Equal("결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적", state.GetWorktree("wt-payment-core")!.Purpose);

            var graphTab = Assert.IsType<TicketGraphTabViewModel>(workspace.ActiveTab);
            var wtNode = graphTab.Snapshot.Nodes.First(n => n.WorktreeId == "wt-payment-core");
            Assert.Equal("결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적", wtNode.Purpose);

            using var graphJsonDoc = JsonDocument.Parse(graphTab.GraphJson);
            var jsonNodes = graphJsonDoc.RootElement.GetProperty("snapshot").GetProperty("nodes");
            var matchedPurpose = jsonNodes.EnumerateArray()
                .First(n => n.GetProperty("id").GetString() == "wt:wt-payment-core")
                .GetProperty("purpose")
                .GetString();
            Assert.Equal("결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적", matchedPurpose);

            // Reload from state.json -> edited purpose persisted!
            var reloadedState = store.Load();
            Assert.NotNull(reloadedState);
            Assert.Contains(
                reloadedState.Worktrees,
                w => w.Id == "wt-payment-core" && w.Purpose == "결제 승인 타임아웃 재시도 멱등키 브레이크포인트 추적");

            // Selecting a raw project hides the worktree purpose card cleanly
            var project = state.GetProject("proj-checkout")!;
            await inspector.LoadProjectAsync(project);
            Assert.False(inspector.ShowWorktreePurposeCard);
            Assert.False(inspector.IsWorktreeTarget);

            shell.Shutdown();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AddWorktreeDialog_ValidatesCreatesWithPurpose_AndPersistsAcrossRestart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-wt-dlg-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var store1 = new JsonAppStateStore(statePath);
            var harness = new BotHarnessService(Path.Combine(tempRoot, "bots"));
            var git = new GitService();
            var state1 = new WorkspaceStateService(git, seedData: null, harness, store1);
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var sidebar1 = new LeftSidebarViewModel(state1, new FakeFolderPickerService(), harness);
            var workspace1 = new WorkspaceTabsViewModel(
                new FakePowerShellSessionFactory(),
                dispatcher,
                new MarkdownRenderService(),
                api);
            var inspector1 = new RightInspectorViewModel(state1, git, new FileSystemService(), new DiffService());
            var shell1 = new MainShellViewModel(state1, api, dispatcher, sidebar1, workspace1, inspector1);

            await shell1.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);

            var checkoutProject = state1.GetProject("proj-checkout")!;
            sidebar1.OpenAddWorktreeDialogCommand.Execute(checkoutProject);
            Assert.True(sidebar1.IsAddWorktreeDialogOpen);

            sidebar1.NewWorktreeName = "wt-debug-timeout";
            Assert.Equal("feat/wt-debug-timeout", sidebar1.NewWorktreeBranch);

            // Empty purpose triggers validation error
            sidebar1.ConfirmAddWorktreeCommand.Execute(null);
            Assert.True(sidebar1.IsAddWorktreeDialogOpen);
            Assert.False(string.IsNullOrWhiteSpace(sidebar1.AddWorktreeValidationError));

            // Fill purpose & confirm -> creates worktree, selects in inspector, persists state.json
            sidebar1.NewWorktreePurpose = "PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증";
            sidebar1.ConfirmAddWorktreeCommand.Execute(null);
            await Task.Delay(50);

            Assert.False(sidebar1.IsAddWorktreeDialogOpen);
            Assert.True(inspector1.ShowWorktreePurposeCard);
            Assert.Equal("wt-debug-timeout", inspector1.ActiveTargetName);
            Assert.Equal("PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증", inspector1.ActiveWorktreePurpose);

            shell1.Shutdown();

            // Cold restart verifies newly created worktree + Purpose restored from state.json
            var state2 = new WorkspaceStateService(git, seedData: null, harness, new JsonAppStateStore(statePath));
            var restoredWt = state2.GetAllWorktrees().FirstOrDefault(w => w.Name == "wt-debug-timeout");
            Assert.NotNull(restoredWt);
            Assert.Equal("feat/wt-debug-timeout", restoredWt.BranchName);
            Assert.Equal("PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증", restoredWt.Purpose);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task KestrelWorktreesApi_CreatesAndUpdatesWorktreePurpose_EndToEnd()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var apiHost = new LocalApiHostService(state);

        using var cts = new CancellationTokenSource();
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        apiHost.Ready += (_, _) => readyTcs.TrySetResult();

        await apiHost.StartAsync(cts.Token);
        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
            http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);

            var createResp = await http.PostAsJsonAsync(
                "/api/worktrees",
                new WorktreeCreateRequest(
                    ProjectId: "proj-checkout",
                    Name: "wt-api-debug",
                    BranchName: "fix/api-debug",
                    Purpose: "외부 API에서 기록한 디버깅 목적",
                    TicketId: SampleWorkspaceSeed.Ticket1Id,
                    AssignedBotId: "bot-qa"),
                ApiJsonOptions);

            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(created);
            Assert.Equal("외부 API에서 기록한 디버깅 목적", created.Purpose);

            var updateResp = await http.PutAsJsonAsync(
                $"/api/worktrees/{created.Id}",
                new WorktreeUpdateRequest(Purpose: "업데이트된 디버깅 메모"),
                ApiJsonOptions);

            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
            var updated = await updateResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(updated);
            Assert.Equal("업데이트된 디버깅 메모", updated.Purpose);
            Assert.Equal("업데이트된 디버깅 메모", state.GetWorktree(created.Id)!.Purpose);

            var listResp = await http.GetFromJsonAsync<List<WorktreeModel>>(
                $"/api/worktrees?ticketId={SampleWorkspaceSeed.Ticket1Id}",
                ApiJsonOptions);
            Assert.NotNull(listResp);
            Assert.Contains(listResp, w => w.Id == created.Id && w.Purpose == "업데이트된 디버깅 메모");
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }
}
