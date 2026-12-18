using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pylon.Core.Chat;

/// <summary>agy / grok 번역기가 함께 쓰는 화면 이벤트 도우미.</summary>
internal static class ChatEvents
{
    public const int MaxResultChars = 20_000;

    public static JsonObject Evt(string type, params (string Key, object? Value)[] fields)
    {
        var obj = new JsonObject { ["type"] = type };
        foreach (var (key, value) in fields)
        {
            obj[key] = value switch
            {
                null => null,
                string s => JsonValue.Create(s),
                bool b => JsonValue.Create(b),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                double d => JsonValue.Create(d),
                JsonNode n => n,
                _ => JsonValue.Create(value.ToString())
            };
        }

        return obj;
    }

    public static string Truncate(string text) =>
        text.Length <= MaxResultChars ? text : text[..MaxResultChars] + "\n… (이후 생략)";

    public static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static long Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var l)
            ? l
            : 0;

    public static double? Double(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var d)
            ? d
            : null;

    public static JsonNode? Node(JsonElement element) => JsonNode.Parse(element.GetRawText());

    /// <summary>
    /// 사용량 집계(ClaudeUsageTracker)가 읽는 모양의 모델별 누적값 한 개.
    /// 비용은 CLI 가 주지 않으므로 0 이다.
    /// </summary>
    public static JsonArray UsageModels(string model, long input, long output, long cacheRead, long cacheWrite) =>
        new()
        {
            new JsonObject
            {
                ["model"] = model,
                ["costUsd"] = 0d,
                ["inputTokens"] = input,
                ["outputTokens"] = output,
                ["cacheReadTokens"] = cacheRead,
                ["cacheCreationTokens"] = cacheWrite
            }
        };
}
