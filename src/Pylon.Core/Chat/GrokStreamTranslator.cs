using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Pylon.Core.Chat.ChatEvents;

namespace Pylon.Core.Chat;

/// <summary>
/// `grok -p … --output-format stream-json --include-partial-messages` 한 줄을 Chat 화면 이벤트로 바꾼다.
///
/// grok 의 줄 모양 (grok 2026-12 에서 확인):
///   {"type":"system","subtype":"init","session_id":"…","model":"grok-4.7","permissionMode":"default"}
///   {"type":"thinking","subtype":"delta|completed","text":"…"}
///   {"type":"assistant","message":{"content":[{"type":"text","text":"조각"}]},"timestamp_ms":…}   ← 조각
///   {"type":"assistant","message":{"content":[{"type":"text","text":"조각을 모두 합친 글"}]}}        ← 같은 글 전체가 한 번 더
///   {"type":"tool_call","subtype":"started|completed","call_id":"…","tool_call":{"readToolCall":{"args":{…},"result":{"success":{…}}}}}
///   {"type":"tool_call",…,"tool_call":{"function":{"name":"glob","arguments":"{json}","result":{…}}}}
///   {"type":"result","subtype":"success","is_error":false,"result":"…","duration_ms":…,"usage":{"inputTokens":…}}
/// 조각 뒤에 오는 전체 글은 이미 그린 것과 같으므로 다시 그리지 않는다 (글자가 두 번 나오지 않게).
/// 한 번의 grok 실행이 한 턴이며, usage 는 그 턴의 값이다.
/// </summary>
public sealed class GrokStreamTranslator
{
    public const string UsageModelName = "grok";

    private readonly string _prefix = "grok-" + Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<string> _startedTools = new();
    private int _blockCounter;
    private string? _textId;
    private readonly StringBuilder _text = new();
    private string? _lastClosedText;
    private string? _thinkingId;
    private string? _model;

    public IReadOnlyList<JsonObject> Translate(string line)
    {
        var result = new List<JsonObject>();
        if (string.IsNullOrWhiteSpace(line) || line.TrimStart()[0] != '{')
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            switch (Str(root, "type"))
            {
                case "system" when Str(root, "subtype") == "init":
                    _model = Str(root, "model") ?? _model;
                    result.Add(Evt("session",
                        ("sessionId", Str(root, "session_id")),
                        ("model", _model),
                        ("cwd", Str(root, "cwd"))));
                    break;
                case "thinking":
                    OnThinking(root, result);
                    break;
                case "assistant":
                    OnAssistant(root, result);
                    break;
                case "tool_call":
                    OnToolCall(root, result);
                    break;
                case "result":
                    OnResult(root, result);
                    break;
            }
        }
        catch (JsonException)
        {
            // 깨진 줄은 무시한다.
        }

        return result;
    }

    private string NextId() => $"{_prefix}:{++_blockCounter}";

    private void OnThinking(JsonElement root, List<JsonObject> output)
    {
        if (Str(root, "subtype") == "completed")
        {
            CloseThinking(output);
            return;
        }

        if (_thinkingId is null)
        {
            CloseText(output);
            _thinkingId = NextId();
            output.Add(Evt("blockStart", ("id", _thinkingId), ("kind", "thinking")));
        }
    }

    private void OnAssistant(JsonElement root, List<JsonObject> output)
    {
        if (!root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") == "text" && Str(block, "text") is { } t)
            {
                sb.Append(t);
            }
        }

        var text = sb.ToString();
        if (text.Length == 0)
        {
            return;
        }

        CloseThinking(output);
        if (_textId is not null)
        {
            // 지금까지 받은 조각을 모두 합친 것과 같으면 "전체 글" 이다: 블록을 닫기만 한다.
            if (string.Equals(text, _text.ToString(), StringComparison.Ordinal))
            {
                CloseText(output);
                return;
            }

            _text.Append(text);
            output.Add(Evt("textDelta", ("id", _textId), ("text", text)));
            return;
        }

        // 블록이 이미 닫힌 뒤(도구 호출 전, 턴 끝) 같은 전체 글이 또 오면 버린다.
        if (_lastClosedText is not null && string.Equals(text, _lastClosedText, StringComparison.Ordinal))
        {
            return;
        }

        _textId = NextId();
        _text.Clear().Append(text);
        output.Add(Evt("blockStart", ("id", _textId), ("kind", "text")));
        output.Add(Evt("textDelta", ("id", _textId), ("text", text)));
    }

    private void OnToolCall(JsonElement root, List<JsonObject> output)
    {
        if (Str(root, "call_id") is not { Length: > 0 } callId ||
            !root.TryGetProperty("tool_call", out var call) || call.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        CloseThinking(output);
        CloseText(output);
        _lastClosedText = null;

        var (name, args, resultEl) = ReadToolCall(call);
        if (_startedTools.Add(callId))
        {
            output.Add(Evt("blockStart", ("id", callId), ("kind", "tool"), ("name", name)));
            var input = Evt("toolInput", ("toolId", callId), ("name", name));
            input["input"] = args ?? new JsonObject();
            output.Add(input);
        }

        if (Str(root, "subtype") == "completed")
        {
            var (text, isError) = ReadToolResult(resultEl);
            output.Add(Evt("toolResult", ("toolId", callId), ("text", Truncate(text)), ("isError", isError)));
        }
    }

    /// <summary>tool_call 안의 첫 객체(readToolCall, shellToolCall, function …)에서 이름·입력·결과를 꺼낸다.</summary>
    internal static (string Name, JsonNode? Args, JsonElement? Result) ReadToolCall(JsonElement call)
    {
        foreach (var prop in call.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var body = prop.Value;
            JsonElement? resultEl = body.TryGetProperty("result", out var r) ? r : null;
            if (prop.Name == "function")
            {
                var name = Str(body, "name") ?? "function";
                JsonNode? args = null;
                if (Str(body, "arguments") is { Length: > 0 } raw)
                {
                    try { args = JsonNode.Parse(raw); }
                    catch (JsonException) { args = new JsonObject { ["arguments"] = raw }; }
                }
                else if (body.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object)
                {
                    args = Node(a);
                }

                return (name, args, resultEl);
            }

            var toolName = prop.Name.EndsWith("ToolCall", StringComparison.Ordinal)
                ? prop.Name[..^"ToolCall".Length]
                : prop.Name;
            return (toolName, body.TryGetProperty("args", out var argsEl) ? Node(argsEl) : null, resultEl);
        }

        return ("tool", null, null);
    }

    internal static (string Text, bool IsError) ReadToolResult(JsonElement? resultEl)
    {
        if (resultEl is not { ValueKind: JsonValueKind.Object } result)
        {
            return (resultEl is { ValueKind: JsonValueKind.String } s ? s.GetString() ?? string.Empty : string.Empty, false);
        }

        if (result.TryGetProperty("success", out var success))
        {
            return (SuccessText(success), false);
        }

        foreach (var prop in result.EnumerateObject())
        {
            // error / spawnError / rejected / timeout … 성공이 아닌 결과
            var v = prop.Value;
            var message = v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : Str(v, "message") ?? Str(v, "error") ?? Str(v, "stderr") ?? v.GetRawText();
            return ($"{prop.Name}: {message}", true);
        }

        return (string.Empty, false);
    }

    private static string SuccessText(JsonElement success)
    {
        switch (success.ValueKind)
        {
            case JsonValueKind.String:
                return success.GetString() ?? string.Empty;
            case JsonValueKind.Object:
                if (Str(success, "content") is { } content)
                {
                    return content;
                }

                if (Str(success, "stdout") is { } stdout || Str(success, "stderr") is not null)
                {
                    var stderr = Str(success, "stderr");
                    var text = Str(success, "stdout") ?? string.Empty;
                    return string.IsNullOrEmpty(stderr) ? text : text + (text.Length > 0 ? "\n" : string.Empty) + stderr;
                }

                if (success.TryGetProperty("Content", out var inner) && Str(inner, "content") is { } innerContent)
                {
                    return innerContent;
                }

                return success.GetRawText();
            default:
                return success.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? string.Empty : success.GetRawText();
        }
    }

    private void OnResult(JsonElement root, List<JsonObject> output)
    {
        CloseThinking(output);
        CloseText(output);
        _lastClosedText = null;

        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        var evt = Evt("turnEnd",
            ("subtype", Str(root, "subtype") ?? (isError ? "error" : "success")),
            ("isError", isError),
            ("text", Str(root, "result") ?? Str(root, "error")));
        if (root.TryGetProperty("duration_ms", out var d) && d.TryGetInt64(out var ms))
        {
            evt["durationMs"] = ms;
        }

        evt["numTurns"] = 1;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            evt["models"] = UsageModels(
                _model ?? UsageModelName,
                Long(usage, "inputTokens"),
                Long(usage, "outputTokens") + Long(usage, "reasoningTokens"),
                Long(usage, "cacheReadTokens"),
                Long(usage, "cacheWriteTokens"));
        }

        output.Add(evt);
    }

    private void CloseText(List<JsonObject> output)
    {
        if (_textId is null)
        {
            return;
        }

        output.Add(Evt("blockStop", ("id", _textId)));
        _lastClosedText = _text.ToString();
        _textId = null;
        _text.Clear();
    }

    private void CloseThinking(List<JsonObject> output)
    {
        if (_thinkingId is null)
        {
            return;
        }

        output.Add(Evt("blockStop", ("id", _thinkingId)));
        _thinkingId = null;
    }
}
