using System.Text.Json;
using System.Text.Json.Nodes;
using static Pylon.Core.Chat.ChatEvents;

namespace Pylon.Core.Chat;

/// <summary>
/// `agy --output-format stream-json` 한 줄을 Chat 화면 이벤트로 바꾼다. 프로세스/UI에 의존하지 않는다.
///
/// agy 의 줄 모양 (agy 2026-12 에서 확인):
///   {"event":"init","conversation_id":"…","init":{"cwd":"…","tools":[…],"permission_mode":"…"}}
///   {"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE|DONE|…","step_type":"agent_response","text_delta":"…"}}
///   {"event":"step_update","step_update":{"step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"…","parameters":{…},"output":"…"}}}
///   {"event":"result","result":{"status":"SUCCESS|ERROR","response":"…","error":"…","duration_seconds":1.2,"num_turns":1,"usage":{…}}}
/// result 의 usage 는 대화 전체 누적이라 쓰지 않고, 단계별 usage 를 더해 프로세스 누적으로 보낸다. 모르는 줄은 조용히 버린다.
/// </summary>
public sealed class AgyStreamTranslator
{
    public const string UsageModelName = "agy";

    // 프로세스를 다시 띄우면 step_index 가 겹칠 수 있어 번역기마다 다른 접두사를 붙인다.
    private readonly string _prefix = "agy-" + Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<int> _openText = new();
    private readonly HashSet<int> _startedTools = new();
    private readonly HashSet<int> _finishedTools = new();
    private string? _model;

    /// <summary>화면에 모델 이름을 보이도록 세션이 알려 준다 (--model 로 띄운 경우).</summary>
    public string? Model
    {
        get => _model;
        set => _model = string.IsNullOrWhiteSpace(value) ? null : value;
    }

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

            switch (Str(root, "event"))
            {
                case "init":
                    result.Add(Evt("session",
                        ("sessionId", Str(root, "conversation_id")),
                        ("model", _model),
                        ("cwd", root.TryGetProperty("init", out var init) ? Str(init, "cwd") : null)));
                    break;
                case "step_update" when root.TryGetProperty("step_update", out var step) && step.ValueKind == JsonValueKind.Object:
                    OnStep(step, result);
                    break;
                case "result" when root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object:
                    OnResult(res, result);
                    break;
            }
        }
        catch (JsonException)
        {
            // 깨진 줄은 무시한다.
        }

        return result;
    }

    private void OnStep(JsonElement step, List<JsonObject> output)
    {
        if (!step.TryGetProperty("step_index", out var indexEl) || !indexEl.TryGetInt32(out var index))
        {
            return;
        }

        var state = Str(step, "state") ?? string.Empty;
        var done = !string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(state, "PENDING", StringComparison.OrdinalIgnoreCase);
        var id = $"{_prefix}:{index}";
        if (done)
        {
            AddStepUsage(step);
        }

        switch (Str(step, "step_type"))
        {
            case "agent_response":
            {
                if (Str(step, "text_delta") is { Length: > 0 } delta)
                {
                    if (_openText.Add(index))
                    {
                        output.Add(Evt("blockStart", ("id", id), ("kind", "text")));
                    }

                    output.Add(Evt("textDelta", ("id", id), ("text", delta)));
                }

                if (done && _openText.Remove(index))
                {
                    output.Add(Evt("blockStop", ("id", id)));
                }

                break;
            }

            case "tool":
            {
                if (_finishedTools.Contains(index))
                {
                    return;
                }

                step.TryGetProperty("tool_info", out var info);
                var name = Str(step, "tool_name") ?? Str(info, "name") ?? "tool";
                if (_startedTools.Add(index))
                {
                    output.Add(Evt("blockStart", ("id", id), ("kind", "tool"), ("name", name)));
                    var input = Evt("toolInput", ("toolId", id), ("name", name));
                    input["input"] = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("parameters", out var p)
                        ? Node(p)
                        : new JsonObject();
                    output.Add(input);
                }

                if (done)
                {
                    _finishedTools.Add(index);
                    var ok = string.Equals(state, "DONE", StringComparison.OrdinalIgnoreCase);
                    var text = Str(info, "output") ?? Str(info, "error") ?? Str(step, "error") ?? (ok ? string.Empty : state);
                    output.Add(Evt("toolResult", ("toolId", id), ("text", Truncate(text)), ("isError", !ok)));
                }

                break;
            }
        }
    }

    private void OnResult(JsonElement res, List<JsonObject> output)
    {
        // 끝나지 않은 글 블록은 닫아 둔다 (중단·오류로 DONE 이 오지 않은 경우).
        foreach (var index in _openText)
        {
            output.Add(Evt("blockStop", ("id", $"{_prefix}:{index}")));
        }

        _openText.Clear();

        var status = Str(res, "status") ?? string.Empty;
        var ok = string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
        var evt = Evt("turnEnd",
            ("subtype", ok ? "success" : status.ToLowerInvariant()),
            ("isError", !ok),
            ("text", ok ? Str(res, "response") : Str(res, "error") ?? Str(res, "response")));
        if (Double(res, "duration_seconds") is { } seconds)
        {
            evt["durationMs"] = (long)Math.Round(seconds * 1000);
        }

        if (res.TryGetProperty("num_turns", out var n) && n.TryGetInt32(out var turns))
        {
            evt["numTurns"] = turns;
        }

        // result.usage 는 대화 전체의 누적이라 --resume 으로 다시 띄우면 이전 턴이 또 들어 있다.
        // 그래서 이 프로세스에서 받은 단계별 usage 를 더한 값(프로세스 누적)을 보낸다.
        evt["models"] = UsageModels(_model ?? UsageModelName, _in, _out, _cacheRead, 0);
        output.Add(evt);
    }

    private long _in, _out, _cacheRead;

    private void AddStepUsage(JsonElement step)
    {
        if (step.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            _in += Long(usage, "input_tokens");
            _out += Long(usage, "output_tokens") + Long(usage, "thinking_tokens");
            _cacheRead += Long(usage, "cache_read_tokens");
        }
    }
}
