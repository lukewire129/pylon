using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

/// <summary>
/// agy / grok Chat: 실제 CLI(2026-12)가 낸 stream-json 줄을 화면 이벤트로 바꾸는지, 실행 인자, 모델 목록, 저장.
/// </summary>
[Collection("ChatStore")]
public sealed class AgyGrokChatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-agy-grok-" + Guid.NewGuid().ToString("N"));

    public AgyGrokChatTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    private static List<JsonObject> Run(Func<string, IReadOnlyList<JsonObject>> translate, params string[] lines) =>
        lines.SelectMany(translate).ToList();

    private static string T(JsonObject evt) => evt["type"]!.GetValue<string>();

    private static string Text(IEnumerable<JsonObject> events) =>
        string.Concat(events.Where(e => T(e) == "textDelta").Select(e => e["text"]!.GetValue<string>()));

    // ---- agy ----

    [Fact]
    public void Agy_translator_streams_text_tools_and_turn_end()
    {
        var tr = new AgyStreamTranslator();
        var events = Run(tr.Translate,
            """{"event":"init","conversation_id":"c-1","init":{"cwd":"C:\\w","tools":["view_file"],"permission_mode":"request-review"}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":0,"state":"DONE","step_type":"user_input"}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":1,"state":"DONE","step_type":"agent_response","duration_seconds":4.8,"usage":{"input_tokens":10367,"output_tokens":171,"thinking_tokens":114,"cache_read_tokens":0}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"C:\\w\\a.txt"}}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":2,"state":"DONE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"C:\\w\\a.txt"},"output":"1 lines, 12 bytes"}}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":3,"state":"ACTIVE","step_type":"agent_response","text_delta":"hello "}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":3,"state":"ACTIVE","step_type":"agent_response","text_delta":"world"}}""",
            """{"event":"step_update","step_update":{"conversation_id":"c-1","step_index":3,"state":"DONE","step_type":"agent_response","text_delta":"\n","duration_seconds":3.0,"usage":{"input_tokens":2411,"output_tokens":31,"thinking_tokens":28,"cache_read_tokens":8161}}}""",
            """{"event":"result","result":{"conversation_id":"c-1","status":"SUCCESS","response":"hello world\n","duration_seconds":13.99,"num_turns":1,"usage":{"input_tokens":12778,"output_tokens":202,"thinking_tokens":142,"cache_read_tokens":8161,"total_tokens":12980}}}""");

        Assert.Equal("c-1", events[0]["sessionId"]!.GetValue<string>());
        Assert.Equal(
            ["session", "blockStart", "toolInput", "toolResult", "blockStart", "textDelta", "textDelta", "textDelta", "blockStop", "turnEnd"],
            events.Select(T).ToArray());

        var tool = events[1];
        Assert.Equal("tool", tool["kind"]!.GetValue<string>());
        Assert.Equal("read_file", tool["name"]!.GetValue<string>());
        Assert.Equal(@"C:\w\a.txt", events[2]["input"]!["Path"]!.GetValue<string>());
        Assert.Equal(tool["id"]!.GetValue<string>(), events[3]["toolId"]!.GetValue<string>());
        Assert.Equal("1 lines, 12 bytes", events[3]["text"]!.GetValue<string>());
        Assert.False(events[3]["isError"]!.GetValue<bool>());
        Assert.Equal("hello world\n", Text(events));

        var end = events[^1];
        Assert.False(end["isError"]!.GetValue<bool>());
        Assert.Equal(13990, end["durationMs"]!.GetValue<long>());
        var usage = Assert.Single(end["models"]!.AsArray())!;
        Assert.Equal(12778, usage["inputTokens"]!.GetValue<long>());
        Assert.Equal(171 + 114 + 31 + 28, usage["outputTokens"]!.GetValue<long>());
        Assert.Equal(8161, usage["cacheReadTokens"]!.GetValue<long>());
    }

    [Fact]
    public void Agy_usage_after_resume_does_not_count_earlier_turns_again()
    {
        // --resume 으로 다시 띄운 프로세스: result.usage 는 대화 전체 누적(17978)이지만 이 프로세스의 단계 usage 만 센다.
        var tr = new AgyStreamTranslator();
        var events = Run(tr.Translate,
            """{"event":"step_update","step_update":{"step_index":8,"state":"DONE","step_type":"agent_response","text_delta":"ok","usage":{"input_tokens":3024,"output_tokens":85,"thinking_tokens":0,"cache_read_tokens":8643}}}""",
            """{"event":"result","result":{"status":"SUCCESS","response":"ok","num_turns":3,"usage":{"input_tokens":17978,"output_tokens":500,"cache_read_tokens":25326}}}""");

        var usage = Assert.Single(events[^1]["models"]!.AsArray())!;
        Assert.Equal(3024, usage["inputTokens"]!.GetValue<long>());
        Assert.Equal(85, usage["outputTokens"]!.GetValue<long>());
        Assert.Equal(8643, usage["cacheReadTokens"]!.GetValue<long>());
    }

    [Fact]
    public void Agy_error_result_ends_the_turn_as_an_error_and_closes_open_text()
    {
        var tr = new AgyStreamTranslator();
        var events = Run(tr.Translate,
            """{"event":"step_update","step_update":{"step_index":1,"state":"ACTIVE","step_type":"agent_response","text_delta":"partial"}}""",
            """{"event":"result","result":{"status":"ERROR","response":"","error":"stream input message is missing the \"event\" field","num_turns":0}}""");

        Assert.Equal(["blockStart", "textDelta", "blockStop", "turnEnd"], events.Select(T).ToArray());
        Assert.True(events[^1]["isError"]!.GetValue<bool>());
        Assert.Contains("missing the \"event\" field", events[^1]["text"]!.GetValue<string>());
    }

    [Fact]
    public void Agy_ignores_unknown_and_broken_lines()
    {
        var tr = new AgyStreamTranslator();
        Assert.Empty(tr.Translate("not json"));
        Assert.Empty(tr.Translate("{ broken"));
        Assert.Empty(tr.Translate("""{"event":"something_new","x":1}"""));
    }

    [Fact]
    public void Agy_arguments_use_stdin_stream_json_without_print_flag()
    {
        Assert.Equal(
            ["--input-format", "stream-json", "--output-format", "stream-json"],
            AgyChatSession.BuildArguments(null));

        var args = AgyChatSession.BuildArguments("conv-9", "acceptEdits", "gemini-4-neon-high");
        Assert.DoesNotContain("-p", args);
        Assert.Equal("accept-edits", args[args.ToList().IndexOf("--mode") + 1]);
        Assert.Equal("gemini-4-neon-high", args[args.ToList().IndexOf("--model") + 1]);
        Assert.Equal("conv-9", args[args.ToList().IndexOf("--resume") + 1]);

        Assert.DoesNotContain("--mode", AgyChatSession.BuildArguments(null, "default"));
        Assert.Equal("plan", AgyChatSession.ToAgyMode("plan"));
        Assert.Equal("auto", AgyChatSession.ToAgyMode("auto"));
        Assert.Null(AgyChatSession.ToAgyMode(null));
    }

    [Fact]
    public void Agy_user_line_has_the_event_field_agy_requires()
    {
        var line = JsonNode.Parse(AgyChatSession.BuildUserLine("안녕\n\"따옴표\""))!;
        Assert.Equal("user", line["event"]!.GetValue<string>());
        Assert.Equal("안녕\n\"따옴표\"", line["message"]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Agy_models_output_is_parsed()
    {
        var models = AgyChatSession.ParseModels("Fetching available models...\r\ngemini-4-neon-high\tGemini 4 Neon (High)\r\ngemini-4-carbon-low\tGemini 4 Carbon (Low)\r\n");
        Assert.Equal([("gemini-4-neon-high", "Gemini 4 Neon (High)"), ("gemini-4-carbon-low", "Gemini 4 Carbon (Low)")], models);
    }

    // ---- grok ----

    [Fact]
    public void Grok_partial_messages_are_not_drawn_twice()
    {
        var tr = new GrokStreamTranslator();
        var events = Run(tr.Translate,
            """{"type":"system","subtype":"init","apiKeySource":"login","cwd":"C:\\w","session_id":"s-1","model":"grok-4.7","permissionMode":"default"}""",
            """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"Read g.txt"}]},"session_id":"s-1"}""",
            """{"type":"thinking","subtype":"delta","text":"The","session_id":"s-1","timestamp_ms":1}""",
            """{"type":"thinking","subtype":"completed","session_id":"s-1","timestamp_ms":2}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"I'll"}]},"session_id":"s-1","timestamp_ms":3}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":" read it."}]},"session_id":"s-1","timestamp_ms":4}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"I'll read it."}]},"session_id":"s-1","timestamp_ms":5}""",
            """{"type":"tool_call","subtype":"started","call_id":"call-0\nfc_0","tool_call":{"readToolCall":{"args":{"path":"C:\\w\\g.txt"}},"startedAtMs":"6"},"session_id":"s-1"}""",
            """{"type":"tool_call","subtype":"completed","call_id":"call-0\nfc_0","tool_call":{"readToolCall":{"args":{"path":"C:\\w\\g.txt"},"result":{"success":{"content":"hello grok\n","totalLines":1}}},"startedAtMs":"6","completedAtMs":"7"},"session_id":"s-1"}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"It says"}]},"session_id":"s-1","timestamp_ms":8}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":" hello."}]},"session_id":"s-1","timestamp_ms":9}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"It says hello."}]},"session_id":"s-1"}""",
            """{"type":"result","subtype":"success","duration_ms":7291,"is_error":false,"result":"I'll read it.It says hello.","session_id":"s-1","usage":{"inputTokens":18803,"outputTokens":121,"cacheReadTokens":20992,"cacheWriteTokens":0,"reasoningTokens":48}}""");

        Assert.Equal("s-1", events[0]["sessionId"]!.GetValue<string>());
        Assert.Equal("grok-4.7", events[0]["model"]!.GetValue<string>());
        Assert.Equal("I'll read it.It says hello.", Text(events));

        Assert.Equal(
            ["session",
             "blockStart", "blockStop",                               // thinking
             "blockStart", "textDelta", "textDelta", "blockStop",     // 첫 글 (전체 글 반복은 버림)
             "blockStart", "toolInput", "toolResult",                 // 도구
             "blockStart", "textDelta", "textDelta", "blockStop",     // 마지막 글
             "turnEnd"],
            events.Select(T).ToArray());
        Assert.Equal("thinking", events[1]["kind"]!.GetValue<string>());

        var toolStart = events[7];
        Assert.Equal("read", toolStart["name"]!.GetValue<string>());
        Assert.Equal(@"C:\w\g.txt", events[8]["input"]!["path"]!.GetValue<string>());
        Assert.Equal("hello grok\n", events[9]["text"]!.GetValue<string>());
        Assert.False(events[9]["isError"]!.GetValue<bool>());

        var end = events[^1];
        Assert.Equal(7291, end["durationMs"]!.GetValue<long>());
        var usage = Assert.Single(end["models"]!.AsArray())!;
        Assert.Equal("grok-4.7", usage["model"]!.GetValue<string>());
        Assert.Equal(121 + 48, usage["outputTokens"]!.GetValue<long>());
    }

    [Fact]
    public void Grok_whole_message_without_partials_is_drawn_once()
    {
        var tr = new GrokStreamTranslator();
        var events = Run(tr.Translate,
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"확인"}]},"timestamp_ms":1}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"확인"}]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"확인"}""");

        Assert.Equal("확인", Text(events));
        Assert.Equal(["blockStart", "textDelta", "blockStop", "turnEnd"], events.Select(T).ToArray());
    }

    [Fact]
    public void Grok_function_and_shell_tools_and_errors_are_read()
    {
        var tr = new GrokStreamTranslator();
        var events = Run(tr.Translate,
            """{"type":"tool_call","subtype":"started","call_id":"g1","tool_call":{"function":{"name":"glob","arguments":"{\"target_directory\":\"g.txt\"}"}}}""",
            """{"type":"tool_call","subtype":"completed","call_id":"g1","tool_call":{"function":{"name":"glob","arguments":"{\"target_directory\":\"g.txt\"}","result":{"success":{"type":"ListDir","Content":{"content":".\\g.txt"}}}}}}""",
            """{"type":"tool_call","subtype":"completed","call_id":"s1","tool_call":{"shellToolCall":{"args":{"command":"echo hi"},"result":{"success":{"command":"echo hi","stdout":"hi\n"}}}}}""",
            """{"type":"tool_call","subtype":"completed","call_id":"e1","tool_call":{"shellToolCall":{"args":{"command":"rm x"},"result":{"error":{"message":"No one can approve this action in a non-interactive session, so it was not run."}}}}}""");

        Assert.Equal("glob", events[0]["name"]!.GetValue<string>());
        Assert.Equal("g.txt", events[1]["input"]!["target_directory"]!.GetValue<string>());
        Assert.Equal(@".\g.txt", events[2]["text"]!.GetValue<string>());

        // started 없이 completed 만 와도 카드를 만든다.
        Assert.Equal(["blockStart", "toolInput", "toolResult"], events.Skip(3).Take(3).Select(T).ToArray());
        Assert.Equal("shell", events[3]["name"]!.GetValue<string>());
        Assert.Equal("hi\n", events[5]["text"]!.GetValue<string>());

        var error = events[^1];
        Assert.True(error["isError"]!.GetValue<bool>());
        Assert.Contains("non-interactive", error["text"]!.GetValue<string>());
    }

    [Fact]
    public void Grok_arguments_create_then_resume_the_session()
    {
        var first = GrokChatSession.BuildArguments(@"C:\t\p.txt", "sid-1", resume: false, permissionMode: "auto", model: "grok-4.6").ToList();
        Assert.Equal(@"C:\t\p.txt", first[first.IndexOf("--prompt-file") + 1]);
        Assert.Equal("stream-json", first[first.IndexOf("--output-format") + 1]);
        Assert.Contains("--include-partial-messages", first);
        Assert.Equal("sid-1", first[first.IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--resume", first);
        Assert.Equal("auto", first[first.IndexOf("--permission-mode") + 1]);
        Assert.Equal("grok-4.6", first[first.IndexOf("--model") + 1]);

        var next = GrokChatSession.BuildArguments(@"C:\t\p.txt", "sid-1", resume: true).ToList();
        Assert.Equal("sid-1", next[next.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", next);
        Assert.DoesNotContain("--permission-mode", next);
        Assert.DoesNotContain("-p", next);
    }

    [Fact]
    public void Grok_models_output_is_parsed_without_the_default_alias()
    {
        var models = GrokChatSession.ParseModels(
            "You are logged in with cursor.com.\n\nDefault model: grok-4.7\n\nAvailable models:\n  - default\n  * grok-4.7 (default)\n  - grok-4.6\n  - claude-opus-5-5\n");
        Assert.Equal([("grok-4.7", "grok-4.7 (기본)"), ("grok-4.6", "grok-4.6"), ("claude-opus-5-5", "claude-opus-5-5")], models);
    }

    // ---- 공통 ----

    [Theory]
    [InlineData("claude", true)]
    [InlineData("agy", true)]
    [InlineData("grok", true)]
    [InlineData("codex", false)]
    [InlineData("copilot", false)]
    [InlineData(null, false)]
    public void Chat_ui_supports_claude_agy_and_grok(string? key, bool supported)
    {
        Assert.Equal(supported, AgentChatAgents.Supports(key));
    }

    [Fact]
    public void Each_agent_gets_its_own_session_type()
    {
        using var claude = AgentChatAgents.Create(AgentType.Claude, _root);
        using var agy = AgentChatAgents.Create(AgentType.Agy, _root);
        using var grok = AgentChatAgents.Create(AgentType.Grok, _root);
        Assert.IsType<ClaudeChatSession>(claude);
        Assert.IsType<AgyChatSession>(agy);
        Assert.IsType<GrokChatSession>(grok);
        Assert.Equal(AgentType.Grok, grok.Agent);
    }

    [Fact]
    public async Task Non_claude_sessions_report_mcp_as_unsupported_and_keep_the_model_for_next_start()
    {
        using var grok = new GrokChatSession(_root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => grok.LoadMcpStatusAsync());

        Assert.Equal("grok-4.6", await grok.SetModelAsync("grok-4.6"));
        var info = await grok.LoadSessionInfoAsync();
        Assert.Equal("grok-4.6", info["model"]!.GetValue<string>());
        Assert.Null(await grok.SetModelAsync("default"));
    }

    [Fact]
    public void Chat_store_keeps_each_agents_conversation_apart_and_old_files_stay_claude()
    {
        var store = new ClaudeChatStore(Path.Combine(_root, "chats"));
        var dir = @"C:\work\a";
        store.Save(dir, new ClaudeChatSnapshot("claude-s", null, [new JsonObject { ["type"] = "userMessage", ["text"] = "c" }]));
        store.Save(dir, new ClaudeChatSnapshot("grok-s", "auto", [new JsonObject { ["type"] = "userMessage", ["text"] = "g" }], "grok-4.6", "grok"));

        // claude 는 예전 파일 이름 그대로라 이미 저장된 대화가 이어진다.
        Assert.Equal(store.PathFor(dir), store.PathFor(dir, agent: "claude"));
        Assert.NotEqual(store.PathFor(dir), store.PathFor(dir, agent: "grok"));

        Assert.Equal("claude-s", store.Load(dir).SessionId);
        var grok = store.Load(dir, agent: "grok");
        Assert.Equal("grok-s", grok.SessionId);
        Assert.Equal("grok", grok.Agent);
        Assert.Equal("grok-4.6", grok.Model);
        Assert.Null(store.Load(dir, agent: "agy").SessionId);
    }

    [Fact]
    public void Chat_view_model_restores_the_agent_conversation_it_saved()
    {
        var store = new ClaudeChatStore(Path.Combine(_root, "chats-vm"));
        var dir = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        store.Save(dir, new ClaudeChatSnapshot("agy-conv", "plan", [new JsonObject { ["type"] = "userMessage", ["text"] = "안녕" }], null, "agy"));

        var chat = new AgentChatTabViewModel("k", "proj · Antigravity", dir, store, agent: AgentType.Agy);
        Assert.Equal(AgentType.Agy, chat.Agent);
        Assert.Equal("Antigravity", chat.AgentLabel);
        Assert.Equal("plan", chat.PermissionMode);
        Assert.Equal("안녕", Assert.Single(chat.SnapshotLog())["text"]!.GetValue<string>());
        Assert.Empty(chat.ListPreviousSessions());

        // 같은 세션을 이어가라고 하면 저장된 화면 기록을 그대로 둔다.
        Assert.True(chat.LoadPreviousSession("agy-conv"));
        Assert.Single(chat.SnapshotLog());

        // 다른 세션으로 갈아타면 화면을 비우고 그 세션을 이어간다.
        Assert.True(chat.LoadPreviousSession("agy-other"));
        Assert.Empty(chat.SnapshotLog());
        chat.OnClosed();
        Assert.Equal("agy-other", store.Load(dir, agent: "agy").SessionId);

        // claude 대화는 따로 남아 있다.
        var claude = new AgentChatTabViewModel("k2", "proj · Claude", dir, store);
        Assert.Equal(AgentType.Claude, claude.Agent);
        Assert.Empty(claude.SnapshotLog());
    }
}
