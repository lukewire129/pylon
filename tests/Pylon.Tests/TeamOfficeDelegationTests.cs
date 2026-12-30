using System.Text.Json;
using Pylon.Cli;
using Pylon.Core.Delegations;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Pylon.Core.Workers;

namespace Pylon.Tests;

public sealed class TeamOfficeDelegationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _delegationsFile;
    private readonly string _repoDir;

    public TeamOfficeDelegationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pylon-team-office-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _delegationsFile = Path.Combine(_tempDir, "delegations.json");
        _repoDir = Path.Combine(_tempDir, "pylon");
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup race.
        }
    }

    private (
        MainShellViewModel Shell,
        WorkspaceStateService State,
        FakePowerShellSessionFactory SessionFactory,
        DelegationStore Store) CreateShell()
    {
        var gitService = new FakeGitService();
        var fileSystem = new FileSystemService();
        var diffService = new DiffService();
        var markdownService = new MarkdownRenderService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(_repoDir));

        var sessionFactory = new FakePowerShellSessionFactory();
        var folderPicker = new FakeFolderPickerService();
        var apiInfo = new FakeLocalApiInfo();
        var dispatcher = new ImmediateUiDispatcher();
        var store = new DelegationStore(_delegationsFile);

        var sidebar = new LeftSidebarViewModel(state, folderPicker);
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, markdownService, apiInfo);
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
        var shell = new MainShellViewModel(
            state,
            apiInfo,
            dispatcher,
            sidebar,
            workspace,
            inspector,
            delegationStore: store);

        return (shell, state, sessionFactory, store);
    }

    [Fact]
    public void SpecJsonSchema_RoundTripsExactFieldNamesAndEnumStrings()
    {
        const string specJson = """
        {
          "delegationId": "del_20261226_01",
          "title": "PR #41 리뷰",
          "repo": "pylon",
          "agentType": "claude",
          "sessionId": "tab-claude-041",
          "status": "waiting_decision",
          "progress": 100,
          "ciPassed": true,
          "speechBubble": "PR #41 리뷰 끝! Medium 2건 어떡할까요?",
          "reportSummary": "High 버그 없음 — Medium 2건 이어서 수정할까요?",
          "findings": [
            {
              "id": "01",
              "title": "LoadPreviousSession 배너 불일치",
              "detail": "이전 세션을 불러올 때 배너가 실제 상태와 다르게 표시됩니다",
              "severity": "medium",
              "impactTag": "세션 복원 · UI"
            },
            {
              "id": "02",
              "title": "Dismiss 파일 잠금 시 메모 삭제 위험",
              "detail": "파일이 잠긴 상태에서 닫으면 메모가 지워질 수 있습니다",
              "severity": "medium",
              "impactTag": "데이터 손실 위험"
            }
          ],
          "recommendedAction": {
            "type": "reuse_session",
            "label": "같은 Claude 세션에 수정 지시",
            "prompt": "위 Medium 2건(LoadPreviousSession 배너, Dismiss 파일 잠금)을 현재 세션에서 이어서 수정해줘."
          },
          "nextTargets": ["antigravity", "grok-build"]
        }
        """;

        var item = JsonSerializer.Deserialize<DelegationItem>(specJson, DelegationJson.SerializerOptions);
        Assert.NotNull(item);
        Assert.Equal("del_20261226_01", item.DelegationId);
        Assert.Equal(DelegationStatus.WaitingDecision, item.Status);
        Assert.True(item.CiPassed);
        Assert.Equal(2, item.SafeFindings.Count);
        Assert.Equal("세션 복원 · UI", item.SafeFindings[0].ImpactTag);
        Assert.Equal(DelegationActionType.ReuseSession, item.RecommendedAction?.Type);
        Assert.Equal(["antigravity", "grok-build"], item.SafeNextTargets);

        var reserialized = JsonSerializer.Serialize(item, DelegationJson.CompactOptions);
        Assert.Contains("\"status\":\"waiting_decision\"", reserialized, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"reuse_session\"", reserialized, StringComparison.Ordinal);
        Assert.Contains("\"ciPassed\":true", reserialized, StringComparison.Ordinal);
    }

    [Fact]
    public void DelegationStore_UpsertLoadAndRemove_PersistsAtomically()
    {
        using var store = new DelegationStore(_delegationsFile);
        var sample = DelegationSampleSeed.CreateSampleBoard();
        store.Save(sample);

        var loaded = store.Load();
        Assert.Equal(4, loaded.Delegations.Count);
        Assert.Equal("비서봇 그로기", loaded.AssistantName);

        store.Upsert(loaded.Delegations[0] with { Status = DelegationStatus.Running, Progress = 42 });
        var updated = store.Load().Delegations.First(d => d.DelegationId == "del_20261226_01");
        Assert.Equal(DelegationStatus.Running, updated.Status);
        Assert.Equal(42, updated.Progress);

        store.Remove("del_20261226_04");
        Assert.Equal(3, store.Load().Delegations.Count);
    }

    [Fact]
    public async Task ReuseSessionDecision_SendsPromptToExistingOpenTerminal_WithoutSpawningNewTab()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var term = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            var fakeSession = sessionFactory.CreatedSessions.Last();
            var received = new List<string>();
            fakeSession.OutputReceived += (_, chunk) => received.Add(chunk);

            store.Upsert(new DelegationItem(
                DelegationId: "del_reuse_01",
                Title: "PR #41 리뷰",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: term.TabKey,
                Status: DelegationStatus.WaitingDecision,
                Progress: 100,
                CiPassed: true,
                SpeechBubble: "Medium 2건 어떡할까요?",
                ReportSummary: "High 버그 없음 — Medium 2건 이어서 수정할까요?",
                RecommendedAction: new DelegationRecommendedAction(
                    DelegationActionType.ReuseSession,
                    "같은 Claude 세션에 수정 지시",
                    "Medium 2건을 현재 세션에서 바로 수정해줘."),
                WorkingDirectory: _repoDir));

            shell.OpenTeamOffice();
            Assert.Equal(1, shell.WaitingDelegationCount);
            var officeCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            Assert.True(officeCard.IsTeamOfficeDocument);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(officeCard.Document);

            var outbound = new List<string>();
            officeTab.WebMessageOutbound += (_, json) => outbound.Add(json);

            var tabCountBefore = shell.Workspace.Tabs.Count;
            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "decision",
                delegationId = "del_reuse_01",
                action = "reuse_session"
            }));

            Assert.Equal(tabCountBefore, shell.Workspace.Tabs.Count);
            Assert.Contains(received, chunk => chunk.Contains("Medium 2건을 현재 세션에서 바로 수정해줘.", StringComparison.Ordinal));

            var saved = store.Load().Delegations.Single(d => d.DelegationId == "del_reuse_01");
            Assert.Equal(DelegationStatus.Running, saved.Status);
            Assert.Equal(0, shell.WaitingDelegationCount);
            Assert.Equal(DelegationActionType.ReuseSession, saved.LastDecision?.ActionType);
            Assert.Contains(outbound, m => m.Contains("\"type\":\"actionResult\"", StringComparison.Ordinal) && m.Contains("\"ok\":true", StringComparison.Ordinal));
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task CustomInstruction_SendsOneLineCommentToExistingSession()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var term = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            var fakeSession = sessionFactory.CreatedSessions.Last();
            var received = new List<string>();
            fakeSession.OutputReceived += (_, chunk) => received.Add(chunk);

            store.Upsert(new DelegationItem(
                DelegationId: "del_custom_01",
                Title: "PR #41 리뷰",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: term.TabKey,
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: _repoDir));

            shell.OpenTeamOffice();
            var officeCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(officeCard.Document);

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "decision",
                delegationId = "del_custom_01",
                action = "custom",
                prompt = "2번만 먼저 고쳐줘"
            }));

            Assert.Contains(received, chunk => chunk.Contains("2번만 먼저 고쳐줘", StringComparison.Ordinal));
            var saved = store.Load().Delegations.Single(d => d.DelegationId == "del_custom_01");
            Assert.Equal(DelegationStatus.Running, saved.Status);
            Assert.Equal("2번만 먼저 고쳐줘", saved.LastDecision?.Prompt);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task HandoffDecision_WritesStructuredContextAndOpensNewAgentTab()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var originTerm = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            store.Upsert(new DelegationItem(
                DelegationId: "del_ho_01",
                Title: "PR #41 리뷰",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: originTerm.TabKey,
                Status: DelegationStatus.WaitingDecision,
                ReportSummary: "High 버그 없음 — Medium 2건 이어서 수정할까요?",
                Findings:
                [
                    new DelegationFinding("01", "배너 불일치", "세션 복원 시 배너 오류", "medium", "세션 복원 · UI")
                ],
                NextTargets: ["antigravity", "grok-build"],
                WorkingDirectory: _repoDir));

            shell.OpenTeamOffice();
            var officeCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(officeCard.Document);
            var sessionsBefore = sessionFactory.CreatedSessions.Count;

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "decision",
                delegationId = "del_ho_01",
                action = "handoff",
                targetAgent = "antigravity",
                prompt = "테스트까지 추가해서 고쳐줘"
            }));

            Assert.Equal(sessionsBefore + 1, sessionFactory.CreatedSessions.Count);
            var newSession = sessionFactory.CreatedSessions.Last();
            Assert.NotNull(newSession.Options.StartupCommand);
            Assert.StartsWith("agy ", newSession.Options.StartupCommand, StringComparison.Ordinal);

            var board = store.Load();
            Assert.Equal(2, board.Delegations.Count);
            var source = board.Delegations.Single(d => d.DelegationId == "del_ho_01");
            Assert.Equal(DelegationStatus.Done, source.Status);
            Assert.NotNull(source.LastDecision?.Note);
            Assert.True(File.Exists(source.LastDecision!.Note));
            Assert.StartsWith(store.HandoffsDirectory, source.LastDecision.Note!, StringComparison.OrdinalIgnoreCase);
            var handoffMarkdown = File.ReadAllText(source.LastDecision.Note!);
            Assert.Contains("배너 불일치", handoffMarkdown, StringComparison.Ordinal);
            Assert.Contains("테스트까지 추가해서 고쳐줘", handoffMarkdown, StringComparison.Ordinal);

            var child = board.Delegations.Single(d => d.DelegationId != "del_ho_01");
            Assert.Equal("antigravity", child.AgentType);
            Assert.Equal(DelegationStatus.Running, child.Status);
            Assert.Equal(newSession.Options.SessionKey, child.SessionId);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task CompleteAndJumpToSession_WorkEndToEnd()
    {
        var (shell, _, _, store) = CreateShell();
        try
        {
            var term = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            store.Upsert(new DelegationItem(
                DelegationId: "del_done_01",
                Title: "PR #39 후속",
                Repo: "pylon",
                AgentType: "grok-build",
                SessionId: term.TabKey,
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: _repoDir));

            shell.OpenTeamOffice();
            var officeCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(officeCard.Document);
            Assert.Same(officeCard, shell.Workspace.ActiveTab);

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "jumpToSession",
                delegationId = "del_done_01",
                sessionId = term.TabKey
            }));
            Assert.Same(term, shell.Workspace.ActiveTab);

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "decision",
                delegationId = "del_done_01",
                action = "complete"
            }));

            var completed = store.Load().Delegations.Single(d => d.DelegationId == "del_done_01");
            Assert.Equal(DelegationStatus.Done, completed.Status);
            Assert.Equal(100, completed.Progress);
            Assert.Equal(0, shell.WaitingDelegationCount);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task DemoMode_DoesNotMutateRealDelegationsFile()
    {
        var (shell, _, _, store) = CreateShell();
        try
        {
            shell.OpenTeamOffice();
            var officeCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(officeCard.Document);

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new { type = "toggleDemo", enabled = true }));
            Assert.True(officeTab.IsDemoMode);
            Assert.Equal(4, officeTab.CurrentBoard.Delegations.Count);
            Assert.False(File.Exists(_delegationsFile));

            await officeTab.HandleWebMessageAsync(JsonSerializer.Serialize(new
            {
                type = "decision",
                delegationId = "del_20261226_01",
                action = "complete"
            }));

            Assert.Equal(0, officeTab.WaitingCount);
            Assert.False(File.Exists(_delegationsFile));
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task DelegationCliHandler_SupportsStartProgressReportUpsertAndDone()
    {
        var notified = 0;
        Task Notify(CancellationToken _)
        {
            notified++;
            return Task.CompletedTask;
        }

        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        var rc1 = await DelegationCliHandler.ExecuteAsync(
            ["start", "--path", _delegationsFile, "--id", "del_cli_1", "--title", "PR #55 리뷰", "--repo", "pylon", "--agent", "claude", "--session", "tab-55"],
            stdout: out1, stderr: err1, notifyAppAsync: Notify);
        Assert.Equal(0, rc1);
        Assert.Equal("del_cli_1", out1.ToString().Trim());

        var rc2 = await DelegationCliHandler.ExecuteAsync(
            ["progress", "del_cli_1", "68", "--bubble", "테스트 작성 중...", "--path", _delegationsFile],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify);
        Assert.Equal(0, rc2);

        var rc3 = await DelegationCliHandler.ExecuteAsync(
            [
                "report", "del_cli_1",
                "--path", _delegationsFile,
                "--summary", "High 없음 — Medium 1건 수정할까요?",
                "--bubble", "리뷰 끝!",
                "--ci-passed", "true",
                "--finding", "캐시 누락|키 만료 시 재조회 누락|medium|성능",
                "--recommend-label", "같은 Claude 세션에 수정 지시",
                "--recommend-prompt", "캐시 누락 수정해줘",
                "--next", "antigravity"
            ],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify);
        Assert.Equal(0, rc3);

        using var store = new DelegationStore(_delegationsFile);
        var reported = store.Load().Delegations.Single(d => d.DelegationId == "del_cli_1");
        Assert.Equal(DelegationStatus.WaitingDecision, reported.Status);
        Assert.True(reported.CiPassed);
        Assert.Single(reported.SafeFindings);
        Assert.Equal("성능", reported.SafeFindings[0].ImpactTag);
        Assert.Equal("캐시 누락 수정해줘", reported.RecommendedAction?.Prompt);

        var rc4 = await DelegationCliHandler.ExecuteAsync(
            ["done", "del_cli_1", "--label", "PR #55 완료", "--path", _delegationsFile],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify);
        Assert.Equal(0, rc4);
        Assert.Equal(DelegationStatus.Done, store.Load().Delegations.Single().Status);
        Assert.Equal(4, notified);
    }

    [Fact]
    public void HookPipeProcessor_HandlesRefreshDelegationsEvent()
    {
        var gitService = new FakeGitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(_repoDir));
        var processor = new AgentHookProcessor(state, new WorktreeContextService());

        var refreshed = false;
        processor.DelegationRefresher = () =>
        {
            refreshed = true;
            return new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle, Message: "delegations_refreshed");
        };

        var response = processor.Handle(new AgentHookEventRequest(AgentReviewRules.RefreshDelegationsEvent));
        Assert.True(response.Matched);
        Assert.True(refreshed);
    }

    [Fact]
    public void DelegationStore_CorruptJson_ThrowsAndProtectsExistingFileFromOverwrite()
    {
        const string corrupted = "{\"delegations\": [{\"delegationId\": \"keep-a\"}, {\"delegationId\": \"keep-b\"";
        File.WriteAllText(_delegationsFile, corrupted);
        using var store = new DelegationStore(_delegationsFile);

        Assert.Throws<JsonException>(() => store.Load());
        Assert.Throws<JsonException>(() => store.Upsert(new DelegationItem(
            "new-item", "New", "pylon", "claude", "s1", DelegationStatus.Running)));
        Assert.Throws<JsonException>(() => store.Mutate(b => b with { AssistantName = "overwrite" }));
        Assert.Throws<JsonException>(() => store.Remove("keep-a"));

        Assert.Equal(corrupted, File.ReadAllText(_delegationsFile));
    }

    [Fact]
    public async Task DelegationStore_ConcurrentMultiInstanceUpserts_PreserveAllChangesWithoutError()
    {
        using var storeA = new DelegationStore(_delegationsFile);
        using var storeB = new DelegationStore(_delegationsFile);

        const int countPerInstance = 15;
        var tasks = new List<Task>();
        for (var i = 0; i < countPerInstance; i++)
        {
            var idx = i;
            tasks.Add(Task.Run(() => storeA.Upsert(new DelegationItem(
                $"cli-{idx}", $"CLI {idx}", "pylon", "claude", $"s-a-{idx}", DelegationStatus.Running))));
            tasks.Add(Task.Run(() => storeB.Upsert(new DelegationItem(
                $"gui-{idx}", $"GUI {idx}", "pylon", "codex", $"s-b-{idx}", DelegationStatus.Running))));
        }

        await Task.WhenAll(tasks);

        var loaded = storeA.Load();
        Assert.Equal(countPerInstance * 2, loaded.Delegations.Count);
        for (var i = 0; i < countPerInstance; i++)
        {
            Assert.Contains(loaded.Delegations, d => d.DelegationId == $"cli-{i}");
            Assert.Contains(loaded.Delegations, d => d.DelegationId == $"gui-{i}");
        }
    }

    [Fact]
    public async Task DuplicateReuseSession_DeliversPromptOnlyOnce()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var term = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            var fakeSession = sessionFactory.CreatedSessions.Last();
            var deliveredChunks = new List<string>();
            fakeSession.OutputReceived += (_, chunk) => deliveredChunks.Add(chunk);

            store.Upsert(new DelegationItem(
                DelegationId: "del_dup_reuse",
                Title: "PR #43 리뷰",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: term.TabKey,
                Status: DelegationStatus.WaitingDecision,
                RecommendedAction: new DelegationRecommendedAction(
                    DelegationActionType.ReuseSession,
                    "수정 지시",
                    "한 번만 전달되어야 하는 프롬프트"),
                WorkingDirectory: _repoDir));

            var req = new TeamOfficeDecisionRequest("del_dup_reuse", DelegationActionType.ReuseSession);
            var results = await Task.WhenAll(
                shell.HandleTeamOfficeDecisionAsync(req),
                shell.HandleTeamOfficeDecisionAsync(req));

            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.Equal(1, results.Count(r => !r.Ok));

            var third = await shell.HandleTeamOfficeDecisionAsync(req);
            Assert.False(third.Ok);

            var promptMatches = deliveredChunks.Count(c => c.Contains("한 번만 전달되어야 하는 프롬프트", StringComparison.Ordinal));
            Assert.Equal(1, promptMatches);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task DuplicateHandoffAndCompletedReHandoff_RejectedWithoutExtraTabs()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var originTerm = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            store.Upsert(new DelegationItem(
                DelegationId: "del_dup_ho",
                Title: "PR #43 리뷰",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: originTerm.TabKey,
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: _repoDir));

            var sessionsBefore = sessionFactory.CreatedSessions.Count;
            var req = new TeamOfficeDecisionRequest("del_dup_ho", DelegationActionType.Handoff, "후속 수정", "antigravity");
            var results = await Task.WhenAll(
                shell.HandleTeamOfficeDecisionAsync(req),
                shell.HandleTeamOfficeDecisionAsync(req));

            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.Equal(1, results.Count(r => !r.Ok));
            Assert.Equal(sessionsBefore + 1, sessionFactory.CreatedSessions.Count);

            // Re-handoff on already completed item must also fail cleanly.
            var reHandoff = await shell.HandleTeamOfficeDecisionAsync(req);
            Assert.False(reHandoff.Ok);
            Assert.Equal(sessionsBefore + 1, sessionFactory.CreatedSessions.Count);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task ConsecutiveHandoffsWithinSameSecond_GenerateUniqueChildIds()
    {
        var (shell, _, _, store) = CreateShell();
        try
        {
            var originTerm = shell.Workspace.OpenOrFocusPowerShell(_repoDir, "pylon");
            store.Upsert(new DelegationItem(
                DelegationId: "del_same_sec",
                Title: "연속 핸드오프",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: originTerm.TabKey,
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: _repoDir));

            var first = await shell.HandleTeamOfficeDecisionAsync(
                new TeamOfficeDecisionRequest("del_same_sec", DelegationActionType.Handoff, "1차", "antigravity"));
            Assert.True(first.Ok);

            // Re-open the source item (e.g. second review cycle) within the same second and handoff again.
            store.Upsert(store.Load().Delegations.Single(d => d.DelegationId == "del_same_sec") with
            {
                Status = DelegationStatus.WaitingDecision
            });

            var second = await shell.HandleTeamOfficeDecisionAsync(
                new TeamOfficeDecisionRequest("del_same_sec", DelegationActionType.Handoff, "2차", "grok-build"));
            Assert.True(second.Ok);

            var children = store.Load().Delegations.Where(d => d.DelegationId != "del_same_sec").ToList();
            Assert.Equal(2, children.Count);
            Assert.NotEqual(children[0].DelegationId, children[1].DelegationId);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task HandoffWithMissingWorkingDirectoryAndUnknownRepo_FailsInsteadOfFallingBackToFirstProject()
    {
        var (shell, _, sessionFactory, store) = CreateShell();
        try
        {
            var missingDir = Path.Combine(_tempDir, "does-not-exist");
            store.Upsert(new DelegationItem(
                DelegationId: "del_missing_dir",
                Title: "없는 레포",
                Repo: "unknown-unrelated-repo",
                AgentType: "claude",
                SessionId: "missing-session",
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: missingDir));

            var sessionsBefore = sessionFactory.CreatedSessions.Count;
            var result = await shell.HandleTeamOfficeDecisionAsync(
                new TeamOfficeDecisionRequest("del_missing_dir", DelegationActionType.Handoff, "진행", "antigravity"));

            Assert.False(result.Ok);
            Assert.Equal(sessionsBefore, sessionFactory.CreatedSessions.Count);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public async Task DelegationCliHandler_LateProgressDoesNotOverwriteWaitingDecision()
    {
        Task Notify(CancellationToken _) => Task.CompletedTask;

        Assert.Equal(0, await DelegationCliHandler.ExecuteAsync(
            ["start", "--path", _delegationsFile, "--id", "del_late_1", "--title", "PR 리뷰"],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify));

        Assert.Equal(0, await DelegationCliHandler.ExecuteAsync(
            ["report", "del_late_1", "--path", _delegationsFile, "--summary", "검토 완료"],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify));

        using var err = new StringWriter();
        var lateRc = await DelegationCliHandler.ExecuteAsync(
            ["progress", "del_late_1", "45", "--bubble", "뒤늦은 진행률", "--path", _delegationsFile],
            stdout: new StringWriter(), stderr: err, notifyAppAsync: Notify);

        Assert.NotEqual(0, lateRc);
        Assert.Contains("waiting_decision", err.ToString(), StringComparison.OrdinalIgnoreCase);

        using var store = new DelegationStore(_delegationsFile);
        var item = store.Load().Delegations.Single(d => d.DelegationId == "del_late_1");
        Assert.Equal(DelegationStatus.WaitingDecision, item.Status);
        Assert.Equal(100, item.Progress);
        Assert.NotEqual("뒤늦은 진행률", item.SpeechBubble);
    }

    [Fact]
    public async Task DelegationCliHandler_RemoveMissingId_ReturnsNonZeroExitCode()
    {
        Task Notify(CancellationToken _) => Task.CompletedTask;
        using var err = new StringWriter();

        var rc = await DelegationCliHandler.ExecuteAsync(
            ["remove", "does_not_exist", "--path", _delegationsFile],
            stdout: new StringWriter(), stderr: err, notifyAppAsync: Notify);

        Assert.NotEqual(0, rc);
        Assert.Contains("does_not_exist", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DelegationCliHandler_SupportsStatePathIsolation()
    {
        var isolatedDir = Path.Combine(_tempDir, "iso-instance");
        var statePath = Path.Combine(isolatedDir, "state.json");
        var expectedDelegationsPath = Path.Combine(isolatedDir, "delegations.json");
        Task Notify(CancellationToken _) => Task.CompletedTask;

        var startRc = await DelegationCliHandler.ExecuteAsync(
            ["start", "--state-path", statePath, "--id", "del_iso_1", "--title", "격리 테스트"],
            stdout: new StringWriter(), stderr: new StringWriter(), notifyAppAsync: Notify);
        Assert.Equal(0, startRc);
        Assert.True(File.Exists(expectedDelegationsPath));

        using var listOut = new StringWriter();
        var listRc = await DelegationCliHandler.ExecuteAsync(
            ["list", $"--state-path={statePath}", "--json"],
            stdout: listOut, stderr: new StringWriter(), notifyAppAsync: Notify);
        Assert.Equal(0, listRc);
        Assert.Contains("del_iso_1", listOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TeamOfficeTabViewModel_EmitsFailureActionResult_WhenBridgeHandlerThrowsOrJsonIsMalformed()
    {
        var tab = new TeamOfficeTabViewModel(
            DelegationBoardState.Empty(),
            isDemoMode: false,
            onDecisionAsync: _ => throw new InvalidOperationException("simulated decision failure"),
            onJumpToSessionAsync: (_, _) => throw new InvalidOperationException("simulated jump failure"),
            onToggleDemoMode: _ => { },
            onRefreshRequested: () => { });

        var outbound = new List<string>();
        tab.WebMessageOutbound += (_, json) => outbound.Add(json);

        await tab.HandleWebMessageAsync(JsonSerializer.Serialize(new
        {
            type = "decision",
            delegationId = "del_err_1",
            action = "reuse_session"
        }));

        await tab.HandleWebMessageAsync("{malformed-json");

        Assert.Equal(2, outbound.Count);
        Assert.Contains("\"ok\":false", outbound[0], StringComparison.Ordinal);
        Assert.Contains("simulated decision failure", outbound[0], StringComparison.Ordinal);
        Assert.Contains("del_err_1", outbound[0], StringComparison.Ordinal);

        Assert.Contains("\"ok\":false", outbound[1], StringComparison.Ordinal);
        Assert.Contains("\"type\":\"actionResult\"", outbound[1], StringComparison.Ordinal);
    }

    [Fact]
    public void TeamOfficeTabViewModel_OnClosed_RaisesClosedEventOnce()
    {
        var tab = new TeamOfficeTabViewModel(
            DelegationBoardState.Empty(),
            isDemoMode: false,
            onDecisionAsync: _ => Task.FromResult(new TeamOfficeActionResult(true, string.Empty, "complete", "ok")),
            onJumpToSessionAsync: (_, _) => Task.FromResult(new TeamOfficeActionResult(true, string.Empty, "jumpToSession", "ok")),
            onToggleDemoMode: _ => { },
            onRefreshRequested: () => { });

        var closedCount = 0;
        tab.Closed += (_, _) => closedCount++;

        Assert.False(tab.IsClosed);
        tab.OnClosed();
        tab.OnClosed();

        Assert.True(tab.IsClosed);
        Assert.Equal(1, closedCount);
    }

    [Fact]
    public void TeamOfficeCard_CanBeClosedViaCardHeaderCommand_AndReopened()
    {
        var (shell, _, _, store) = CreateShell();
        try
        {
            shell.OpenTeamOffice();
            var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(card.Document);

            Assert.True(card.IsTeamOfficeDocument);
            Assert.Equal("팀 오피스", card.DocumentTitle);
            Assert.Contains(card, shell.Workspace.Tabs);

            var closedRaised = 0;
            officeTab.Closed += (_, _) => closedRaised++;

            card.CloseCurrentPaneCommand.Execute(null);

            Assert.True(officeTab.IsClosed);
            Assert.Equal(1, closedRaised);
            Assert.DoesNotContain(card, shell.Workspace.Tabs);
            Assert.Null(shell.Workspace.ActiveTab);

            shell.OpenTeamOffice();
            var reopenedCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var reopenedOffice = Assert.IsType<TeamOfficeTabViewModel>(reopenedCard.Document);
            Assert.NotSame(card, reopenedCard);
            Assert.False(reopenedOffice.IsClosed);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }

    [Fact]
    public void OpenTeamOffice_MovesCardToActiveWorkspaceArea_AndRefreshesWrappedBoard()
    {
        var (shell, _, _, store) = CreateShell();
        try
        {
            shell.Workspace.SwitchProjectScope("proj-a");
            shell.OpenTeamOffice();
            var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(card.Document);
            Assert.Equal("proj-a", card.ProjectId);

            shell.Workspace.SwitchProjectScope("proj-b");
            Assert.Null(shell.Workspace.ActiveTileRoot);

            store.Upsert(new DelegationItem(
                DelegationId: "del_move_01",
                Title: "영역 이동 테스트",
                Repo: "pylon",
                AgentType: "claude",
                SessionId: "sess-1",
                Status: DelegationStatus.WaitingDecision,
                WorkingDirectory: _repoDir));

            shell.OpenTeamOffice();
            Assert.Same(card, shell.Workspace.ActiveTab);
            Assert.Equal("proj-b", card.ProjectId);
            Assert.NotNull(shell.Workspace.ActiveTileRoot);
            Assert.Equal(1, officeTab.WaitingCount);
        }
        finally
        {
            shell.Shutdown();
            store.Dispose();
        }
    }
}
