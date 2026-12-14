using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.SessionJournal;

/// <summary>
/// Wire format of the morning-briefing summary. Version 1 is the only format the core will write.
/// The document is facts (what happened, which place, quota percents). It has no tokens,
/// transcript paths, or credentials. The core validates the JSON before it is handed to a plugin.
/// </summary>
public static class SessionJournalSchema
{
    public const int Version = 1;
    public const int MaxSummaryChars = 400;
    public const int MaxSessions = 200;
    public const long MaxFileBytes = 1024 * 1024;

    public const string Done = "done";
    public const string Unfinished = "unfinished";
    public const string Waiting = "waiting";

    public const string StatusCompleted = "completed";
    public const string StatusFailed = "failed";
    public const string StatusRunning = "running";
    public const string StatusWaiting = "waiting";
    public const string StatusIdle = "idle";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> RootFields = new(StringComparer.Ordinal)
    {
        "version", "generatedAt", "day", "timeZoneId", "truncated", "counts", "sessions", "quotas"
    };

    private static readonly HashSet<string> CountFields = new(StringComparer.Ordinal)
    {
        "done", "unfinished", "waiting"
    };

    private static readonly HashSet<string> SessionFields = new(StringComparer.Ordinal)
    {
        "id", "sessionId", "worktreeId", "projectId", "placeName", "projectName", "agent",
        "state", "status", "summary", "startedAt", "lastActivityAt", "completedAt"
    };

    private static readonly HashSet<string> QuotaFields = new(StringComparer.Ordinal)
    {
        "agent", "fiveHourPercent", "sevenDayPercent", "fiveHourResetsAt", "sevenDayResetsAt", "planName"
    };

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        Done, Unfinished, Waiting
    };

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        StatusCompleted, StatusFailed, StatusRunning, StatusWaiting, StatusIdle
    };

    public static string Serialize(SessionJournalSummary summary) =>
        JsonSerializer.Serialize(summary, JsonOptions);

    /// <summary>True when <paramref name="json"/> is a version-1 summary the core is willing to publish.</summary>
    public static bool TryValidate(string json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Summary is empty.";
            return false;
        }

        if (json.Length > MaxFileBytes)
        {
            error = "Summary is larger than the allowed size.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = "Summary is not JSON: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Summary root must be an object.";
                return false;
            }

            if (ContainsSecretName(root))
            {
                error = "Summary contains a credential field.";
                return false;
            }

            if (!HasOnly(root, RootFields, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out _, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("day", out var dayEl) || dayEl.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(dayEl.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                error = "Summary day must be yyyy-MM-dd.";
                return false;
            }

            if (!TryReadText(root, "timeZoneId", required: true, max: 80, out var zone, out error) || string.IsNullOrWhiteSpace(zone))
            {
                error ??= "Summary timeZoneId is required.";
                return false;
            }

            if (!root.TryGetProperty("truncated", out var truncated) || truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "Summary truncated must be a boolean.";
                return false;
            }

            if (!root.TryGetProperty("counts", out var counts) || counts.ValueKind != JsonValueKind.Object || !HasOnly(counts, CountFields, out error))
            {
                error ??= "Summary counts are missing.";
                return false;
            }

            if (!TryCount(counts, "done", out var done, out error)
                || !TryCount(counts, "unfinished", out var unfinished, out error)
                || !TryCount(counts, "waiting", out var waiting, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Array)
            {
                error = "Summary sessions must be an array.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var actualDone = 0;
            var actualUnfinished = 0;
            var actualWaiting = 0;
            foreach (var session in sessions.EnumerateArray())
            {
                if (!TryValidateSession(session, seen, out var state, out error))
                {
                    return false;
                }

                switch (state)
                {
                    case Done: actualDone++; break;
                    case Unfinished: actualUnfinished++; break;
                    case Waiting: actualWaiting++; break;
                }
            }

            if (done != actualDone || unfinished != actualUnfinished || waiting != actualWaiting)
            {
                error = "Summary counts do not match the sessions.";
                return false;
            }

            if (!root.TryGetProperty("quotas", out var quotas) || quotas.ValueKind != JsonValueKind.Array)
            {
                error = "Summary quotas must be an array.";
                return false;
            }

            foreach (var quota in quotas.EnumerateArray())
            {
                if (!TryValidateQuota(quota, out error))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static bool TryValidateSession(JsonElement session, HashSet<string> seen, out string? state, out string? error)
    {
        state = "";
        error = null;
        if (session.ValueKind != JsonValueKind.Object || !HasOnly(session, SessionFields, out error))
        {
            error ??= "A session must be an object.";
            return false;
        }

        if (!TryReadText(session, "id", required: true, max: 180, out var id, out error) || string.IsNullOrWhiteSpace(id))
        {
            error ??= "A session id is required.";
            return false;
        }

        if (id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal) || id.Any(char.IsControl))
        {
            error = "A session id cannot be a path.";
            return false;
        }

        if (!seen.Add(id))
        {
            error = "Session ids must be unique.";
            return false;
        }

        if (!TryNullableText(session, "sessionId", 180, out error)
            || !TryNullableText(session, "worktreeId", 80, out error)
            || !TryNullableText(session, "projectId", 80, out error))
        {
            return false;
        }

        var worktreeId = ReadString(session, "worktreeId");
        var projectId = ReadString(session, "projectId");
        if (string.IsNullOrWhiteSpace(worktreeId) && string.IsNullOrWhiteSpace(projectId))
        {
            error = "A session needs a worktree or a project.";
            return false;
        }

        if (!TryReadText(session, "placeName", required: true, max: 120, out var place, out error) || string.IsNullOrWhiteSpace(place)
            || !TryReadText(session, "projectName", required: true, max: 120, out _, out error)
            || !TryReadText(session, "agent", required: true, max: 40, out _, out error)
            || !TryReadText(session, "state", required: true, max: 20, out state, out error)
            || !TryReadText(session, "status", required: true, max: 20, out var status, out error)
            || !TryReadText(session, "summary", required: true, max: 500, out _, out error))
        {
            return false;
        }

        if (!States.Contains(state!))
        {
            error = "Session state must be done, unfinished, or waiting.";
            return false;
        }

        if (!Statuses.Contains(status!))
        {
            error = "Session status is not a hook status the journal knows.";
            return false;
        }

        if (!TryReadTimestamp(session, "startedAt", required: true, out _, out error)
            || !TryReadTimestamp(session, "lastActivityAt", required: true, out _, out error)
            || !TryReadTimestamp(session, "completedAt", required: false, out _, out error))
        {
            return false;
        }

        return true;
    }

    private static bool TryValidateQuota(JsonElement quota, out string? error)
    {
        error = null;
        if (quota.ValueKind != JsonValueKind.Object || !HasOnly(quota, QuotaFields, out error))
        {
            error ??= "A quota must be an object.";
            return false;
        }

        if (!TryReadText(quota, "agent", required: true, max: 40, out var agent, out error) || string.IsNullOrWhiteSpace(agent))
        {
            error ??= "A quota needs an agent name.";
            return false;
        }

        if (!TryPercent(quota, "fiveHourPercent", out error) || !TryPercent(quota, "sevenDayPercent", out error))
        {
            return false;
        }

        if (!TryReadTimestamp(quota, "fiveHourResetsAt", required: false, out _, out error)
            || !TryReadTimestamp(quota, "sevenDayResetsAt", required: false, out _, out error)
            || !TryNullableText(quota, "planName", 40, out error))
        {
            return false;
        }

        return true;
    }

    private static bool TryPercent(JsonElement obj, string name, out string? error)
    {
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null)
        {
            return value.ValueKind is JsonValueKind.Null || Missing(name, out error);
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || number < 0 || number > 100)
        {
            error = name + " must be a percent from 0 to 100, or null.";
            return false;
        }

        return true;
    }

    private static bool TryCount(JsonElement obj, string name, out int count, out string? error)
    {
        count = 0;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out count) || count < 0)
        {
            error = "Count " + name + " must be a non-negative integer.";
            return false;
        }

        return true;
    }

    private static bool TryReadTimestamp(JsonElement obj, string name, bool required, out DateTimeOffset? timestamp, out string? error)
    {
        timestamp = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            return Missing(name, out error);
        }

        if (value.ValueKind is JsonValueKind.Null)
        {
            if (required)
            {
                error = name + " is required.";
                return false;
            }

            return true;
        }

        if (value.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            error = name + " must be an ISO-8601 timestamp.";
            return false;
        }

        timestamp = parsed;
        return true;
    }

    private static bool TryReadText(JsonElement obj, string name, bool required, int max, out string? text, out string? error)
    {
        text = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            return Missing(name, out error);
        }

        if (value.ValueKind is JsonValueKind.Null)
        {
            if (required)
            {
                error = name + " is required.";
                return false;
            }

            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = name + " must be a string.";
            return false;
        }

        text = value.GetString() ?? "";
        if (text.Length > max)
        {
            error = name + " is too long.";
            return false;
        }

        return true;
    }

    private static bool TryNullableText(JsonElement obj, string name, int max, out string? error)
    {
        return TryReadText(obj, name, required: false, max, out _, out error);
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool HasOnly(JsonElement obj, HashSet<string> allowed, out string? error)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = "Unknown summary field '" + property.Name + "'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool Missing(string name, out string? error)
    {
        error = "Missing summary field '" + name + "'.";
        return false;
    }

    private static bool ContainsSecretName(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSecretName(property.Name) || ContainsSecretName(property.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsSecretName(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>Property names only. A summary sentence may still mention the word "token".</summary>
    public static bool IsSecretName(string name)
    {
        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return compact.Contains("token", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("password", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("authorization", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("apikey", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record SessionJournalSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    string Day,
    string TimeZoneId,
    bool Truncated,
    SessionJournalCounts Counts,
    IReadOnlyList<SessionJournalSession> Sessions,
    IReadOnlyList<SessionJournalQuota> Quotas);

public sealed record SessionJournalCounts(int Done, int Unfinished, int Waiting);

/// <summary>One session row in the summary. <see cref="State"/> is the briefing bucket; <see cref="Status"/> is the hook status.</summary>
public sealed record SessionJournalSession(
    string Id,
    string? SessionId,
    string? WorktreeId,
    string? ProjectId,
    string PlaceName,
    string ProjectName,
    string Agent,
    string State,
    string Status,
    string Summary,
    DateTimeOffset StartedAt,
    DateTimeOffset LastActivityAt,
    DateTimeOffset? CompletedAt);

/// <summary>Quota usage with the numbers a person reads. No access token and no credential path.</summary>
public sealed record SessionJournalQuota(
    string Agent,
    double? FiveHourPercent,
    double? SevenDayPercent,
    DateTimeOffset? FiveHourResetsAt,
    DateTimeOffset? SevenDayResetsAt,
    string? PlanName);
