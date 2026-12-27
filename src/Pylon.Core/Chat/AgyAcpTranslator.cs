using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Pylon.Core.Chat.ChatEvents;

namespace Pylon.Core.Chat;

public sealed record AcpPermissionOption(string OptionId, string Name, string Kind);

/// <summary>
/// `agy acp --stdio` 의 JSON-RPC 알림(`session/update`), 권한 요청(`session/request_permission`),
/// 턴 결과(`session/prompt`)를 Chat 화면 이벤트로 바꾼다. 프로세스/UI에 의존하지 않는다.
///
/// agy 1.6.4 ACP 에서 확인한 모양:
/// - `session/update`: `agent_message_chunk`, `agent_thought_chunk`, `tool_call`, `tool_call_update`,
///   `available_commands_update`, `usage_update`, `current_mode_update`, `config_option_update`
/// - `session/request_permission`: `toolCall` + `options[{optionId, name, kind}]`
/// - `session/prompt` result: `{stopReason: "end_turn"|"cancelled"|…, usage: {inputTokens, outputTokens, cachedReadTokens, cachedWriteTokens, thoughtTokens}}`
///   (`usage` 는 턴별 값이므로 프로세스 누적값으로 더해 `ClaudeUsageTracker` 규약에 맞춘다.)
/// </summary>
public sealed class AgyAcpTranslator
{
    public const string UsageModelName = "agy";
    private const int MaxDescriptionChars = 160;

    // 프로세스를 다시 띄워도 화면 DOM id 가 겹치지 않도록 번역기마다 접두사를 붙인다.
    private readonly string _prefix = "agy-" + Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<string> _startedTools = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finishedTools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageTotals> _usageByModel = new(StringComparer.Ordinal);
    private string? _openTextKey;
    private string? _openTextBlockId;
    private string? _openThinkingBlockId;
    private int _seq;
    private string? _model;

    private readonly record struct UsageTotals(long Input, long Output, long CacheRead, long CacheWrite);

    /// <summary>사용량 집계와 화면 표시에 쓸 모델 id.</summary>
    public string? Model
    {
        get => _model;
        set => _model = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public string FormatToolId(string toolCallId) => $"{_prefix}:tool:{toolCallId}";

    public IReadOnlyList<JsonObject> TranslateSessionUpdate(JsonElement update)
    {
        var output = new List<JsonObject>();
        if (update.ValueKind != JsonValueKind.Object)
        {
            return output;
        }

        switch (Str(update, "sessionUpdate"))
        {
            case "agent_thought_chunk":
                OnThoughtChunk(output);
                break;
            case "agent_message_chunk":
                OnMessageChunk(update, output);
                break;
            case "tool_call":
            case "tool_call_update":
                OnToolCall(update, output);
                break;
        }

        return output;
    }

    public JsonObject TranslatePermissionRequest(
        string requestId,
        JsonElement requestParams,
        out IReadOnlyList<AcpPermissionOption> options)
    {
        options = ParsePermissionOptions(requestParams);

        string? toolCallId = null;
        string? toolName = null;
        string? description = null;
        JsonNode? inputNode = null;

        if (requestParams.TryGetProperty("toolCall", out var toolCall) && toolCall.ValueKind == JsonValueKind.Object)
        {
            toolCallId = Str(toolCall, "toolCallId");
            toolName = Str(toolCall, "name") ?? Str(toolCall, "title");
            description = Str(toolCall, "title");
            inputNode = ExtractToolInput(toolCall);
        }

        var canRemember = options.Any(o => IsAllowAlways(o.Kind));
        var evt = Evt("permission",
            ("requestId", requestId),
            ("toolId", string.IsNullOrWhiteSpace(toolCallId) ? null : FormatToolId(toolCallId)),
            ("tool", toolName ?? "tool"),
            ("description", description));
        evt["input"] = inputNode;
        evt["canRemember"] = canRemember;
        return evt;
    }

    public IReadOnlyList<JsonObject> TranslatePromptResult(JsonElement result, long durationMs)
    {
        var output = new List<JsonObject>();
        CloseThinking(output);
        CloseText(output);

        var stopReason = Str(result, "stopReason") ?? "end_turn";
        if (string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stopReason, "canceled", StringComparison.OrdinalIgnoreCase))
        {
            output.Add(Evt("turnEnd",
                ("subtype", "interrupted"),
                ("isError", false),
                ("numTurns", 0)));
            return output;
        }

        AddTurnUsage(result);

        var evt = Evt("turnEnd",
            ("subtype", "success"),
            ("isError", false),
            ("text", string.Empty));
        evt["durationMs"] = Math.Max(0, durationMs);
        evt["numTurns"] = 1;
        evt["models"] = BuildUsageModels();
        output.Add(evt);
        return output;
    }

    public IReadOnlyList<JsonObject> TranslatePromptError(string errorMessage, long durationMs)
    {
        var output = new List<JsonObject>();
        CloseThinking(output);
        CloseText(output);

        var evt = Evt("turnEnd",
            ("subtype", "error"),
            ("isError", true),
            ("text", string.IsNullOrWhiteSpace(errorMessage) ? "Antigravity 요청에 실패했습니다." : errorMessage));
        evt["durationMs"] = Math.Max(0, durationMs);
        evt["numTurns"] = 1;
        evt["models"] = BuildUsageModels();
        output.Add(evt);
        return output;
    }

    public static string? SelectPermissionOption(
        IReadOnlyList<AcpPermissionOption> options,
        bool allow,
        bool remember)
    {
        if (options.Count == 0)
        {
            return null;
        }

        if (allow)
        {
            if (remember && options.FirstOrDefault(o => IsAllowAlways(o.Kind)) is { } always)
            {
                return always.OptionId;
            }

            if (options.FirstOrDefault(o => string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase)) is { } once)
            {
                return once.OptionId;
            }

            if (options.FirstOrDefault(o =>
                    o.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase) ||
                    o.OptionId.Contains("allow", StringComparison.OrdinalIgnoreCase)) is { } anyAllow)
            {
                return anyAllow.OptionId;
            }

            return null;
        }

        if (options.FirstOrDefault(o => string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase)) is { } rejectOnce)
        {
            return rejectOnce.OptionId;
        }

        if (options.FirstOrDefault(o =>
                o.Kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase) ||
                o.Kind.StartsWith("deny", StringComparison.OrdinalIgnoreCase) ||
                o.OptionId.Contains("deny", StringComparison.OrdinalIgnoreCase) ||
                o.OptionId.Contains("reject", StringComparison.OrdinalIgnoreCase)) is { } anyReject)
        {
            return anyReject.OptionId;
        }

        return null;
    }

    public static (IReadOnlyList<(string Value, string Name)> Models, string? CurrentModelId) ParseSessionModels(JsonElement sessionResult)
    {
        var models = new List<(string, string)>();
        string? currentModelId = null;

        if (sessionResult.ValueKind == JsonValueKind.Object &&
            sessionResult.TryGetProperty("models", out var modelsObj) &&
            modelsObj.ValueKind == JsonValueKind.Object)
        {
            currentModelId = Str(modelsObj, "currentModelId");
            if (modelsObj.TryGetProperty("availableModels", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    var id = Str(item, "modelId") ?? Str(item, "id");
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var name = Str(item, "name") ?? id;
                    models.Add((id, name));
                }
            }
        }

        return (models, currentModelId);
    }

    public static IReadOnlyList<(string Name, string Description)> ParseAvailableCommands(JsonElement update)
    {
        var commands = new List<(string, string)>();
        if (update.ValueKind != JsonValueKind.Object ||
            !update.TryGetProperty("availableCommands", out var list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return commands;
        }

        foreach (var item in list.EnumerateArray())
        {
            var name = Str(item, "name")?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var description = (Str(item, "description") ?? string.Empty).Trim();
            if (description.Length > MaxDescriptionChars)
            {
                description = description[..MaxDescriptionChars] + "…";
            }

            commands.Add((name, description));
        }

        return commands;
    }

    private void OnThoughtChunk(List<JsonObject> output)
    {
        if (_openThinkingBlockId is not null)
        {
            return;
        }

        _openThinkingBlockId = $"{_prefix}:thinking:{++_seq}";
        output.Add(Evt("blockStart", ("id", _openThinkingBlockId), ("kind", "thinking")));
    }

    private void OnMessageChunk(JsonElement update, List<JsonObject> output)
    {
        var text = ExtractContentText(update);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        CloseThinking(output);

        var messageKey = Str(update, "messageId") ?? string.Empty;
        if (_openTextBlockId is null || (_openTextKey is not null && messageKey.Length > 0 && !string.Equals(_openTextKey, messageKey, StringComparison.Ordinal)))
        {
            CloseText(output);
            _openTextKey = messageKey.Length > 0 ? messageKey : null;
            _openTextBlockId = messageKey.Length > 0 ? $"{_prefix}:msg:{messageKey}" : $"{_prefix}:msg:{++_seq}";
            output.Add(Evt("blockStart", ("id", _openTextBlockId), ("kind", "text")));
        }

        output.Add(Evt("textDelta", ("id", _openTextBlockId), ("text", text)));
    }

    private void OnToolCall(JsonElement update, List<JsonObject> output)
    {
        var toolCallId = Str(update, "toolCallId");
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return;
        }

        CloseThinking(output);
        CloseText(output);

        var id = FormatToolId(toolCallId);
        var name = Str(update, "name") ?? Str(update, "title") ?? "tool";
        if (_startedTools.Add(toolCallId))
        {
            output.Add(Evt("blockStart", ("id", id), ("kind", "tool"), ("name", name)));
            var inputEvt = Evt("toolInput", ("toolId", id), ("name", name));
            inputEvt["input"] = ExtractToolInput(update) ?? new JsonObject();
            output.Add(inputEvt);
        }

        var status = Str(update, "status") ?? string.Empty;
        var isCompleted = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        var isFailed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);

        if ((isCompleted || isFailed) && _finishedTools.Add(toolCallId))
        {
            var text = ExtractToolOutput(update) ?? (isCompleted ? string.Empty : status);
            output.Add(Evt("toolResult", ("toolId", id), ("text", Truncate(text)), ("isError", isFailed)));
        }
    }

    private void CloseText(List<JsonObject> output)
    {
        if (_openTextBlockId is null)
        {
            return;
        }

        output.Add(Evt("blockStop", ("id", _openTextBlockId)));
        _openTextBlockId = null;
        _openTextKey = null;
    }

    private void CloseThinking(List<JsonObject> output)
    {
        if (_openThinkingBlockId is null)
        {
            return;
        }

        output.Add(Evt("blockStop", ("id", _openThinkingBlockId)));
        _openThinkingBlockId = null;
    }

    private void AddTurnUsage(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("usage", out var usage) ||
            usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var model = _model ?? UsageModelName;
        _usageByModel.TryGetValue(model, out var prev);
        _usageByModel[model] = new UsageTotals(
            prev.Input + Long(usage, "inputTokens"),
            prev.Output + Long(usage, "outputTokens") + Long(usage, "thoughtTokens"),
            prev.CacheRead + Long(usage, "cachedReadTokens"),
            prev.CacheWrite + Long(usage, "cachedWriteTokens"));
    }

    private JsonArray BuildUsageModels()
    {
        if (_usageByModel.Count == 0)
        {
            return UsageModels(_model ?? UsageModelName, 0, 0, 0, 0);
        }

        var models = new JsonArray();
        foreach (var (model, totals) in _usageByModel)
        {
            models.Add(new JsonObject
            {
                ["model"] = model,
                ["costUsd"] = 0d,
                ["inputTokens"] = totals.Input,
                ["outputTokens"] = totals.Output,
                ["cacheReadTokens"] = totals.CacheRead,
                ["cacheCreationTokens"] = totals.CacheWrite
            });
        }

        return models;
    }

    private static IReadOnlyList<AcpPermissionOption> ParsePermissionOptions(JsonElement requestParams)
    {
        var list = new List<AcpPermissionOption>();
        if (requestParams.ValueKind != JsonValueKind.Object ||
            !requestParams.TryGetProperty("options", out var optionsEl) ||
            optionsEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in optionsEl.EnumerateArray())
        {
            var optionId = Str(item, "optionId");
            if (string.IsNullOrWhiteSpace(optionId))
            {
                continue;
            }

            list.Add(new AcpPermissionOption(
                optionId,
                Str(item, "name") ?? optionId,
                Str(item, "kind") ?? string.Empty));
        }

        return list;
    }

    private static bool IsAllowAlways(string kind) =>
        string.Equals(kind, "allow_always", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? ExtractToolInput(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (obj.TryGetProperty("rawInput", out var raw) && raw.ValueKind != JsonValueKind.Null && raw.ValueKind != JsonValueKind.Undefined)
        {
            return Node(raw);
        }

        if (obj.TryGetProperty("args", out var args) && args.ValueKind != JsonValueKind.Null && args.ValueKind != JsonValueKind.Undefined)
        {
            return Node(args);
        }

        return null;
    }

    private static string? ExtractContentText(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("content", out var content))
        {
            return null;
        }

        return ExtractTextFromContentNode(content);
    }

    private static string? ExtractToolOutput(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (update.TryGetProperty("content", out var content))
        {
            var fromContent = ExtractTextFromContentNode(content);
            if (!string.IsNullOrEmpty(fromContent))
            {
                return fromContent;
            }
        }

        if (update.TryGetProperty("rawOutput", out var raw) &&
            raw.ValueKind != JsonValueKind.Null &&
            raw.ValueKind != JsonValueKind.Undefined)
        {
            switch (raw.ValueKind)
            {
                case JsonValueKind.String:
                {
                    var s = raw.GetString();
                    if (!string.IsNullOrEmpty(s))
                    {
                        return s;
                    }

                    break;
                }
                case JsonValueKind.Object:
                {
                    if (Str(raw, "output") is { Length: > 0 } output)
                    {
                        return output;
                    }

                    var stdout = Str(raw, "stdout");
                    var stderr = Str(raw, "stderr");
                    if (!string.IsNullOrEmpty(stdout) || !string.IsNullOrEmpty(stderr))
                    {
                        return string.IsNullOrEmpty(stderr)
                            ? stdout
                            : string.IsNullOrEmpty(stdout) ? stderr : $"{stdout}\n{stderr}";
                    }

                    if (Str(raw, "error") is { Length: > 0 } err)
                    {
                        return err;
                    }

                    if (Str(raw, "message") is { Length: > 0 } msg)
                    {
                        return msg;
                    }

                    return raw.GetRawText();
                }
                default:
                    return raw.GetRawText();
            }
        }

        if (Str(update, "error") is { Length: > 0 } stepErr)
        {
            return stepErr;
        }

        return null;
    }

    private static string? ExtractTextFromContentNode(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                return node.GetString();
            case JsonValueKind.Object:
                if (Str(node, "text") is { } directText)
                {
                    return directText;
                }

                if (node.TryGetProperty("content", out var inner))
                {
                    return ExtractTextFromContentNode(inner);
                }

                return null;
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var item in node.EnumerateArray())
                {
                    var piece = ExtractTextFromContentNode(item);
                    if (string.IsNullOrEmpty(piece))
                    {
                        continue;
                    }

                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(piece);
                }

                return sb.Length > 0 ? sb.ToString() : null;
            }
            default:
                return null;
        }
    }
}
