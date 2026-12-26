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
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(shell.Workspace.ActiveTab);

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
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(shell.Workspace.ActiveTab);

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
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(shell.Workspace.ActiveTab);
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
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Same(officeTab, shell.Workspace.ActiveTab);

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
            var officeTab = Assert.IsType<TeamOfficeTabViewModel>(shell.Workspace.ActiveTab);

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
}
