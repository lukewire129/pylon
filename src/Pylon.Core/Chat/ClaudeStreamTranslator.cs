using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pylon.Core.Chat;

/// <summary>
/// Claude CLI의 stream-json 한 줄을 대화 화면용 이벤트(JsonObject)로 바꾼다. 프로세스/UI에 의존하지 않는다.
///
/// 화면 이벤트(type): session, status, blockStart, textDelta, blockStop, toolInput, toolResult,
/// permission, permissionCancel, turnEnd, assistantText. 모르는 줄은 조용히 버린다 (프로토콜이 자주 바뀐다).
/// 서브에이전트 이벤트에는 parent(부모 tool_use id)가 붙는다.
/// </summary>
public sealed class ClaudeStreamTranslator
{
    private const int MaxResultChars = 20_000;

    private readonly Dictionary<string, string> _streamMessageByParent = new();
    private readonly Dictionary<(string Parent, int Index), string> _blockIds = new();
    private readonly HashSet<string> _streamedMessages = new();
    private int _syntheticCounter;

    public IReadOnlyList<JsonObject> Translate(string line)
    {
        var result = new List<JsonObject>();
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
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

            var type = Str(root, "type");
            var parent = Str(root, "parent_tool_use_id");
            switch (type)
            {
                case "system":
                    OnSystem(root, result);
                    break;
                case "stream_event":
                    OnStreamEvent(root, parent, result);
                    break;
                case "assistant":
                    OnAssistant(root, parent, result);
                    break;
                case "user":
                    OnUser(root, parent, result);
                    break;
                case "control_request":
                    OnControlRequest(root, result);
                    break;
                case "control_cancel_request":
                    result.Add(Evt("permissionCancel", ("requestId", Str(root, "request_id"))));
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

    private static void OnSystem(JsonElement root, List<JsonObject> output)
    {
        switch (Str(root, "subtype"))
        {
            case "init":
                output.Add(Evt("session",
                    ("sessionId", Str(root, "session_id")),
                    ("model", Str(root, "model")),
                    ("cwd", Str(root, "cwd")),
                    ("version", Str(root, "claude_code_version"))));
                break;
            case "status":
                var state = Str(root, "status");
                if (!string.IsNullOrEmpty(state))
                {
                    output.Add(Evt("status", ("state", state)));
                }

                break;
            case "compact_boundary":
                output.Add(ClaudeTranscriptReader.CreateCompactionNoticeEvent());
                break;
        }
    }

    private void OnStreamEvent(JsonElement root, string? parent, List<JsonObject> output)
    {
        if (!root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var parentKey = parent ?? string.Empty;
        switch (Str(ev, "type"))
        {
            case "message_start":
                if (ev.TryGetProperty("message", out var message) && Str(message, "id") is { Length: > 0 } messageId)
                {
                    _streamMessageByParent[parentKey] = messageId;
                    _streamedMessages.Add(messageId);
                }

                break;

            case "content_block_start":
            {
                if (!ev.TryGetProperty("index", out var indexEl) || !indexEl.TryGetInt32(out var index) ||
                    !ev.TryGetProperty("content_block", out var block))
                {
                    return;
                }

                var kind = Str(block, "type");
                var messageKey = _streamMessageByParent.GetValueOrDefault(parentKey) ?? "m";
                string id;
                JsonObject start;
                if (kind == "tool_use")
                {
                    id = Str(block, "id") ?? $"{messageKey}:{index}";
                    start = Evt("blockStart", ("id", id), ("kind", "tool"), ("name", Str(block, "name")));
                }
                else
                {
                    id = $"{messageKey}:{index}";
                    start = Evt("blockStart", ("id", id), ("kind", kind == "thinking" ? "thinking" : "text"));
                }

                _blockIds[(parentKey, index)] = id;
                WithParent(start, parent);
                output.Add(start);
                break;
            }

            case "content_block_delta":
            {
                if (!ev.TryGetProperty("index", out var indexEl) || !indexEl.TryGetInt32(out var index) ||
                    !_blockIds.TryGetValue((parentKey, index), out var id) ||
                    !ev.TryGetProperty("delta", out var delta))
                {
                    return;
                }

                // 도구 입력(input_json_delta)과 thinking은 조각으로는 그리지 않는다.
                if (Str(delta, "type") == "text_delta" && Str(delta, "text") is { Length: > 0 } text)
                {
                    output.Add(WithParent(Evt("textDelta", ("id", id), ("text", text)), parent));
                }

                break;
            }

            case "content_block_stop":
            {
                if (ev.TryGetProperty("index", out var indexEl) && indexEl.TryGetInt32(out var index) &&
                    _blockIds.Remove((parentKey, index), out var id))
                {
                    output.Add(WithParent(Evt("blockStop", ("id", id)), parent));
                }

                break;
            }
        }
    }

    private void OnAssistant(JsonElement root, string? parent, List<JsonObject> output)
    {
        if (!root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var messageId = Str(message, "id") ?? $"synthetic-{++_syntheticCounter}";
        var streamed = _streamedMessages.Contains(messageId);
        var apiError = Str(root, "error");
        var index = 0;
        foreach (var block in content.EnumerateArray())
        {
            var blockType = Str(block, "type");
            if (blockType == "text" && !streamed && Str(block, "text") is { Length: > 0 } text)
            {
                output.Add(WithParent(Evt("assistantText",
                    ("id", $"{messageId}:{index}"),
                    ("text", text),
                    ("isError", apiError is not null)), parent));
            }
            else if (blockType == "tool_use" && Str(block, "id") is { Length: > 0 } toolId)
            {
                var name = Str(block, "name");
                if (!streamed)
                {
                    output.Add(WithParent(Evt("blockStart", ("id", toolId), ("kind", "tool"), ("name", name)), parent));
                }

                var toolInput = Evt("toolInput", ("toolId", toolId), ("name", name));
                toolInput["input"] = block.TryGetProperty("input", out var input) ? Node(input) : null;
                output.Add(WithParent(toolInput, parent));
            }

            index++;
        }
    }

    private static void OnUser(JsonElement root, string? parent, List<JsonObject> output)
    {
        if (!root.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") != "tool_result" || Str(block, "tool_use_id") is not { Length: > 0 } toolId)
            {
                continue;
            }

            var isError = block.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True;
            var text = block.TryGetProperty("content", out var body) ? FlattenContent(body) : string.Empty;
            output.Add(WithParent(Evt("toolResult",
                ("toolId", toolId),
                ("text", Truncate(text)),
                ("isError", isError)), parent));
        }
    }

    private static void OnControlRequest(JsonElement root, List<JsonObject> output)
    {
        if (!root.TryGetProperty("request", out var request) || Str(request, "subtype") != "can_use_tool")
        {
            return;
        }

        var evt = Evt("permission",
            ("requestId", Str(root, "request_id")),
            ("toolId", Str(request, "tool_use_id")),
            ("tool", Str(request, "tool_name")),
            ("description", Str(request, "description")));
        evt["input"] = request.TryGetProperty("input", out var input) ? Node(input) : null;
        evt["canRemember"] = request.TryGetProperty("permission_suggestions", out var s) &&
                             s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0;
        output.Add(evt);
    }

    private static void OnResult(JsonElement root, List<JsonObject> output)
    {
        var evt = Evt("turnEnd",
            ("subtype", Str(root, "subtype")),
            ("isError", root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True),
            ("text", Str(root, "result")));
        if (root.TryGetProperty("duration_ms", out var d) && d.TryGetInt64(out var ms))
        {
            evt["durationMs"] = ms;
        }

        if (root.TryGetProperty("total_cost_usd", out var c) && c.TryGetDouble(out var cost))
        {
            evt["costUsd"] = cost;
        }

        if (root.TryGetProperty("num_turns", out var n) && n.TryGetInt32(out var turns))
        {
            evt["numTurns"] = turns;
        }

        // 모델별 사용량은 세션(프로세스) 누적값이다. 턴별 값은 집계하는 쪽에서 이전 값과의 차이로 구한다.
        if (root.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object)
        {
            var models = new JsonArray();
            foreach (var m in mu.EnumerateObject())
            {
                if (m.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                models.Add(new JsonObject
                {
                    ["model"] = m.Name,
                    ["costUsd"] = Num(m.Value, "costUSD"),
                    ["inputTokens"] = (long)Num(m.Value, "inputTokens"),
                    ["outputTokens"] = (long)Num(m.Value, "outputTokens"),
                    ["cacheReadTokens"] = (long)Num(m.Value, "cacheReadInputTokens"),
                    ["cacheCreationTokens"] = (long)Num(m.Value, "cacheCreationInputTokens")
                });
            }

            evt["models"] = models;
        }

        output.Add(evt);
    }

    private static string FlattenContent(JsonElement body)
    {
        switch (body.ValueKind)
        {
            case JsonValueKind.String:
                return body.GetString() ?? string.Empty;
            case JsonValueKind.Array:
                var sb = new StringBuilder();
                foreach (var item in body.EnumerateArray())
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(Str(item, "type") switch
                    {
                        "text" => Str(item, "text") ?? string.Empty,
                        "image" => "[이미지]",
                        _ => string.Empty
                    });
                }

                return sb.ToString();
            default:
                return body.ValueKind == JsonValueKind.Null ? string.Empty : body.GetRawText();
        }
    }

    private static string Truncate(string text) =>
        text.Length <= MaxResultChars ? text : text[..MaxResultChars] + "\n… (이후 생략)";

    private static JsonObject WithParent(JsonObject evt, string? parent)
    {
        if (!string.IsNullOrEmpty(parent))
        {
            evt["parent"] = parent;
        }

        return evt;
    }

    private static JsonObject Evt(string type, params (string Key, object? Value)[] fields)
    {
        var obj = new JsonObject { ["type"] = type };
        foreach (var (key, value) in fields)
        {
            obj[key] = value switch
            {
                string s => JsonValue.Create(s),
                bool b => JsonValue.Create(b),
                _ => (JsonNode?)null
            };
        }

        return obj;
    }

    private static double Num(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var d)
            ? d
            : 0;

    private static JsonNode? Node(JsonElement element) => JsonNode.Parse(element.GetRawText());

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
