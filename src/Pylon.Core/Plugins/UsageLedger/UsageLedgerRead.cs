using System.Globalization;
using System.Text.Json;

namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// One JSONL line reduced to usage numbers. Cumulative provider counters are marked
/// <see cref="UsageLedgerLine.Snapshot"/> so the caller can subtract them instead of summing.
/// The line's prompt text and any credential field are not kept. <see cref="UsageLedgerLine.ResponseKey"/>
/// lives only while one scan runs, so a response written on several lines is counted once.
/// </summary>
public readonly record struct UsageLedgerLine(
    DateTimeOffset? At,
    bool HasUsage,
    bool Snapshot,
    long Input,
    long Output,
    long? CacheRead,
    long? CacheCreate,
    string? Cwd,
    string? ResponseKey = null);

public static class UsageLedgerRead
{
    public const int MaxLineChars = 512 * 1024;
    private const int MaxResponseIdChars = 200;

    public static bool TryParse(string? line, out UsageLedgerLine parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed.Length > MaxLineChars || !trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            parsed = Parse(doc.RootElement);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static UsageLedgerLine Parse(JsonElement root)
    {
        var at = ReadTime(root);
        var cwd = ReadCwd(root);
        var totals = new List<JsonElement>();
        var usages = new List<JsonElement>();
        Collect(root, propertyName: null, totals, usages);

        if (totals.Count > 0)
        {
            var usage = ParseUsage(totals[^1]);
            return usage is null
                ? new UsageLedgerLine(at, false, true, 0, 0, null, null, cwd)
                : new UsageLedgerLine(at, true, true, usage.Value.Input, usage.Value.Output, usage.Value.CacheRead, usage.Value.CacheCreate, cwd);
        }

        if (usages.Count == 0 && HasDirectCounts(root))
        {
            usages.Add(root);
        }

        if (usages.Count == 0)
        {
            return new UsageLedgerLine(at, false, false, 0, 0, null, null, cwd);
        }

        long input = 0;
        long output = 0;
        long cacheRead = 0;
        long cacheCreate = 0;
        var readKnown = true;
        var createKnown = true;
        var any = false;
        foreach (var usage in usages)
        {
            var parsed = ParseUsage(usage);
            if (parsed is null)
            {
                continue;
            }

            any = true;
            input += parsed.Value.Input;
            output += parsed.Value.Output;
            if (parsed.Value.CacheRead is { } read)
            {
                cacheRead += read;
            }
            else
            {
                readKnown = false;
            }

            if (parsed.Value.CacheCreate is { } created)
            {
                cacheCreate += created;
            }
            else
            {
                createKnown = false;
            }
        }

        if (!any)
        {
            return new UsageLedgerLine(at, false, false, 0, 0, null, null, cwd);
        }

        return new UsageLedgerLine(
            at,
            true,
            false,
            input,
            output,
            readKnown ? cacheRead : null,
            createKnown ? cacheCreate : null,
            cwd,
            ReadResponseKey(root));
    }

    /// <summary>
    /// Claude writes one API response as several lines, one per content block, and each line repeats
    /// the same usage. A resumed session copies those lines into its new file as well. The message id
    /// and the request id say which lines are the same response. Null when the line has no message id.
    /// </summary>
    private static string? ReadResponseKey(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var messageId = id.GetString();
        if (string.IsNullOrWhiteSpace(messageId) || messageId.Length > MaxResponseIdChars)
        {
            return null;
        }

        var requestId = root.TryGetProperty("requestId", out var request) && request.ValueKind == JsonValueKind.String
            ? request.GetString()
            : null;
        if (requestId is { Length: > MaxResponseIdChars })
        {
            return null;
        }

        return messageId + "\n" + requestId;
    }

    private readonly record struct UsageNumbers(long Input, long Output, long? CacheRead, long? CacheCreate);

    private static UsageNumbers? ParseUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var input = ReadLong(usage, "input_tokens") + ReadLong(usage, "prompt_tokens");
        var output = ReadLong(usage, "output_tokens") + ReadLong(usage, "completion_tokens");
        if (output == 0 && !HasNumber(usage, "output_tokens") && !HasNumber(usage, "completion_tokens"))
        {
            output = ReadLong(usage, "reasoning_output_tokens");
        }

        long? cacheRead = null;
        if (HasNumber(usage, "cache_read_input_tokens") || HasNumber(usage, "cache_read_tokens"))
        {
            cacheRead = ReadLong(usage, "cache_read_input_tokens") + ReadLong(usage, "cache_read_tokens");
        }
        else if (HasNumber(usage, "cached_input_tokens"))
        {
            // This provider includes the cached portion inside input. Keep it beside fresh input, not twice.
            var cached = ReadLong(usage, "cached_input_tokens");
            if (input >= cached)
            {
                input -= cached;
            }

            cacheRead = cached;
        }

        long? cacheCreate = HasNumber(usage, "cache_creation_input_tokens")
            ? ReadLong(usage, "cache_creation_input_tokens")
            : null;

        if (input == 0 && output == 0 && (cacheRead ?? 0) == 0 && (cacheCreate ?? 0) == 0)
        {
            return null;
        }

        return new UsageNumbers(input, output, cacheRead, cacheCreate);
    }

    private static void Collect(JsonElement element, string? propertyName, List<JsonElement> totals, List<JsonElement> usages)
    {
        if (IsName(propertyName, "toolUseResult"))
        {
            // A sub-agent's result repeats the usage of that agent's last turn. Its own transcript already has it.
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Collect(item, propertyName, totals, usages);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (IsName(propertyName, "total_token_usage"))
        {
            totals.Add(element);
            return;
        }

        if (IsName(propertyName, "last_token_usage"))
        {
            return;
        }

        if (IsName(propertyName, "usage"))
        {
            usages.Add(element);
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                Collect(property.Value, property.Name, totals, usages);
            }
        }
    }

    private static bool HasDirectCounts(JsonElement obj) =>
        HasNumber(obj, "input_tokens") || HasNumber(obj, "prompt_tokens") ||
        HasNumber(obj, "output_tokens") || HasNumber(obj, "cache_read_tokens") ||
        HasNumber(obj, "cache_read_input_tokens");

    private static bool IsName(string? name, string expected) =>
        string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? ReadTime(JsonElement root)
    {
        foreach (var name in new[] { "timestamp", "created_at", "createdAt" })
        {
            if (root.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    /// <summary>A cwd is used only to match a registered folder, then dropped. Credential paths are not used.</summary>
    private static string? ReadCwd(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, "cwd", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String &&
                CleanCwd(property.Value.GetString()) is { } cwd)
            {
                return cwd;
            }
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && ReadCwd(property.Value) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static string? CleanCwd(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.Length > 400 || text.Any(char.IsControl))
        {
            return null;
        }

        if (text.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("://", StringComparison.Ordinal) ||
            text.Contains(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return text;
    }

    private static bool HasNumber(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number;

    private static long ReadLong(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return Math.Max(0, number);
        }

        return 0;
    }
}
