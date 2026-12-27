using System.Text.Json;
using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

/// <summary>
/// agy(ACP) / grok(stream-json) Chat: 실제 CLI가 낸 프로토콜 메시지를 화면 이벤트로 바꾸는지, 실행 인자, 모델 목록, 저장.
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

    // ---- agy (ACP) ----

    private static List<JsonObject> RunAcpUpdates(AgyAcpTranslator tr, params string[] updateJsons)
    {
        var list = new List<JsonObject>();
        foreach (var json in updateJsons)
        {
            using var doc = JsonDocument.Parse(json);
            list.AddRange(tr.TranslateSessionUpdate(doc.RootElement));
        }

        return list;
    }

    [Fact]
    public void Agy_acp_translator_streams_thought_tools_text_and_turn_end()
    {
        var tr = new AgyAcpTranslator { Model = "gemini-4-neon-high" };
        var events = RunAcpUpdates(tr,
            """{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking..."}}""",
            """{"sessionUpdate":"tool_call","toolCallId":"call_1","name":"run_command","args":{"CommandLine":"Write-Output hello_acp"},"status":"in_progress","kind":"execute","title":"Write-Output hello_acp","rawInput":{"CommandLine":"Write-Output hello_acp"}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"call_1","name":"run_command","status":"pending","title":"Write-Output hello_acp"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"call_1","name":"run_command","status":"in_progress","title":"Write-Output hello_acp"}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"call_1","name":"run_command","status":"completed","title":"Write-Output hello_acp","rawOutput":{"output":"Command exited with code 0.\n\nCommand output:\nhello_acp\r\n","exit_code":0},"content":[{"type":"content","content":{"type":"text","text":"Command exited with code 0.\n\nCommand output:\nhello_acp\r\n"}}]}""",
            """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"DO"},"messageId":"step-9"}""",
            """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"NE"},"messageId":"step-9"}""");

        using (var resDoc = JsonDocument.Parse("""{"stopReason":"end_turn","usage":{"inputTokens":16374,"outputTokens":106,"cachedReadTokens":12143,"cachedWriteTokens":0,"thoughtTokens":53,"totalTokens":28623}}"""))
        {
            events.AddRange(tr.TranslatePromptResult(resDoc.RootElement, durationMs: 4200));
        }

        Assert.Equal(
            ["blockStart", "blockStop", "blockStart", "toolInput", "toolResult", "blockStart", "textDelta", "textDelta", "blockStop", "turnEnd"],
            events.Select(T).ToArray());

        Assert.Equal("thinking", events[0]["kind"]!.GetValue<string>());
        Assert.Equal("tool", events[2]["kind"]!.GetValue<string>());
        Assert.Equal("run_command", events[2]["name"]!.GetValue<string>());
        Assert.Equal("Write-Output hello_acp", events[3]["input"]!["CommandLine"]!.GetValue<string>());
        Assert.Equal(events[2]["id"]!.GetValue<string>(), events[4]["toolId"]!.GetValue<string>());
        Assert.Contains("hello_acp", events[4]["text"]!.GetValue<string>());
        Assert.False(events[4]["isError"]!.GetValue<bool>());
        Assert.Equal("DONE", Text(events));

        var end = events[^1];
        Assert.False(end["isError"]!.GetValue<bool>());
        Assert.Equal(4200, end["durationMs"]!.GetValue<long>());
        var usage = Assert.Single(end["models"]!.AsArray())!;
        Assert.Equal("gemini-4-neon-high", usage["model"]!.GetValue<string>());
        Assert.Equal(16374, usage["inputTokens"]!.GetValue<long>());
        Assert.Equal(106 + 53, usage["outputTokens"]!.GetValue<long>());
        Assert.Equal(12143, usage["cacheReadTokens"]!.GetValue<long>());
    }

    [Fact]
    public void Agy_acp_translator_preserves_full_tool_error_on_failed_or_cancelled_tool()
    {
        var tr = new AgyAcpTranslator();
        var events = RunAcpUpdates(tr,
            """{"sessionUpdate":"tool_call","toolCallId":"call_deny","name":"run_command","status":"in_progress","rawInput":{"BypassSandbox":true,"CommandLine":"git fetch origin"}}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"call_deny","name":"run_command","status":"failed","rawOutput":"permission check failed: user denied permission","content":[{"type":"content","content":{"type":"text","text":"permission check failed: user denied permission"}}]}""",
            """{"sessionUpdate":"tool_call_update","toolCallId":"call_cancel","name":"run_command","status":"cancelled"}""");

        var results = events.Where(e => T(e) == "toolResult").ToList();
        Assert.Equal(2, results.Count);
        Assert.True(results[0]["isError"]!.GetValue<bool>());
        Assert.Contains("user denied permission", results[0]["text"]!.GetValue<string>());
        Assert.True(results[1]["isError"]!.GetValue<bool>());
        Assert.Equal("cancelled", results[1]["text"]!.GetValue<string>());
    }

    [Fact]
    public void Agy_acp_translator_maps_permission_request_and_selects_options()
    {
        var tr = new AgyAcpTranslator();
        using var reqDoc = JsonDocument.Parse(
            """{"sessionId":"s-1","toolCall":{"toolCallId":"call_99","name":"run_command","title":"git fetch origin","rawInput":{"CommandLine":"git fetch origin"}},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"},{"optionId":"always","name":"Allow always","kind":"allow_always"},{"optionId":"deny","name":"Deny","kind":"reject_once"}]}""");

        var perm = tr.TranslatePermissionRequest("req-1", reqDoc.RootElement, out var options);
        Assert.Equal("permission", T(perm));
        Assert.Equal("req-1", perm["requestId"]!.GetValue<string>());
        Assert.Equal(tr.FormatToolId("call_99"), perm["toolId"]!.GetValue<string>());
        Assert.Equal("run_command", perm["tool"]!.GetValue<string>());
        Assert.Equal("git fetch origin", perm["description"]!.GetValue<string>());
        Assert.Equal("git fetch origin", perm["input"]!["CommandLine"]!.GetValue<string>());
        Assert.True(perm["canRemember"]!.GetValue<bool>());

        Assert.Equal("allow", AgyAcpTranslator.SelectPermissionOption(options, allow: true, remember: false));
        Assert.Equal("always", AgyAcpTranslator.SelectPermissionOption(options, allow: true, remember: true));
        Assert.Equal("deny", AgyAcpTranslator.SelectPermissionOption(options, allow: false, remember: false));

        // allow_always 가 없으면 canRemember 는 false 이고, remember=true 여도 allow_once 로 폴백한다.
        using var onceOnlyDoc = JsonDocument.Parse(
            """{"sessionId":"s-1","toolCall":{"toolCallId":"call_100","name":"run_command"},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"},{"optionId":"deny","name":"Deny","kind":"reject_once"}]}""");
        var onceOnly = tr.TranslatePermissionRequest("req-2", onceOnlyDoc.RootElement, out var onceOptions);
        Assert.False(onceOnly["canRemember"]!.GetValue<bool>());
        Assert.Equal("allow", AgyAcpTranslator.SelectPermissionOption(onceOptions, allow: true, remember: true));
    }

    [Fact]
    public void Agy_acp_translator_accumulates_per_turn_usage_for_usage_tracker()
    {
        // agy ACP 의 session/prompt result.usage 는 턴별 값이다 (2턴 입력이 1턴보다 작을 수 있다).
        // 번역기가 프로세스 누적으로 더해 내보내야 ClaudeUsageTracker 가 두 턴을 정확히 합산한다.
        var tr = new AgyAcpTranslator { Model = "gemini-4-neon-high" };
        var tracker = new ClaudeUsageTracker();

        using (var t1 = JsonDocument.Parse("""{"stopReason":"end_turn","usage":{"inputTokens":13658,"outputTokens":24,"cachedReadTokens":0,"cachedWriteTokens":0,"thoughtTokens":22}}"""))
        {
            foreach (var evt in tr.TranslatePromptResult(t1.RootElement, 1000))
            {
                tracker.Add(evt);
            }
        }

        using (var t2 = JsonDocument.Parse("""{"stopReason":"end_turn","usage":{"inputTokens":2309,"outputTokens":125,"cachedReadTokens":11462,"cachedWriteTokens":10,"thoughtTokens":76}}"""))
        {
            foreach (var evt in tr.TranslatePromptResult(t2.RootElement, 2000))
            {
                tracker.Add(evt);
            }
        }

        var snap = tracker.Snapshot();
        Assert.Equal(2, snap.Turns);
        Assert.Equal(13658 + 2309, snap.InputTokens);
        Assert.Equal((24 + 22) + (125 + 76), snap.OutputTokens);
        Assert.Equal(11462, snap.CacheReadTokens);
        Assert.Equal(10, snap.CacheCreationTokens);
    }

    [Fact]
    public void Agy_acp_translator_tracks_usage_per_model_across_mid_session_model_switch_and_error()
    {
        var tr = new AgyAcpTranslator { Model = "gemini-4-neon-high" };
        var tracker = new ClaudeUsageTracker();

        using (var t1 = JsonDocument.Parse("""{"stopReason":"end_turn","usage":{"inputTokens":10000,"outputTokens":100,"cachedReadTokens":0,"cachedWriteTokens":0,"thoughtTokens":50}}"""))
        {
            foreach (var evt in tr.TranslatePromptResult(t1.RootElement, 1000))
            {
                tracker.Add(evt);
            }
        }

        // 같은 프로세스 안에서 모델을 바꾼 뒤 2턴 실행 + 취소 턴 + 오류 턴
        tr.Model = "gemini-helium-medium";
        using (var t2 = JsonDocument.Parse("""{"stopReason":"end_turn","usage":{"inputTokens":2000,"outputTokens":40,"cachedReadTokens":500,"cachedWriteTokens":0,"thoughtTokens":10}}"""))
        {
            foreach (var evt in tr.TranslatePromptResult(t2.RootElement, 1000))
            {
                tracker.Add(evt);
            }
        }

        using (var cancelled = JsonDocument.Parse("""{"stopReason":"cancelled","usage":{"inputTokens":999,"outputTokens":10}}"""))
        {
            foreach (var evt in tr.TranslatePromptResult(cancelled.RootElement, 200))
            {
                tracker.Add(evt);
            }
        }

        foreach (var evt in tr.TranslatePromptError("rate limit", 300))
        {
            tracker.Add(evt);
        }

        var snap = tracker.Snapshot();
        Assert.Equal(12000, snap.InputTokens);
        Assert.Equal(150 + 50, snap.OutputTokens);
        Assert.Equal(500, snap.CacheReadTokens);
        Assert.Equal(2, snap.Models.Count);
        Assert.Equal(10000, Assert.Single(snap.Models, m => m.Model == "gemini-4-neon-high").InputTokens);
        Assert.Equal(2000, Assert.Single(snap.Models, m => m.Model == "gemini-helium-medium").InputTokens);
    }

    [Fact]
    public void Agy_acp_translator_maps_cancelled_and_rpc_error_results()
    {
        var tr = new AgyAcpTranslator();
        var cancelEvents = RunAcpUpdates(tr,
            """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"partial"},"messageId":"m1"}""");
        using (var cancelDoc = JsonDocument.Parse("""{"stopReason":"cancelled"}"""))
        {
            cancelEvents.AddRange(tr.TranslatePromptResult(cancelDoc.RootElement, 500));
        }

        Assert.Equal(["blockStart", "textDelta", "blockStop", "turnEnd"], cancelEvents.Select(T).ToArray());
        Assert.Equal("interrupted", cancelEvents[^1]["subtype"]!.GetValue<string>());
        Assert.False(cancelEvents[^1]["isError"]!.GetValue<bool>());
        Assert.Equal(0, cancelEvents[^1]["numTurns"]!.GetValue<int>());

        var errEvents = RunAcpUpdates(tr,
            """{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"half"},"messageId":"m2"}""");
        errEvents.AddRange(tr.TranslatePromptError("quota exceeded", 800));
        Assert.Equal(["blockStart", "textDelta", "blockStop", "turnEnd"], errEvents.Select(T).ToArray());
        Assert.True(errEvents[^1]["isError"]!.GetValue<bool>());
        Assert.Equal("quota exceeded", errEvents[^1]["text"]!.GetValue<string>());
    }

    [Fact]
    public void Agy_acp_parses_session_models_and_available_commands()
    {
        using var sessDoc = JsonDocument.Parse(
            """{"sessionId":"s-1","models":{"currentModelId":"gemini-4-neon-high","availableModels":[{"modelId":"gemini-4-neon-high","name":"Gemini Neon (High)"},{"modelId":"gemini-helium-medium","name":"Gemini Helium (Medium)"}]}}""");
        var (models, current) = AgyAcpTranslator.ParseSessionModels(sessDoc.RootElement);
        Assert.Equal("gemini-4-neon-high", current);
        Assert.Equal([("gemini-4-neon-high", "Gemini Neon (High)"), ("gemini-helium-medium", "Gemini Helium (Medium)")], models);

        using var cmdDoc = JsonDocument.Parse(
            """{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"plan","description":"Plan carefully"},{"name":"peanut","description":"개발 흐름"}]}""");
        var commands = AgyAcpTranslator.ParseAvailableCommands(cmdDoc.RootElement);
        Assert.Equal([("plan", "Plan carefully"), ("peanut", "개발 흐름")], commands);
    }

    [Fact]
    public void Agy_arguments_use_acp_stdio_and_map_all_permission_modes()
    {
        Assert.Equal(["acp", "--stdio"], AgyChatSession.BuildArguments());
        Assert.Equal("default", AgyChatSession.ToAgyMode("default"));
        Assert.Equal("accept-edits", AgyChatSession.ToAgyMode("acceptEdits"));
        Assert.Equal("auto", AgyChatSession.ToAgyMode("auto"));
        Assert.Equal("plan", AgyChatSession.ToAgyMode("plan"));
        Assert.Null(AgyChatSession.ToAgyMode(null));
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
