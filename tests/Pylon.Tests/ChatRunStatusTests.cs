using System.Diagnostics;
using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

/// <summary>
/// Chat 모드(Claude · Antigravity · Grok)와 터미널 모드가 같은 <see cref="AgentRunRules"/> 입구로
/// 사이드바 점과 입력 대기 큐 상태를 바꾸는지 검증한다.
/// </summary>
[Collection("ChatStore")]
public sealed class ChatRunStatusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-chat-run-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ChatRunStatusTests()
    {
        Directory.CreateDirectory(_root);
        _previousDefault = ClaudeChatStore.Default;
        ClaudeChatStore.Default = new ClaudeChatStore(Path.Combine(_root, "chats"));
    }

    public void Dispose()
    {
        ClaudeChatStore.Default = _previousDefault;
        try { Directory.Delete(_root, recursive: true); } catch { /* 임시 폴더 */ }
    }

    private static WorktreeModel CreateWorktree() => new(
        "wt-1", "proj-1", "work-1", "feature/chat", "feature/chat", @"C:\work\demo", "", "", WorkStatus.Planned, 0, 0, false);

    private sealed class FakeChatSession : IAgentChatSession
    {
        public event Action<JsonObject>? UiEvent;
        public string? LastRespondedRequestId { get; private set; }

        public AgentType Agent => AgentType.Claude;
        public string WorkingDirectory => @"C:\work\demo";
        public string? SessionId { get; private set; }
        public string? PermissionMode { get; private set; }
        public string? Model { get; private set; }

        public void Emit(JsonObject evt) => UiEvent?.Invoke(evt);

        public void Restore(string? sessionId, string? permissionMode, string? model)
        {
            SessionId = sessionId;
            PermissionMode = permissionMode;
            Model = model;
        }

        public void SendUserMessage(string text) { }
        public void RespondPermission(string requestId, bool allow, bool remember, string? message = null) => LastRespondedRequestId = requestId;
        public void Interrupt() { }
        public void SetPermissionMode(string? mode) => PermissionMode = mode;
        public Task<string?> SetModelAsync(string? model) { Model = model; return Task.FromResult(model); }
        public void StartNewConversation() => SessionId = null;
        public void ResumeFrom(string sessionId) => SessionId = sessionId;
        public Task<JsonObject> LoadCatalogAsync() => Task.FromResult(new JsonObject { ["type"] = "slashCatalog" });
        public Task<JsonObject> LoadMcpStatusAsync() => Task.FromResult(new JsonObject { ["type"] = "mcpStatus" });
        public Task<JsonObject> LoadSessionInfoAsync() => Task.FromResult(new JsonObject { ["type"] = "sessionInfo" });
        public Task ReconnectMcpAsync(string server) => Task.CompletedTask;
        public Task SetMcpEnabledAsync(string server, bool enabled) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Theory]
    [InlineData(AgentType.Claude)]
    [InlineData(AgentType.Agy)]
    [InlineData(AgentType.Grok)]
    public void Chat_turn_lifecycle_updates_worktree_status_dot_for_all_chat_agents(AgentType agent)
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel($"agentchat:{agent}:1", "Chat", @"C:\work\demo", agent: agent)
        {
            SessionFactory = (_, _) => fake
        };

        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm.SendUserMessage("테스트 실행해줘");
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Running, wt.StatusColorKey);
        Assert.Equal(agent, wt.RunAgentType);

        fake.Emit(new JsonObject { ["type"] = "session", ["sessionId"] = "sess-1" });
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);
        Assert.Equal(AgentStatusKeys.Review, wt.StatusColorKey);
        Assert.Equal("sess-1", wt.RunSessionId);
    }

    [Fact]
    public void Claude_chat_permission_request_marks_waiting_blocked_and_resumes_on_response()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:claude:perm", "Chat", @"C:\work\demo", agent: AgentType.Claude)
        {
            SessionFactory = (_, _) => fake
        };

        var events = new List<AgentHookFacts>();
        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) =>
        {
            events.Add(facts);
            wt = AgentRunRules.Apply(wt, facts);
        };

        vm.SendUserMessage("파일 수정해줘");
        Assert.Equal(AgentStatusKeys.Running, wt.StatusColorKey);

        fake.Emit(new JsonObject
        {
            ["type"] = "permission",
            ["requestId"] = "req-1",
            ["tool"] = "Bash",
            ["description"] = "dotnet test"
        });
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Waiting, wt.StatusColorKey);
        Assert.Equal(AgentRunRules.BlockedEvent, events[^1].Event);

        vm.RespondPermission("req-1", allow: true, remember: false);
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Running, wt.StatusColorKey);
        Assert.Equal(AgentRunRules.ToolResumeEvent, events[^1].Event);

        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Review, wt.StatusColorKey);
    }

    [Fact]
    public void Permission_response_is_recorded_in_log_so_replay_restores_decided_state()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:claude:perm-replay", "Chat", @"C:\work\demo", agent: AgentType.Claude)
        {
            SessionFactory = (_, _) => fake
        };

        var live = new List<string>();
        vm.AttachView(live.Add);

        vm.SendUserMessage("테스트 실행해줘");
        fake.Emit(new JsonObject
        {
            ["type"] = "permission",
            ["requestId"] = "req-42",
            ["tool"] = "Bash",
            ["description"] = "dotnet test"
        });

        vm.RespondPermission("req-42", allow: true, remember: true);

        Assert.Contains(live, m => m.Contains("\"type\":\"permissionDecided\"", StringComparison.Ordinal) &&
                                   m.Contains("\"requestId\":\"req-42\"", StringComparison.Ordinal));

        var replayed = vm.AttachView(_ => { })
            .Select(json => JsonNode.Parse(json)!.AsObject())
            .ToList();

        var decided = Assert.Single(replayed, e => e["type"]?.GetValue<string>() == "permissionDecided");
        Assert.Equal("req-42", decided["requestId"]?.GetValue<string>());
        Assert.True(decided["allow"]?.GetValue<bool>());
        Assert.True(decided["remember"]?.GetValue<bool>());
    }

    [Fact]
    public void Grok_post_turn_processEnd_does_not_clear_completed_review_dot()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:grok:1", "Chat", @"C:\work\demo", agent: AgentType.Grok)
        {
            SessionFactory = (_, _) => fake
        };

        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm.SendUserMessage("안녕");
        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);

        // GrokChatSession 은 정상 턴 종료 직후 processEnd 를 낸다. 이미 끝난 턴의 검토 요청을 지우면 안 된다.
        fake.Emit(new JsonObject { ["type"] = "processEnd" });
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);
        Assert.Equal(AgentStatusKeys.Review, wt.StatusColorKey);
    }

    [Fact]
    public void Queued_turn_stays_running_across_turnEnd_and_grok_turnExit_processEnd()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:grok:queued", "Chat", @"C:\work\demo", agent: AgentType.Grok)
        {
            SessionFactory = (_, _) => fake
        };

        var statuses = new List<WorktreeRunStatus>();
        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) =>
        {
            wt = AgentRunRules.Apply(wt, facts);
            statuses.Add(wt.RunStatus);
        };

        vm.SendUserMessage("1번");
        vm.SendUserMessage("2번");
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        // 1번 턴이 끝나자마자 2번 턴이 이어지므로 중간에 Completed 가 깜빡이지 않는다.
        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.True(vm.IsTurnRunning);
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
        Assert.DoesNotContain(WorktreeRunStatus.Completed, statuses);

        // 직후 1번 프로세스가 정상 종료(reason: turnExit)해도 이미 시작된 2번 턴 상태를 끄면 안 된다.
        fake.Emit(new JsonObject { ["type"] = "processEnd", ["reason"] = "turnExit" });
        Assert.True(vm.IsTurnRunning);
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.False(vm.IsTurnRunning);
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);
    }

    [Fact]
    public void ProcessEnd_while_turn_running_clears_busy_indicator_and_ends_run()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:claude:stop", "Chat", @"C:\work\demo", agent: AgentType.Claude)
        {
            SessionFactory = (_, _) => fake
        };

        var sinkMessages = new List<string>();
        vm.AttachView(msg => sinkMessages.Add(msg));

        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm.SendUserMessage("작업 시작");
        Assert.True(vm.IsTurnRunning);
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        fake.Emit(new JsonObject { ["type"] = "processEnd" });

        Assert.False(vm.IsTurnRunning);
        Assert.Contains(sinkMessages, m => m.Contains("\"type\":\"busy\"", StringComparison.Ordinal) && m.Contains("\"value\":false", StringComparison.Ordinal));
        Assert.Equal(WorktreeRunStatus.Idle, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Idle, wt.StatusColorKey);
    }

    [Fact]
    public void Chat_error_and_turnEnd_error_mark_worktree_failed()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:agy:err", "Chat", @"C:\work\demo", agent: AgentType.Agy)
        {
            SessionFactory = (_, _) => fake
        };

        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm.SendUserMessage("실패 테스트");
        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = true });

        Assert.Equal(WorktreeRunStatus.Failed, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Failed, wt.StatusColorKey);
    }

    [Fact]
    public void Split_chat_panes_in_same_folder_do_not_overwrite_each_other()
    {
        var fake1 = new FakeChatSession();
        var fake2 = new FakeChatSession();
        var vm1 = new AgentChatTabViewModel("agentchat:demo", "Chat 1", @"C:\work\demo", agent: AgentType.Claude)
        {
            SessionFactory = (_, _) => fake1
        };
        var vm2 = new AgentChatTabViewModel("agentchat:demo:split-2", "Chat 2", @"C:\work\demo", conversationId: "split-2", agent: AgentType.Grok)
        {
            SessionFactory = (_, _) => fake2
        };

        var wt = CreateWorktree();
        vm1.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);
        vm2.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm1.SendUserMessage("1번 작업");
        vm2.SendUserMessage("2번 작업");
        Assert.Equal(AgentStatusKeys.Running, wt.StatusColorKey);

        // 1번이 권한 대기에 들어가면 폴더 전체가 대기(더 급한 상태)로 표시된다.
        fake1.Emit(new JsonObject { ["type"] = "permission", ["requestId"] = "r1", ["tool"] = "Edit" });
        Assert.Equal(AgentStatusKeys.Waiting, wt.StatusColorKey);

        // 2번이 끝나도 1번이 여전히 권한 대기 중이므로 대기 표시를 유지한다.
        fake2.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(AgentStatusKeys.Waiting, wt.StatusColorKey);

        // 1번이 승인을 받아 다시 작업 중이 되면 진행 중으로 바뀐다.
        vm1.RespondPermission("r1", allow: true, remember: false);
        Assert.Equal(AgentStatusKeys.Running, wt.StatusColorKey);

        // 1번도 끝나면 검토 요청(파랑)이 된다.
        fake1.Emit(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        Assert.Equal(AgentStatusKeys.Review, wt.StatusColorKey);
    }

    [Fact]
    public void StripPylonHookEnvironment_removes_inherited_terminal_hook_vars()
    {
        var psi = new ProcessStartInfo { FileName = "cmd.exe" };
        psi.Environment["PYLON_SESSION"] = "1";
        psi.Environment["PYLON_WORKTREE_ID"] = "wt-1";
        psi.Environment["PYLON_PROJECT_ID"] = "proj-1";
        psi.Environment["PYLON_PIPE_NAME"] = "pylon-hooks";
        psi.Environment["PYLON_API_URL"] = "http://127.0.0.1:9999";
        psi.Environment["PYLON_API_TOKEN"] = "secret";
        psi.Environment["PYLON_TERMINAL_KEY"] = "term-1";
        psi.Environment["KEEP_ME"] = "yes";

        ChatRunStateTranslator.StripPylonHookEnvironment(psi);

        Assert.False(psi.Environment.ContainsKey("PYLON_SESSION"));
        Assert.False(psi.Environment.ContainsKey("PYLON_WORKTREE_ID"));
        Assert.False(psi.Environment.ContainsKey("PYLON_PROJECT_ID"));
        Assert.False(psi.Environment.ContainsKey("PYLON_PIPE_NAME"));
        Assert.False(psi.Environment.ContainsKey("PYLON_API_URL"));
        Assert.False(psi.Environment.ContainsKey("PYLON_API_TOKEN"));
        Assert.False(psi.Environment.ContainsKey("PYLON_TERMINAL_KEY"));
        Assert.Equal("yes", psi.Environment["KEEP_ME"]);
    }

    [Fact]
    public void AgentRunRules_parses_grok_agent_name()
    {
        Assert.Equal(AgentType.Grok, AgentRunRules.ParseAgent("grok"));
        Assert.Equal(AgentType.Grok, AgentRunRules.ParseAgent("grok-build"));
    }

    [Theory]
    [InlineData(AgentType.Claude, AgentRunMode.Terminal, AgentStatusSignal.PermissionWaiting, true)]
    [InlineData(AgentType.Claude, AgentRunMode.Chat, AgentStatusSignal.PermissionWaiting, true)]
    [InlineData(AgentType.Agy, AgentRunMode.Terminal, AgentStatusSignal.PermissionWaiting, false)]
    [InlineData(AgentType.Agy, AgentRunMode.Terminal, AgentStatusSignal.Failed, true)]
    [InlineData(AgentType.Agy, AgentRunMode.Chat, AgentStatusSignal.Running, true)]
    [InlineData(AgentType.Agy, AgentRunMode.Chat, AgentStatusSignal.PermissionWaiting, true)]
    [InlineData(AgentType.Grok, AgentRunMode.Terminal, AgentStatusSignal.Running, true)]
    [InlineData(AgentType.Grok, AgentRunMode.Terminal, AgentStatusSignal.PermissionWaiting, true)]
    [InlineData(AgentType.Grok, AgentRunMode.Terminal, AgentStatusSignal.Failed, true)]
    [InlineData(AgentType.Grok, AgentRunMode.Chat, AgentStatusSignal.Running, true)]
    [InlineData(AgentType.Grok, AgentRunMode.Chat, AgentStatusSignal.Completed, true)]
    [InlineData(AgentType.Codex, AgentRunMode.Terminal, AgentStatusSignal.Completed, true)]
    [InlineData(AgentType.Codex, AgentRunMode.Chat, AgentStatusSignal.Completed, false)]
    public void Status_capabilities_table_matches_agent_and_mode_support(
        AgentType agent,
        AgentRunMode mode,
        AgentStatusSignal signal,
        bool expected)
    {
        Assert.Equal(expected, AgentStatusCapabilities.Supports(agent, mode, signal));
        Assert.Equal(
            expected ? "지원" : AgentStatusCapabilities.UnknownLabel,
            AgentStatusCapabilities.DescribeSupport(agent, mode, signal));
    }

    [Fact]
    public void Cancelled_event_clears_running_and_waiting_without_reopening_completed()
    {
        Assert.Equal(WorktreeRunStatus.Idle, AgentRunRules.NextStatus(AgentRunRules.CancelledEvent, WorktreeRunStatus.Running));
        Assert.Equal(WorktreeRunStatus.Idle, AgentRunRules.NextStatus(AgentRunRules.CancelledEvent, WorktreeRunStatus.Waiting));
        Assert.Null(AgentRunRules.NextStatus(AgentRunRules.CancelledEvent, WorktreeRunStatus.Completed));
        Assert.Null(AgentRunRules.NextStatus(AgentRunRules.CancelledEvent, WorktreeRunStatus.Idle));
    }

    [Fact]
    public void Agy_chat_permission_request_and_interrupted_turn_update_worktree_status()
    {
        var fake = new FakeChatSession();
        var vm = new AgentChatTabViewModel("agentchat:agy:perm", "Chat", @"C:\work\demo", agent: AgentType.Agy)
        {
            SessionFactory = (_, _) => fake
        };

        var wt = CreateWorktree();
        vm.RunEvent += (_, facts) => wt = AgentRunRules.Apply(wt, facts);

        vm.SendUserMessage("저장소 fetch 해줘");
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        fake.Emit(new JsonObject
        {
            ["type"] = "permission",
            ["requestId"] = "acp-req-1",
            ["tool"] = "run_command",
            ["description"] = "git fetch origin"
        });
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);
        Assert.Equal(AgentStatusKeys.Waiting, wt.StatusColorKey);

        vm.RespondPermission("acp-req-1", allow: true, remember: false);
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        fake.Emit(new JsonObject { ["type"] = "turnEnd", ["subtype"] = "interrupted", ["isError"] = false, ["numTurns"] = 0 });
        Assert.Equal(WorktreeRunStatus.Idle, wt.RunStatus);
        Assert.False(wt.RunNeedsReview);
    }
}
