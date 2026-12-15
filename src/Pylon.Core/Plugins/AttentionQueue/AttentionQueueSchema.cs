using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.SessionJournal;

namespace Pylon.Core.Plugins.AttentionQueue;

/// <summary>The three states the card shows. The plugin does not invent a fourth.</summary>
public static class AttentionQueueKinds
{
    /// <summary>
    /// The latest waiting hook was <c>blocked</c>. That is the only event that means a permission stop.
    /// Claude Code's permission prompt arrives under that name (see <see cref="AgentRunRules.BlockedEvent"/>).
    /// </summary>
    public const string Permission = "permission";

    /// <summary>Waiting on the person, and the hook did not say <c>blocked</c>.</summary>
    public const string Input = "input";

    /// <summary>The run finished (or failed) and <c>RunNeedsReview</c> is still set.</summary>
    public const string Unseen = "unseen";

    public static readonly string[] All = [Permission, Input, Unseen];
}

/// <summary>
/// One live run the queue may show. Paths stay in the shell. This record has none, so a summary
/// built from it cannot leak an account name through a folder.
/// </summary>
public sealed record AttentionQueueSource(
    string? WorktreeId,
    string? ProjectId,
    string PlaceName,
    string ProjectName,
    string? SessionId,
    AgentType? Agent,
    WorktreeRunStatus Status,
    bool NeedsReview,
    string? Summary,
    DateTimeOffset? CompletedAt);

/// <summary>
/// Wire format of the attention-queue summary. Version 1 is the only format the core will write.
/// The document is a short queue: where, which agent, which of the three states, and one masked line.
/// It has no paths, tokens, transcripts, or full commands. The core validates it before a plugin sees it.
/// </summary>
public static class AttentionQueueSchema
{
    public const int Version = 1;
    public const int MaxItems = 200;
    public const int MaxSummaryChars = 160;
    public const int MaxNameChars = 120;
    public const int MaxAgentChars = 40;
    public const int MaxIdChars = 180;
    public const int MaxPlaceIdChars = 80;
    public const long MaxFileBytes = 1024 * 1024;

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
        "version", "generatedAt", "truncated", "counts", "items"
    };

    private static readonly HashSet<string> CountFields = new(StringComparer.Ordinal)
    {
        "waiting", "unseen"
    };

    private static readonly HashSet<string> ItemFields = new(StringComparer.Ordinal)
    {
        "id", "worktreeId", "projectId", "projectName", "placeName", "agent", "kind", "summary", "since"
    };

    public static string Serialize(AttentionQueueSummary summary) =>
        JsonSerializer.Serialize(summary, JsonOptions);

    public static bool TryValidate(string json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Summary is empty.";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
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

            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out _, out error))
            {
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

            if (!TryCount(counts, "waiting", out var waiting, out error) ||
                !TryCount(counts, "unseen", out var unseen, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                error = "Summary items must be an array.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var actualWaiting = 0;
            var actualUnseen = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (!TryValidateItem(item, seen, out var kind, out error))
                {
                    return false;
                }

                if (kind == AttentionQueueKinds.Unseen)
                {
                    actualUnseen++;
                }
                else
                {
                    actualWaiting++;
                }
            }

            if (waiting != actualWaiting || unseen != actualUnseen)
            {
                error = "Summary counts do not match the items.";
                return false;
            }

            if (actualWaiting + actualUnseen > MaxItems)
            {
                error = "Summary has too many items.";
                return false;
            }

            return true;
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

    public static AttentionQueueSummary Build(
        IEnumerable<AttentionQueueSource> runs,
        IEnumerable<HookTrackingRecord> records,
        DateTimeOffset generatedAt)
    {
        var byKey = records
            .Where(record => !string.IsNullOrWhiteSpace(record.SessionKey))
            .GroupBy(record => record.SessionKey, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(record => record.At).ToList(),
                StringComparer.Ordinal);

        // Several terminals can run agents in one folder, and the folder's status is the most urgent of them.
        // So a wait is read from every hook of the folder, not only from the session that reported last.
        var byPlace = records
            .Where(record => PlaceKey(record.WorktreeId, record.ProjectId).Length > 0)
            .GroupBy(record => PlaceKey(record.WorktreeId, record.ProjectId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(record => record.At).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var drafts = new List<Draft>();
        foreach (var run in runs)
        {
            if (TryDraft(run, byKey, byPlace, out var draft))
            {
                drafts.Add(draft);
            }
        }

        var ordered = drafts
            .GroupBy(draft => draft.Id, StringComparer.Ordinal)
            .Select(group => group
                .OrderBy(draft => KindRank(draft.Kind))
                .ThenBy(draft => draft.Since ?? DateTimeOffset.MaxValue)
                .First())
            .OrderBy(draft => draft.Since.HasValue ? 0 : 1)
            .ThenBy(draft => draft.Since ?? DateTimeOffset.MaxValue)
            .ThenBy(draft => draft.Id, StringComparer.Ordinal)
            .ToList();

        var truncated = ordered.Count > MaxItems;
        var kept = truncated ? ordered.Take(MaxItems).ToList() : ordered;
        var summary = ToSummary(kept, truncated, generatedAt);
        var json = Serialize(summary);
        while (kept.Count > 0 && Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            kept.RemoveAt(kept.Count - 1);
            truncated = true;
            summary = ToSummary(kept, true, generatedAt);
            json = Serialize(summary);
        }

        return summary;
    }

    /// <summary>
    /// The wait that is still in force in one folder: the waiting hook that labels it, and when that wait started.
    /// <paramref name="ordered"/> holds every hook of the folder, oldest first. A record's status is the folder's
    /// status after that hook, which is the most urgent of its terminals. So a session that asked and has not
    /// reported since is still waiting, even when another session in the same folder reported later.
    /// A hook that leaves the folder running, finished, or idle ends every wait. An older <c>blocked</c> does not
    /// keep labeling a new wait. With two sessions waiting, a <c>blocked</c> one wins, then the older one.
    /// </summary>
    public static (HookTrackingRecord? Hook, DateTimeOffset? Since) CurrentWait(IReadOnlyList<HookTrackingRecord> ordered)
    {
        var waiters = new Dictionary<string, (HookTrackingRecord Hook, DateTimeOffset Since)>(StringComparer.Ordinal);
        foreach (var record in ordered)
        {
            if (record.Status == SessionJournalSchema.StatusWaiting)
            {
                if (IsWaitEvent(record.Event))
                {
                    var since = waiters.TryGetValue(record.SessionKey, out var earlier) ? earlier.Since : record.At;
                    waiters[record.SessionKey] = (record, since);
                }
                else
                {
                    // This session moved on. The folder is still waiting because of another one.
                    waiters.Remove(record.SessionKey);
                }
            }
            else if (record.Status is SessionJournalSchema.StatusRunning
                or SessionJournalSchema.StatusCompleted
                or SessionJournalSchema.StatusFailed
                or SessionJournalSchema.StatusIdle)
            {
                waiters.Clear();
            }
        }

        if (waiters.Count == 0)
        {
            return (null, null);
        }

        var first = waiters.Values
            .OrderBy(waiter => IsBlocked(waiter.Hook.Event) ? 0 : 1)
            .ThenBy(waiter => waiter.Since)
            .First();
        return (first.Hook, first.Since);
    }

    private static bool IsWaitEvent(string? evt) =>
        AgentRunRules.NextStatus(AgentRunRules.NormalizeEvent(evt), WorktreeRunStatus.Idle) == WorktreeRunStatus.Waiting;

    private static bool IsBlocked(string? evt) =>
        string.Equals(evt, AgentRunRules.BlockedEvent, StringComparison.OrdinalIgnoreCase);

    private static string PlaceKey(string? worktreeId, string? projectId) =>
        !string.IsNullOrWhiteSpace(worktreeId) ? "w:" + worktreeId.Trim()
        : !string.IsNullOrWhiteSpace(projectId) ? "p:" + projectId.Trim()
        : "";

    private static bool TryDraft(
        AttentionQueueSource run,
        Dictionary<string, List<HookTrackingRecord>> byKey,
        Dictionary<string, List<HookTrackingRecord>> byPlace,
        out Draft draft)
    {
        draft = null!;
        var key = HookTracking.SessionKey(run.SessionId, run.WorktreeId, run.ProjectId);
        if (key.Length == 0)
        {
            return false;
        }

        if (!IsSafePlaceId(run.WorktreeId, required: false) || !IsSafePlaceId(run.ProjectId, required: false))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(run.WorktreeId) && string.IsNullOrWhiteSpace(run.ProjectId))
        {
            return false;
        }

        byKey.TryGetValue(key, out var history);
        history ??= [];
        string kind;
        DateTimeOffset? since;
        var liveSummary = run.Summary;
        var failed = run.Status == WorktreeRunStatus.Failed;
        if (run.Status == WorktreeRunStatus.Waiting)
        {
            byPlace.TryGetValue(PlaceKey(run.WorktreeId, run.ProjectId), out var placeHistory);
            var (hook, waitSince) = CurrentWait(placeHistory ?? []);
            kind = IsBlocked(hook?.Event)
                ? AttentionQueueKinds.Permission
                : AttentionQueueKinds.Input;
            since = waitSince;
            if (hook is not null && !string.Equals(hook.SessionKey, key, StringComparison.Ordinal))
            {
                // Another terminal in the folder reported after the one that is waiting.
                // The line shown is the waiting session's own, not the later one.
                liveSummary = hook.Summary;
                history = byKey.TryGetValue(hook.SessionKey, out var waiterHistory) ? waiterHistory : [];
            }
        }
        else if (run.NeedsReview && AgentReviewRules.IsDone(run.Status))
        {
            kind = AttentionQueueKinds.Unseen;
            since = run.CompletedAt ?? history.LastOrDefault(record =>
                record.Status is SessionJournalSchema.StatusCompleted or SessionJournalSchema.StatusFailed)?.At;
        }
        else
        {
            return false;
        }

        var rawSummary = FirstSummary(liveSummary, history);
        draft = new Draft(
            key,
            NullIfBlank(run.WorktreeId),
            NullIfBlank(run.ProjectId),
            AttentionQueueText.DisplayName(run.PlaceName, "작업"),
            AttentionQueueText.DisplayName(run.ProjectName, "프로젝트"),
            AgentLabel(run.Agent),
            kind,
            AttentionQueueText.MaskSummary(rawSummary, kind, failed),
            since);
        return true;
    }

    private static string? FirstSummary(string? live, List<HookTrackingRecord> history)
    {
        if (!string.IsNullOrWhiteSpace(live))
        {
            return live;
        }

        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(history[i].Summary))
            {
                return history[i].Summary;
            }
        }

        return null;
    }

    private static AttentionQueueSummary ToSummary(List<Draft> rows, bool truncated, DateTimeOffset generatedAt)
    {
        var items = rows.Select(row => new AttentionQueueItem(
            row.Id,
            row.WorktreeId,
            row.ProjectId,
            row.ProjectName,
            row.PlaceName,
            row.Agent,
            row.Kind,
            row.Summary,
            row.Since)).ToList();
        return new AttentionQueueSummary(
            Version,
            generatedAt,
            truncated,
            new AttentionQueueCounts(
                items.Count(item => item.Kind != AttentionQueueKinds.Unseen),
                items.Count(item => item.Kind == AttentionQueueKinds.Unseen)),
            items);
    }

    private static string AgentLabel(AgentType? agent)
    {
        if (agent is not { } known)
        {
            return "";
        }

        var badge = AgentTypeMetadata.ToBadgeText(known);
        if (badge.Length > MaxAgentChars || badge.Contains('/') || badge.Contains('\\') || AttentionQueueText.LooksSensitive(badge))
        {
            return "";
        }

        return badge;
    }

    private static int KindRank(string kind) => kind switch
    {
        AttentionQueueKinds.Permission => 0,
        AttentionQueueKinds.Input => 1,
        _ => 2
    };

    private static bool TryValidateItem(JsonElement item, HashSet<string> seen, out string? kind, out string? error)
    {
        kind = null;
        error = null;
        if (item.ValueKind != JsonValueKind.Object || !HasOnly(item, ItemFields, out error))
        {
            error ??= "An item must be an object.";
            return false;
        }

        if (!TryReadText(item, "id", required: true, max: MaxIdChars, out var id, out error) || !IsItemId(id))
        {
            error ??= "An item id cannot be a path.";
            return false;
        }

        if (!seen.Add(id!))
        {
            error = "Item ids must be unique.";
            return false;
        }

        if (!TryNullableText(item, "worktreeId", MaxPlaceIdChars, out var worktreeId, out error) ||
            !TryNullableText(item, "projectId", MaxPlaceIdChars, out var projectId, out error))
        {
            return false;
        }

        if (worktreeId is not null && !IsSafePlaceId(worktreeId, required: true))
        {
            error = "A worktree id cannot be a path.";
            return false;
        }

        if (projectId is not null && !IsSafePlaceId(projectId, required: true))
        {
            error = "A project id cannot be a path.";
            return false;
        }

        if (worktreeId is null && projectId is null)
        {
            error = "An item needs a worktree id or a project id.";
            return false;
        }

        if (!TryReadText(item, "projectName", required: true, max: MaxNameChars, out var projectName, out error) ||
            !TryReadText(item, "placeName", required: true, max: MaxNameChars, out var placeName, out error) ||
            !TryReadText(item, "agent", required: true, max: MaxAgentChars, out var agent, out error) ||
            !TryReadText(item, "kind", required: true, max: 20, out kind, out error) ||
            !TryReadText(item, "summary", required: true, max: MaxSummaryChars, out var summary, out error) ||
            !TryReadTimestamp(item, "since", required: false, out _, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(placeName) || string.IsNullOrWhiteSpace(summary))
        {
            error = "An item needs a name and a summary.";
            return false;
        }

        if (projectName!.Contains('/') || projectName.Contains('\\') || placeName!.Contains('/') || placeName.Contains('\\') ||
            agent!.Contains('/') || agent.Contains('\\'))
        {
            error = "A name cannot be a path.";
            return false;
        }

        if (!AttentionQueueKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            error = "Item kind is not one this card knows.";
            return false;
        }

        if (AttentionQueueText.LooksSensitive(projectName) || AttentionQueueText.LooksSensitive(placeName) ||
            AttentionQueueText.LooksSensitive(agent) || AttentionQueueText.LooksSensitive(summary))
        {
            error = "An item still contains a path or a credential.";
            return false;
        }

        return true;
    }

    public static bool IsItemId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.Length <= MaxIdChars
        && !id.Contains('/')
        && !id.Contains('\\')
        && !id.Contains("..", StringComparison.Ordinal)
        && !id.Any(char.IsControl);

    private static bool IsSafePlaceId(string? id, bool required)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return !required;
        }

        return id.Length <= MaxPlaceIdChars
            && !id.Contains('/')
            && !id.Contains('\\')
            && !id.Contains("..", StringComparison.Ordinal)
            && !id.Any(char.IsControl);
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
            error = "Missing summary field '" + name + "'.";
            return false;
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

        if (value.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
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
            error = "Missing summary field '" + name + "'.";
            return false;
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
        if (text.Length > max || text.Any(char.IsControl))
        {
            error = name + " is too long.";
            return false;
        }

        return true;
    }

    private static bool TryNullableText(JsonElement obj, string name, int max, out string? text, out string? error)
    {
        text = null;
        error = null;
        if (!TryReadText(obj, name, required: false, max, out var raw, out error))
        {
            return false;
        }

        text = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        return true;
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

    private sealed record Draft(
        string Id,
        string? WorktreeId,
        string? ProjectId,
        string PlaceName,
        string ProjectName,
        string Agent,
        string Kind,
        string Summary,
        DateTimeOffset? Since);
}

/// <summary>
/// Turns a hook sentence into the one line the card may show.
/// Credential-shaped tokens and home-directory paths are replaced. A sentence that is only those
/// replacements becomes a fixed status line, so a command is not forwarded piece by piece.
/// The word "token" with no value attached is left alone.
/// </summary>
public static partial class AttentionQueueText
{
    public static string DisplayName(string? name, string fallback)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            trimmed = trimmed.TrimEnd('/', '\\');
            var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            trimmed = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        }

        trimmed = new string(trimmed.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (trimmed.Length == 0 || trimmed.Contains("..", StringComparison.Ordinal) || LooksSensitive(trimmed))
        {
            trimmed = fallback;
        }

        return trimmed.Length <= AttentionQueueSchema.MaxNameChars
            ? trimmed
            : trimmed[..AttentionQueueSchema.MaxNameChars];
    }

    private const int MaxMaskPasses = 4;

    public static string MaskSummary(string? raw, string kind, bool failed)
    {
        var line = OneLine(raw);

        // One pass can uncover a match for an earlier pattern: "AKIA…./run.sh" becomes "[redacted]./run.sh",
        // and only then does "./run.sh" start like a path. So the passes repeat until nothing changes.
        for (var pass = 0; pass < MaxMaskPasses && line.Length > 0; pass++)
        {
            var masked = MaskOnce(line);
            if (string.Equals(masked, line, StringComparison.Ordinal))
            {
                break;
            }

            line = masked;
        }

        if (line.Length == 0 || IsOnlyMarker(line))
        {
            return Fallback(kind, failed);
        }

        if (line.Length > AttentionQueueSchema.MaxSummaryChars)
        {
            line = line[..(AttentionQueueSchema.MaxSummaryChars - 1)].TrimEnd() + "…";
        }

        // The validator refuses the whole summary when one line still looks sensitive, and the card would
        // then keep its old rows. A line that could not be cleaned becomes the fixed status line instead.
        return LooksSensitive(line) ? Fallback(kind, failed) : line;
    }

    private static string MaskOnce(string line)
    {
        line = HomePath().Replace(line, "[path]");
        line = TildePath().Replace(line, "[path]");
        line = Jwt().Replace(line, "[redacted]");
        line = UrlCredential().Replace(line, "[redacted]@");
        line = PrefixedSecret().Replace(line, "[redacted]");
        line = Bearer().Replace(line, "[redacted]");
        line = Assignment().Replace(line, "[redacted]");
        line = LongToken().Replace(line, "[redacted]");
        return Regex.Replace(line, @"[ ]{2,}", " ").Trim();
    }

    public static bool LooksSensitive(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        return HomePath().IsMatch(text)
            || TildePath().IsMatch(text)
            || Jwt().IsMatch(text)
            || UrlCredential().IsMatch(text)
            || PrefixedSecret().IsMatch(text)
            || Bearer().IsMatch(text)
            || Assignment().IsMatch(text)
            || LongToken().IsMatch(text);
    }

    private static string Fallback(string kind, bool failed) => kind switch
    {
        AttentionQueueKinds.Permission => "권한 확인을 기다리고 있습니다.",
        AttentionQueueKinds.Unseen when failed => "실패로 끝났지만 아직 확인하지 않았습니다.",
        AttentionQueueKinds.Unseen => "끝났지만 아직 확인하지 않았습니다.",
        _ => "입력을 기다리고 있습니다."
    };

    private static string OneLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var chars = raw.Trim().Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray();
        return Regex.Replace(new string(chars), @"[ ]{2,}", " ").Trim();
    }

    private static bool IsOnlyMarker(string line)
    {
        var stripped = line.Replace("[path]", "", StringComparison.Ordinal)
            .Replace("[redacted]", "", StringComparison.Ordinal)
            .Trim();
        return stripped.Length == 0;
    }

    [GeneratedRegex(@"(?i)(?:[A-Za-z]:\\(?:Users|Documents and Settings)\\[^\s]+|\\\\[^\s\\]+\\[^\s]+|(?:/home|/Users|/root)/[^\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex HomePath();

    [GeneratedRegex(@"(?:~[/\\][^\s]+|(?<!\w)\.{1,2}[/\\][^\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TildePath();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex Jwt();

    // user:password@ in a URL, as in a git remote.
    [GeneratedRegex(@"(?<=://)[^\s/:@]+:[^\s/@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredential();

    // The lookbehind is ASCII on purpose. \b treats Hangul as a word character, so a token glued to
    // Korean text ("토큰ghp_…") would have no boundary.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:gh[pousr]_|github_pat_|glpat-|sk-|xox[baprs]-|AKIA)[A-Za-z0-9_\-]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedSecret();

    [GeneratedRegex(@"(?i)\bbearer\s+\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    // The keyword may sit inside a longer name (GH_TOKEN, client_secret, accessToken, SECRET_KEY).
    // The value may be quoted, or carry an auth scheme ("Authorization: Basic …").
    [GeneratedRegex(
        @"(?i)[A-Za-z0-9_.-]{0,64}(?:token|secret|password|passwd|api[_-]?key|authorization|credential)[A-Za-z0-9_.-]{0,64}[""']?\s*[:=]\s*(?:(?:bearer|basic)\s+)?(?:""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex Assignment();

    // ASCII boundaries, for the same reason as above: "…<64 hex>를" must still end the token.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?=[A-Za-z0-9_])[A-Za-z0-9+/_-]{48,}(?<=[A-Za-z0-9_])(?![A-Za-z0-9_])={0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex LongToken();
}

public sealed record AttentionQueueSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    bool Truncated,
    AttentionQueueCounts Counts,
    IReadOnlyList<AttentionQueueItem> Items);

public sealed record AttentionQueueCounts(int Waiting, int Unseen);

public sealed record AttentionQueueItem(
    string Id,
    string? WorktreeId,
    string? ProjectId,
    string ProjectName,
    string PlaceName,
    string Agent,
    string Kind,
    string Summary,
    DateTimeOffset? Since);
