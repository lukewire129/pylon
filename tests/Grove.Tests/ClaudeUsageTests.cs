using System.Text.Json.Nodes;
using Grove.Core.Core.Chat;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;

namespace Grove.Tests;

/// <summary>대화 사용량(비용) 집계와, 대화 카드가 포커스일 때만 보이는 인스펙터 "사용량" 탭.</summary>
[Collection("ChatStore")]   // 정적 ClaudeChatStore.Default 를 바꿔 끼우므로 같은 컬렉션에서 순서대로 실행한다
public sealed class ClaudeUsageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grove-usage-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ClaudeUsageTests()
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

    /// <summary>`claude` 의 result 는 모델별 사용량을 "프로세스 시작 후 누적"으로 준다.</summary>
    private static JsonObject Turn(double cumulativeCost, long cumulativeIn = 0, long cumulativeOut = 0, long cumulativeCache = 0,
        long durationMs = 2000, int numTurns = 1, string model = "claude-sonnet-5-5") => new()
    {
        ["type"] = "turnEnd",
        ["durationMs"] = durationMs,
        ["numTurns"] = numTurns,
        ["costUsd"] = cumulativeCost,
        ["models"] = new JsonArray
        {
            new JsonObject
            {
                ["model"] = model,
                ["costUsd"] = cumulativeCost,
                ["inputTokens"] = cumulativeIn,
                ["outputTokens"] = cumulativeOut,
                ["cacheReadTokens"] = cumulativeCache,
                ["cacheCreationTokens"] = 0L
            }
        }
    };

    private static JsonObject Marker(string type) => new() { ["type"] = type };

    // ---------- 변환기: result 에 모델별 사용량이 실린다 ----------

    [Fact]
    public void Result_carries_the_per_model_cumulative_usage()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"result","subtype":"success","is_error":false,"duration_ms":1800,"num_turns":1,"total_cost_usd":0.0071,"modelUsage":{"claude-sonnet-5-5":{"inputTokens":4,"outputTokens":6,"cacheReadInputTokens":70769,"cacheCreationInputTokens":0,"costUSD":0.0071}}}""");

        var model = Assert.Single(Assert.Single(evts)["models"]!.AsArray())!;
        Assert.Equal("claude-sonnet-5-5", model["model"]!.GetValue<string>());
        Assert.Equal(70769, model["cacheReadTokens"]!.GetValue<long>());
        Assert.Equal(0.0071, model["costUsd"]!.GetValue<double>(), 6);
    }

    // ---------- 집계 ----------

    [Fact]
    public void Each_turn_is_the_difference_from_the_previous_cumulative_value()
    {
        var tracker = new ClaudeUsageTracker();

        tracker.Add(Turn(0.0034, 2, 3, 33729));
        tracker.Add(Turn(0.0071, 4, 6, 70769));
        var snap = tracker.Snapshot();

        Assert.Equal(0.0071, snap.TotalCostUsd, 6);
        Assert.Equal(2, snap.Turns);
        Assert.Equal(6, snap.OutputTokens);
        Assert.Equal(70769, snap.CacheReadTokens);
        // 최근 응답이 먼저. 두 번째 턴의 증가분만 담긴다.
        Assert.Equal(0.0037, snap.RecentTurns[0].CostUsd, 6);
        Assert.Equal(0.0034, snap.RecentTurns[1].CostUsd, 6);
        Assert.Equal(4000, snap.TotalDurationMs);
    }

    [Fact]
    public void A_new_process_starts_counting_from_zero_even_if_it_ends_up_higher_than_before()
    {
        var tracker = new ClaudeUsageTracker();
        tracker.Add(Turn(0.0071));

        tracker.Add(Marker("processEnd"));
        tracker.Add(Turn(0.0100));   // 새 프로세스의 첫 턴: 누적이 이전보다 크지만 전부 새 비용이다

        Assert.Equal(0.0171, tracker.Snapshot().TotalCostUsd, 6);
    }

    [Fact]
    public void A_cumulative_value_that_drops_is_treated_as_a_new_process()
    {
        var tracker = new ClaudeUsageTracker();
        tracker.Add(Turn(0.0500));

        tracker.Add(Turn(0.0200));

        Assert.Equal(0.0700, tracker.Snapshot().TotalCostUsd, 6);
    }

    [Fact]
    public void An_empty_result_after_background_work_is_not_counted_as_a_turn()
    {
        var tracker = new ClaudeUsageTracker();
        tracker.Add(Turn(0.0071));

        tracker.Add(Turn(0.0071, numTurns: 0, durationMs: 0));   // 같은 누적, 턴 0

        var snap = tracker.Snapshot();
        Assert.Equal(1, snap.Turns);
        Assert.Equal(0.0071, snap.TotalCostUsd, 6);
    }

    [Fact]
    public void Old_log_entries_with_only_a_total_cost_still_add_up()
    {
        var tracker = new ClaudeUsageTracker();

        tracker.Add(new JsonObject { ["type"] = "turnEnd", ["costUsd"] = 0.05, ["durationMs"] = 1000, ["numTurns"] = 1 });
        tracker.Add(new JsonObject { ["type"] = "turnEnd", ["costUsd"] = 0.08, ["durationMs"] = 1000, ["numTurns"] = 1 });

        Assert.Equal(0.08, tracker.Snapshot().TotalCostUsd, 6);
    }

    [Fact]
    public void Costs_are_split_per_model()
    {
        var tracker = new ClaudeUsageTracker();
        tracker.Add(Turn(0.01, model: "opus"));
        tracker.Add(Turn(0.01, model: "opus"));
        var withHaiku = Turn(0.03, model: "opus");
        withHaiku["models"]!.AsArray().Add(new JsonObject { ["model"] = "haiku", ["costUsd"] = 0.002 });
        tracker.Add(withHaiku);

        var models = tracker.Snapshot().Models;

        Assert.Equal("opus", models[0].Model);
        Assert.Equal(0.03, models[0].CostUsd, 6);
        Assert.Equal(0.002, models[1].CostUsd, 6);
    }

    // ---------- 화면 문구 ----------

    [Theory]
    [InlineData(0.0, "$0.0000")]
    [InlineData(0.0071, "$0.0071")]
    [InlineData(1.239, "$1.24")]
    public void Cost_text(double usd, string expected) =>
        Assert.Equal(expected, ChatUsagePanelViewModel.FormatCost(usd));

    [Theory]
    [InlineData(950, "950")]
    [InlineData(1234, "1.2k")]
    [InlineData(70769, "70.8k")]
    [InlineData(2_500_000, "2.5M")]
    public void Token_text(long n, string expected) =>
        Assert.Equal(expected, ChatUsagePanelViewModel.FormatTokens(n));

    [Theory]
    [InlineData(2878, "2.9초")]
    [InlineData(72_000, "1분 12초")]
    public void Duration_text(long ms, string expected) =>
        Assert.Equal(expected, ChatUsagePanelViewModel.FormatDuration(ms));

    // ---------- 뷰모델: 저장된 기록에서 복원 / 실시간 갱신 ----------

    [Fact]
    public void A_restored_chat_rebuilds_its_usage_from_the_saved_log_without_inheriting_the_dead_process()
    {
        var dir = Path.Combine(_root, "work");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot("s", null, [Turn(0.0071), Turn(0.0100, 0, 0, 0, 1000)]));

        var chat = new AgentChatTabViewModel(AgentChatTabViewModel.KeyFor(dir), "t", dir);

        // 저장 당시 프로세스는 이미 없으므로, 다음 턴은 0부터 시작한다.
        Assert.Equal(0.0100, chat.Usage.TotalCostUsd, 6);
        Assert.Equal(2, chat.Usage.Turns);
    }

    [Fact]
    public void The_panel_follows_the_chat_it_is_attached_to()
    {
        var dir = Path.Combine(_root, "work2");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot("s", null, [Turn(0.0200)]));
        var chat = new AgentChatTabViewModel(AgentChatTabViewModel.KeyFor(dir), "work2 · Claude", dir);
        var panel = new ChatUsagePanelViewModel();

        panel.Attach(chat);

        Assert.True(panel.HasChat);
        Assert.True(panel.HasData);
        Assert.Equal("$0.0200", panel.TotalCost);
        Assert.Equal("work2 · Claude", panel.ChatTitle);

        panel.Attach(null);
        Assert.False(panel.HasChat);
        Assert.Equal("$0.0000", panel.TotalCost);
    }

    [Fact]
    public void Starting_a_new_conversation_resets_the_usage()
    {
        var dir = Path.Combine(_root, "work3");
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot("s", null, [Turn(0.0200)]));
        var chat = new AgentChatTabViewModel(AgentChatTabViewModel.KeyFor(dir), "t", dir);
        var notified = 0;
        chat.UsageChanged += (_, _) => notified++;

        chat.NewConversation();

        Assert.Equal(0, chat.Usage.Turns);
        Assert.True(notified > 0);
    }

    // ---------- 인스펙터: 대화 카드가 포커스일 때만 "사용량" 탭 ----------

    private static (MainShellViewModel Shell, FakePowerShellSessionFactory Sessions) CreateShell()
    {
        var git = new GitService();
        var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var sessions = new FakePowerShellSessionFactory();
        var apiInfo = new FakeLocalApiInfo();
        var dispatcher = new ImmediateUiDispatcher();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), apiInfo);
        var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
        return (new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector), sessions);
    }

    [Fact]
    public void The_usage_tab_exists_only_while_a_chat_card_is_focused()
    {
        var (shell, _) = CreateShell();
        var inspector = shell.Inspector;
        Assert.False(inspector.IsChatFocused);

        var dir = Path.Combine(_root, "proj");
        shell.Workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");
        Assert.True(inspector.IsChatFocused);
        Assert.True(inspector.ShowTabSwitcher);      // 프로젝트 범위에서도 탭 줄이 나타난다

        shell.Workspace.OpenOrFocusPowerShell(Path.Combine(_root, "other"), "other");
        Assert.False(inspector.IsChatFocused);
    }

    [Fact]
    public void Picking_the_usage_tab_replaces_files_and_git_and_going_back_restores_them()
    {
        var (shell, _) = CreateShell();
        var inspector = shell.Inspector;
        inspector.IsAllScope = false;
        shell.Workspace.OpenOrFocusAgentChat(Path.Combine(_root, "proj"), "proj · Claude", "p1", "proj");
        Assert.True(inspector.ShowFilesAndGit);
        Assert.False(inspector.ShowChatUsage);

        inspector.SelectUsageTabCommand.Execute(null);

        Assert.True(inspector.ShowChatUsage);
        Assert.True(inspector.IsUsageTabSelected);
        Assert.False(inspector.ShowFilesAndGit);
        Assert.False(inspector.IsFilesTabSelected);

        inspector.SelectFilesAndGitTabCommand.Execute(null);

        Assert.False(inspector.ShowChatUsage);
        Assert.True(inspector.ShowFilesAndGit);
    }

    [Fact]
    public void Leaving_the_chat_forgets_that_the_usage_tab_was_picked()
    {
        var (shell, _) = CreateShell();
        var inspector = shell.Inspector;
        inspector.IsAllScope = false;
        shell.Workspace.OpenOrFocusAgentChat(Path.Combine(_root, "proj"), "proj · Claude", "p1", "proj");
        inspector.SelectUsageTabCommand.Execute(null);

        shell.Workspace.OpenOrFocusPowerShell(Path.Combine(_root, "other"), "other");
        shell.Workspace.OpenOrFocusAgentChat(Path.Combine(_root, "proj"), "proj · Claude", "p1", "proj");

        Assert.True(inspector.IsChatFocused);
        Assert.False(inspector.ShowChatUsage);   // 다시 대화로 돌아오면 기본 탭부터
    }
}

/// <summary>슬래시 메뉴(명령/스킬), 모델 선택, MCP 패널에 쓰는 응답 변환.</summary>
[Collection("ChatStore")]
public sealed class ClaudeSlashCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grove-slash-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ClaudeSlashCatalogTests()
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

    // `claude` 의 initialize 응답 모양 (실제 응답에서 옮겼다)
    private const string InitializeResponse = """
    {
      "commands": [
        {"name":"compact","description":"Clear conversation history but keep a summary","argumentHint":"<instructions>","descriptionEnding":""},
        {"name":"context","description":"Show current context usage","argumentHint":"","descriptionEnding":""},
        {"name":"peek","description":"코드를 고치지 않고 설명하는 스킬 (user)","argumentHint":"","descriptionEnding":" (user)"},
        {"name":"model","description":"Set the model","argumentHint":"[model]","descriptionEnding":""},
        {"name":"mcp","description":"Manage MCP servers","argumentHint":"","descriptionEnding":""},
        {"name":"clear","description":"Clear history","argumentHint":"","descriptionEnding":""},
        {"name":"__remote-workflow","description":"internal","argumentHint":"","descriptionEnding":""}
      ],
      "models": [
        {"value":"default","displayName":"Default (recommended)","description":"Use the default model","resolvedModel":"claude-sonnet-5-5"},
        {"value":"opus","displayName":"Opus 5.5","description":"Most capable"},
        {"value":"claude-haiku-4-5-20251001","displayName":"Haiku 4.5","description":"old","overflow":true}
      ]
    }
    """;

    [Fact]
    public void Slash_catalog_hides_what_the_chat_screen_replaces_and_splits_commands_from_skills()
    {
        var evt = ClaudeSlashCatalog.ToUiEvent(JsonNode.Parse(InitializeResponse));

        var commands = evt["commands"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["compact", "context", "peek"], commands);   // model/mcp/clear 는 자체 화면이 대신하고 __ 로 시작하는 것은 내부용

        var peek = evt["commands"]!.AsArray()[2]!;
        Assert.Equal("skill", peek["kind"]!.GetValue<string>());
        Assert.Equal("user", peek["source"]!.GetValue<string>());
        Assert.Equal("코드를 고치지 않고 설명하는 스킬", peek["description"]!.GetValue<string>());   // 설명 끝의 출처 표기는 뗀다

        var compact = evt["commands"]!.AsArray()[0]!;
        Assert.Equal("command", compact["kind"]!.GetValue<string>());
        Assert.Equal("<instructions>", compact["hint"]!.GetValue<string>());
    }

    [Fact]
    public void Model_list_skips_overflow_models_and_keeps_the_resolved_name()
    {
        var models = ClaudeSlashCatalog.ToUiEvent(JsonNode.Parse(InitializeResponse))["models"]!.AsArray();

        Assert.Equal(["default", "opus"], models.Select(m => m!["value"]!.GetValue<string>()).ToArray());
        Assert.Equal("Opus 5.5", models[1]!["name"]!.GetValue<string>());
        Assert.Equal("claude-sonnet-5-5", models[0]!["resolved"]!.GetValue<string>());
    }

    [Fact]
    public void Catalog_tolerates_a_missing_or_empty_response()
    {
        Assert.Empty(ClaudeSlashCatalog.ToUiEvent(null)["commands"]!.AsArray());
        Assert.Empty(ClaudeSlashCatalog.McpToUiEvent(JsonNode.Parse("{}"))["servers"]!.AsArray());
    }

    [Fact]
    public void Mcp_status_lists_servers_with_their_tools_and_failures()
    {
        var evt = ClaudeSlashCatalog.McpToUiEvent(JsonNode.Parse("""
        {"mcpServers":[
          {"name":"playwright","status":"connected","scope":"user","tools":[{"name":"browser_click","description":"Click"}]},
          {"name":"linear","status":"failed","error":"connection refused"}
        ]}
        """));

        var servers = evt["servers"]!.AsArray();
        Assert.Equal("playwright", servers[0]!["name"]!.GetValue<string>());
        Assert.Equal("browser_click", servers[0]!["tools"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("failed", servers[1]!["status"]!.GetValue<string>());
        Assert.Equal("connection refused", servers[1]!["error"]!.GetValue<string>());
        Assert.Empty(servers[1]!["tools"]!.AsArray());
    }

    [Fact]
    public void Chosen_model_becomes_a_launch_flag()
    {
        Assert.DoesNotContain("--model", ClaudeChatSession.BuildArguments(null, null, null));

        var args = ClaudeChatSession.BuildArguments("abc", "plan", "opus");
        Assert.Equal("opus", args[args.ToList().IndexOf("--model") + 1]);
    }

    [Fact]
    public void Chosen_model_is_saved_and_the_default_model_clears_it()
    {
        var dir = Path.Combine(_root, "work");
        var chat = new AgentChatTabViewModel(AgentChatTabViewModel.KeyFor(dir), "t", dir);

        chat.SetModel("opus");
        Assert.Equal("opus", chat.Model);
        Assert.Equal("opus", ClaudeChatStore.Default.Load(dir).Model);

        chat.SetModel("default");
        Assert.Null(chat.Model);
        Assert.Null(ClaudeChatStore.Default.Load(dir).Model);
    }
}
