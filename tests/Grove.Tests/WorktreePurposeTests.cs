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

namespace Grove.Tests;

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
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(botsRootDirectory: harness.BaseBotsDirectory), harness, store);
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

            shell.OpenActiveTicketGraph();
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
            var git = new FakeGitService
            {
                IsGitRepositoryResult = true,
                Branches =
                [
                    new GitBranchInfo("main", IsCurrent: true, IsRemote: false),
                    new GitBranchInfo("develop", IsCurrent: false, IsRemote: false)
                ]
            };
            var state1 = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(botsRootDirectory: harness.BaseBotsDirectory), harness, store1);
            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var sidebar1 = new LeftSidebarViewModel(state1, new FakeFolderPickerService(), harness, git);
            var workspace1 = new WorkspaceTabsViewModel(
                new FakePowerShellSessionFactory(),
                dispatcher,
                new MarkdownRenderService(),
                api);
            var inspector1 = new RightInspectorViewModel(state1, git, new FileSystemService(), new DiffService(), harness);
            var shell1 = new MainShellViewModel(state1, api, dispatcher, sidebar1, workspace1, inspector1);

            await shell1.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);

            var checkoutProject = state1.GetProject("proj-checkout")!;
            sidebar1.OpenAddWorktreeDialogCommand.Execute(checkoutProject);
            await sidebar1.LoadGitBranchesForTargetProjectAsync(checkoutProject);
            Assert.True(sidebar1.IsAddWorktreeDialogOpen);

            // Missing name triggers validation error
            await sidebar1.ConfirmAddWorktreeCommand.ExecuteAsync(null);
            Assert.True(sidebar1.IsAddWorktreeDialogOpen);
            Assert.False(string.IsNullOrWhiteSpace(sidebar1.AddWorktreeValidationError));

            sidebar1.NewWorktreeName = "wt-debug-timeout";
            Assert.Equal("feat/wt-debug-timeout", sidebar1.NewWorktreeBranch);

            // Optional purpose filled & confirm -> creates Git worktree without auto-assigning bots, persists state.json
            sidebar1.NewWorktreePurpose = "PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증";
            await sidebar1.ConfirmAddWorktreeCommand.ExecuteAsync(null);
            await Task.Delay(50);

            Assert.False(sidebar1.IsAddWorktreeDialogOpen);
            Assert.Single(git.AddWorktreeCalls);
            Assert.True(inspector1.ShowWorktreePurposeCard);
            Assert.Equal("wt-debug-timeout", inspector1.ActiveTargetName);
            Assert.Equal("PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증", inspector1.ActiveWorktreePurpose);

            shell1.Shutdown();

            // Cold restart verifies newly created worktree + Purpose + 0 participants restored from state.json
            var state2 = new WorkspaceStateService(git, seedData: null, harness, new JsonAppStateStore(statePath));
            var restoredWt = state2.GetAllWorktrees().FirstOrDefault(w => w.Name == "wt-debug-timeout");
            Assert.NotNull(restoredWt);
            Assert.Equal("feat/wt-debug-timeout", restoredWt.BranchName);
            Assert.Equal("PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증", restoredWt.Purpose);
            Assert.Equal(string.Empty, restoredWt.AssignedBotId);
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

    [Fact]
    public void Worktree_NoAutoAssign_SingleAssignedBot_AndBotDeleteCleanup()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));

        // 1. AddWorktree without bot -> MUST NOT auto-assign any bot
        var freeWorktree = state.AddWorktree(new WorktreeCreateRequest(
            ProjectId: "proj-checkout",
            Name: "wt-no-bot",
            BranchName: "feat/no-bot",
            Purpose: "봇 없이 생성한 일반 워크트리",
            TicketId: SampleWorkspaceSeed.Ticket1Id));

        Assert.Equal(string.Empty, freeWorktree.AssignedBotId);
        Assert.Equal(WorktreeRunStatus.Idle, freeWorktree.RunStatus);

        var graphZero = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        var zeroNode = graphZero.Nodes.First(n => n.WorktreeId == freeWorktree.Id);
        Assert.Null(zeroNode.AssignedBotId);
        Assert.DoesNotContain(graphZero.Edges, e => e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.AssignedTo);
        Assert.Contains(graphZero.Edges, e => e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.Contains);

        // 2. Assign a single primary bot
        var assigned = state.UpdateWorktree(freeWorktree.Id, new WorktreeUpdateRequest(AssignedBotId: "bot-qa"));
        Assert.NotNull(assigned);
        Assert.Equal("bot-qa", assigned.AssignedBotId);
        Assert.Contains(state.GetWorktreesForBot("bot-qa"), w => w.Id == freeWorktree.Id);

        var graphAssigned = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        Assert.Contains(graphAssigned.Edges, e => e.SourceId == "bot:bot-qa" && e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.AssignedTo);

        // 3. Deleting the bot clears worktree assignment & subtasks
        Assert.True(state.DeleteBot("bot-qa", preserveHarnessOnDisk: true));

        var cleanedWorktree = state.GetWorktree(freeWorktree.Id)!;
        Assert.Equal(string.Empty, cleanedWorktree.AssignedBotId);
        Assert.All(state.GetAllWorktrees(), wt => Assert.NotEqual("bot-qa", wt.AssignedBotId));
        var snapshotAfterDelete = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        Assert.All(
            snapshotAfterDelete.Nodes.Where(n => n.Kind == GraphNodeKind.Subtask),
            sub => Assert.NotEqual("bot-qa", sub.AssignedBotId));
    }

    [Fact]
    public async Task KestrelWorktreesApi_RejectsRemovedParticipantEndpoints()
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
                    Name: "wt-api-single",
                    BranchName: "feat/api-single",
                    TicketId: SampleWorkspaceSeed.Ticket1Id),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(created);
            Assert.Equal(string.Empty, created.AssignedBotId);

            var join = await http.PostAsync($"/api/worktrees/{created.Id}/bots/bot-arch", content: null);
            Assert.True(join.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
            var leave = await http.DeleteAsync($"/api/worktrees/{created.Id}/bots/bot-arch");
            Assert.True(leave.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }
}
