using System.Text.Json.Nodes;
using Grove.Core.Core.Chat;

namespace Grove.Tests;

/// <summary>실제 `claude -p --output-format stream-json` 출력(2.1.x)에서 본 줄 모양으로 확인한다.</summary>
public class ClaudeStreamTranslatorTests
{
    private static string Types(IEnumerable<JsonObject> events) =>
        string.Join(",", events.Select(e => e["type"]!.GetValue<string>()));

    private static List<JsonObject> Run(ClaudeStreamTranslator t, params string[] lines) =>
        lines.SelectMany(t.Translate).ToList();

    [Fact]
    public void Init_becomes_session_with_model_and_id()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-sonnet-5-5","cwd":"C:\\x","claude_code_version":"2.1.345"}""");

        var e = Assert.Single(evts);
        Assert.Equal("session", e["type"]!.GetValue<string>());
        Assert.Equal("s-1", e["sessionId"]!.GetValue<string>());
        Assert.Equal("claude-sonnet-5-5", e["model"]!.GetValue<string>());
    }

    [Fact]
    public void Hook_and_rate_limit_noise_is_dropped()
    {
        var t = new ClaudeStreamTranslator();

        Assert.Empty(Run(t,
            """{"type":"system","subtype":"hook_started","hook_id":"h"}""",
            """{"type":"rate_limit_event","rate_limit_info":{}}""",
            """{"type":"system","subtype":"background_tasks_changed","tasks":[]}"""));
    }

    [Fact]
    public void Garbage_lines_are_ignored()
    {
        var t = new ClaudeStreamTranslator();

        Assert.Empty(Run(t, "", "not json", "{broken", """{"type":"never_seen_before"}"""));
    }

    [Fact]
    public void Streamed_text_becomes_start_delta_stop_and_the_assistant_copy_is_not_repeated()
    {
        var t = new ClaudeStreamTranslator();

        var evts = Run(t,
            """{"type":"stream_event","event":{"type":"message_start","message":{"id":"msg_1"}}}""",
            """{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hel"}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"lo"}}}""",
            """{"type":"assistant","message":{"id":"msg_1","content":[{"type":"text","text":"Hello"}]}}""",
            """{"type":"stream_event","event":{"type":"content_block_stop","index":0}}""");

        Assert.Equal("blockStart,textDelta,textDelta,blockStop", Types(evts));
        Assert.Equal("msg_1:0", evts[0]["id"]!.GetValue<string>());
        Assert.Equal("Hel", evts[1]["text"]!.GetValue<string>());
        Assert.All(evts, e => Assert.Equal("msg_1:0", e["id"]!.GetValue<string>()));
    }

    [Fact]
    public void Tool_use_is_a_card_whose_input_arrives_with_the_assistant_line_and_result_with_the_user_line()
    {
        var t = new ClaudeStreamTranslator();

        var evts = Run(t,
            """{"type":"stream_event","event":{"type":"message_start","message":{"id":"msg_2"}}}""",
            """{"type":"stream_event","event":{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"Bash","input":{}}}}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"comm"}}}""",
            """{"type":"assistant","message":{"id":"msg_2","content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"echo hello"}}]}}""",
            """{"type":"stream_event","event":{"type":"content_block_stop","index":0}}""",
            """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"hello","is_error":false}]}}""");

        Assert.Equal("blockStart,toolInput,blockStop,toolResult", Types(evts));
        Assert.Equal("toolu_1", evts[0]["id"]!.GetValue<string>());
        Assert.Equal("Bash", evts[0]["name"]!.GetValue<string>());
        Assert.Equal("echo hello", evts[1]["input"]!["command"]!.GetValue<string>());
        Assert.Equal("hello", evts[3]["text"]!.GetValue<string>());
        Assert.False(evts[3]["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Tool_result_content_array_is_flattened_and_errors_are_flagged()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"text","text":"a"},{"type":"text","text":"b"}],"is_error":true}]}}""");

        var e = Assert.Single(evts);
        Assert.Equal("a\nb", e["text"]!.GetValue<string>());
        Assert.True(e["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Huge_tool_output_is_truncated()
    {
        var big = new string('x', 50_000);
        var line = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":"BIG"}]}}"""
            .Replace("BIG", big);
        var evts = new ClaudeStreamTranslator().Translate(line);

        Assert.True(evts[0]["text"]!.GetValue<string>().Length < 21_000);
    }

    [Fact]
    public void Subagent_events_carry_their_parent_tool_use_id()
    {
        var t = new ClaudeStreamTranslator();

        var evts = Run(t,
            """{"type":"assistant","parent_tool_use_id":"toolu_parent","message":{"id":"msg_sub","content":[{"type":"tool_use","id":"toolu_child","name":"Bash","input":{"command":"ls"}}]}}""",
            """{"type":"user","parent_tool_use_id":"toolu_parent","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_child","content":"a"}]}}""");

        Assert.Equal("blockStart,toolInput,toolResult", Types(evts));
        Assert.All(evts, e => Assert.Equal("toolu_parent", e["parent"]!.GetValue<string>()));
    }

    [Fact]
    public void Permission_request_exposes_tool_input_and_whether_it_can_be_remembered()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"control_request","request_id":"r1","request":{"subtype":"can_use_tool","tool_name":"Write","input":{"file_path":"z.txt","content":"hi"},"description":"z.txt","tool_use_id":"toolu_9","permission_suggestions":[{"type":"setMode","mode":"acceptEdits","destination":"session"}]}}""");

        var e = Assert.Single(evts);
        Assert.Equal("permission", e["type"]!.GetValue<string>());
        Assert.Equal("r1", e["requestId"]!.GetValue<string>());
        Assert.Equal("toolu_9", e["toolId"]!.GetValue<string>());
        Assert.Equal("Write", e["tool"]!.GetValue<string>());
        Assert.Equal("z.txt", e["input"]!["file_path"]!.GetValue<string>());
        Assert.True(e["canRemember"]!.GetValue<bool>());
    }

    [Fact]
    public void Other_control_requests_are_not_shown()
    {
        Assert.Empty(new ClaudeStreamTranslator().Translate(
            """{"type":"control_request","request_id":"r2","request":{"subtype":"hook_callback","callback_id":"x"}}"""));
    }

    [Fact]
    public void Result_becomes_turn_end_with_cost_and_duration()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"result","subtype":"success","is_error":false,"result":"done","duration_ms":1500,"total_cost_usd":0.15,"num_turns":2}""");

        var e = Assert.Single(evts);
        Assert.Equal("turnEnd", e["type"]!.GetValue<string>());
        Assert.False(e["isError"]!.GetValue<bool>());
        Assert.Equal(1500, e["durationMs"]!.GetValue<long>());
        Assert.Equal(0.15, e["costUsd"]!.GetValue<double>(), 3);
    }

    [Fact]
    public void Synthetic_error_message_without_streaming_is_shown_as_an_error_text()
    {
        var evts = new ClaudeStreamTranslator().Translate(
            """{"type":"assistant","error":"model_not_found","message":{"id":"6fc9","model":"<synthetic>","content":[{"type":"text","text":"There's an issue with the selected model"}]}}""");

        var e = Assert.Single(evts);
        Assert.Equal("assistantText", e["type"]!.GetValue<string>());
        Assert.True(e["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Resume_adds_the_session_id_and_questions_are_disabled()
    {
        var fresh = ClaudeChatSession.BuildArguments(null);
        var resumed = ClaudeChatSession.BuildArguments("abc");

        Assert.DoesNotContain("--resume", fresh);
        Assert.Equal("abc", resumed[resumed.ToList().IndexOf("--resume") + 1]);
        Assert.Contains("stream-json", fresh);
        Assert.Contains("AskUserQuestion", fresh);
    }
}
