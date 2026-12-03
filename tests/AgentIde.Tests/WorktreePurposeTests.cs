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
            Assert.Empty(inspector1.ActiveWorktreeParticipants);

            shell1.Shutdown();

            // Cold restart verifies newly created worktree + Purpose + 0 participants restored from state.json
            var state2 = new WorkspaceStateService(git, seedData: null, harness, new JsonAppStateStore(statePath));
            var restoredWt = state2.GetAllWorktrees().FirstOrDefault(w => w.Name == "wt-debug-timeout");
            Assert.NotNull(restoredWt);
            Assert.Equal("feat/wt-debug-timeout", restoredWt.BranchName);
            Assert.Equal("PG 지연 응답 타임아웃 시나리오 로그 추적 및 재시도 상한 검증", restoredWt.Purpose);
            Assert.Empty(restoredWt.EffectiveParticipantBotIds);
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
    public void WorktreeParticipants_NoAutoAssign_SupportsMultiBotJoinRemove_GraphEdges_AndBotDeleteCleanup()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));

        // 1. AddWorktree without bot -> MUST NOT auto-assign any bot
        var freeWorktree = state.AddWorktree(new WorktreeCreateRequest(
            ProjectId: "proj-checkout",
            Name: "wt-no-bot",
            BranchName: "feat/no-bot",
            Purpose: "봇 없이 생성한 일반 워크트리",
            TicketId: SampleWorkspaceSeed.Ticket1Id));

        Assert.Empty(freeWorktree.EffectiveParticipantBotIds);
        Assert.Equal(0, freeWorktree.ParticipantBotCount);
        Assert.False(freeWorktree.HasParticipantBots);
        Assert.Equal(string.Empty, freeWorktree.AssignedBotId);

        // Graph for 0-bot worktree has proj->wt edge only, NO bot->wt edge
        var graphZero = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        var zeroNode = graphZero.Nodes.First(n => n.WorktreeId == freeWorktree.Id);
        Assert.Null(zeroNode.AssignedBotId);
        Assert.Empty(zeroNode.ParticipantBotIds!);
        Assert.DoesNotContain(graphZero.Edges, e => e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.AssignedTo);
        Assert.Contains(graphZero.Edges, e => e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.Contains);

        // 2. Join 2 bots (multi-bot participation)
        var afterFirst = state.AddBotToWorktree(freeWorktree.Id, "bot-arch");
        Assert.NotNull(afterFirst);
        Assert.Equal(["bot-arch"], afterFirst.EffectiveParticipantBotIds);
        Assert.Equal("bot-arch", afterFirst.AssignedBotId);

        var afterSecond = state.AddBotToWorktree(freeWorktree.Id, "bot-qa");
        Assert.NotNull(afterSecond);
        Assert.Equal(["bot-arch", "bot-qa"], afterSecond.EffectiveParticipantBotIds);
        Assert.Equal("bot-arch", afterSecond.AssignedBotId);
        Assert.Equal(2, afterSecond.ParticipantBotCount);
        Assert.True(afterSecond.HasParticipantBots);

        // Query helpers return worktrees & tickets for each bot
        Assert.Contains(state.GetWorktreesForBot("bot-qa"), w => w.Id == freeWorktree.Id);
        Assert.Contains(state.GetTicketsForBot("bot-qa"), t => t.Id == SampleWorkspaceSeed.Ticket1Id);

        // Graph exposes both ParticipantBotIds/Names and creates 2 AssignedTo edges
        var graphMulti = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        var multiNode = graphMulti.Nodes.First(n => n.WorktreeId == freeWorktree.Id);
        Assert.Equal(["bot-arch", "bot-qa"], multiNode.ParticipantBotIds);
        Assert.Equal(["아키텍트봇", "검증봇"], multiNode.ParticipantBotNames);
        Assert.Contains(graphMulti.Edges, e => e.SourceId == "bot:bot-arch" && e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.AssignedTo);
        Assert.Contains(graphMulti.Edges, e => e.SourceId == "bot:bot-qa" && e.TargetId == $"wt:{freeWorktree.Id}" && e.Kind == GraphEdgeKind.AssignedTo);

        // 3. Remove first bot -> shifts AssignedBotId to second bot
        var afterRemoveFirst = state.RemoveBotFromWorktree(freeWorktree.Id, "bot-arch");
        Assert.NotNull(afterRemoveFirst);
        Assert.Equal(["bot-qa"], afterRemoveFirst.EffectiveParticipantBotIds);
        Assert.Equal("bot-qa", afterRemoveFirst.AssignedBotId);

        // 4. Bot deletion proposal approval cleans up worktree participants & subtasks
        var deleteProposal = state.SubmitDeleteBotProposal("bot-qa", "삭제 연쇄 정리 테스트");
        Assert.NotNull(deleteProposal);
        var decision = state.ApproveBotProposal(deleteProposal.Id, preserveHarnessOnDiskOverride: true);
        Assert.True(decision.Succeeded);

        var cleanedWorktree = state.GetWorktree(freeWorktree.Id)!;
        Assert.Empty(cleanedWorktree.EffectiveParticipantBotIds);
        Assert.Equal(string.Empty, cleanedWorktree.AssignedBotId);
        Assert.All(state.GetAllWorktrees(), wt =>
        {
            Assert.DoesNotContain("bot-qa", wt.EffectiveParticipantBotIds);
            Assert.NotEqual("bot-qa", wt.AssignedBotId);
        });
        var snapshotAfterDelete = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
        Assert.All(
            snapshotAfterDelete.Nodes.Where(n => n.Kind == GraphNodeKind.Subtask),
            sub => Assert.NotEqual("bot-qa", sub.AssignedBotId));
    }

    [Fact]
    public async Task KestrelWorktreesApi_SupportsParticipantBotEndpoints_AndNoAutoAssign()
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

            // POST /api/worktrees without bots -> participantBotIds: [], assignedBotId: ""
            var createResp = await http.PostAsJsonAsync(
                "/api/worktrees",
                new WorktreeCreateRequest(
                    ProjectId: "proj-checkout",
                    Name: "wt-api-participants",
                    BranchName: "feat/api-participants",
                    TicketId: SampleWorkspaceSeed.Ticket1Id),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(created);
            Assert.Empty(created.EffectiveParticipantBotIds);
            Assert.Equal(string.Empty, created.AssignedBotId);

            // POST /api/worktrees/{id}/bots/{botId}
            var joinResp1 = await http.PostAsync($"/api/worktrees/{created.Id}/bots/bot-arch", content: null);
            Assert.Equal(HttpStatusCode.OK, joinResp1.StatusCode);
            var joinResp2 = await http.PostAsync($"/api/worktrees/{created.Id}/bots/bot-qa", content: null);
            Assert.Equal(HttpStatusCode.OK, joinResp2.StatusCode);
            var joined = await joinResp2.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(joined);
            Assert.Equal(["bot-arch", "bot-qa"], joined.EffectiveParticipantBotIds);

            // Missing bot or worktree -> 404
            var missingJoin = await http.PostAsync($"/api/worktrees/{created.Id}/bots/bot-nonexistent", content: null);
            Assert.Equal(HttpStatusCode.NotFound, missingJoin.StatusCode);

            // DELETE /api/worktrees/{id}/bots/{botId}
            var leaveResp = await http.DeleteAsync($"/api/worktrees/{created.Id}/bots/bot-arch");
            Assert.Equal(HttpStatusCode.OK, leaveResp.StatusCode);
            var afterLeave = await leaveResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(afterLeave);
            Assert.Equal(["bot-qa"], afterLeave.EffectiveParticipantBotIds);
            Assert.Equal("bot-qa", afterLeave.AssignedBotId);

            // PUT /api/worktrees/{id} with empty participantBotIds clears all participants
            var clearResp = await http.PutAsJsonAsync(
                $"/api/worktrees/{created.Id}",
                new WorktreeUpdateRequest(ParticipantBotIds: Array.Empty<string>()),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
            var cleared = await clearResp.Content.ReadFromJsonAsync<WorktreeModel>(ApiJsonOptions);
            Assert.NotNull(cleared);
            Assert.Empty(cleared.EffectiveParticipantBotIds);
            Assert.Equal(string.Empty, cleared.AssignedBotId);
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }
}
