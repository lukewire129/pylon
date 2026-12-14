using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>
/// Wire format of the worktree-hygiene summary. Version 1 is the only format the core will write.
/// The document is facts the card can render. It has no paths, tokens, or file contents.
/// The core validates it before a plugin is allowed to see it.
/// </summary>
public static class WorktreeHygieneSchema
{
    public const int Version = 1;
    public const int MaxWorktrees = 200;
    public const int MaxProjectNameChars = 120;
    public const int MaxBranchChars = 200;
    public const long MaxFileBytes = 1024 * 1024;

    public static readonly string[] KnownBases = ["main", "master", "origin/main", "origin/master"];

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
        "version", "generatedAt", "truncated", "totals", "worktrees"
    };

    private static readonly HashSet<string> TotalFields = new(StringComparer.Ordinal)
    {
        "worktreeCount", "candidateCount", "reclaimableBytes"
    };

    private static readonly HashSet<string> RowFields = new(StringComparer.Ordinal)
    {
        "id", "projectId", "projectName", "branch", "grade", "action", "reasons",
        "isMain", "folderMissing", "locked", "isOpen", "isRunning",
        "uncommittedCount", "unpushedCount", "merged", "baseBranch",
        "sizeBytes", "sizeMeasuredAt", "lastActivityAt"
    };

    public static string Serialize(WorktreeHygieneSummary summary) =>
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

            if (!root.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object || !HasOnly(totals, TotalFields, out error))
            {
                error ??= "Summary totals are missing.";
                return false;
            }

            if (!TryCount(totals, "worktreeCount", out var worktreeCount, out error) ||
                !TryCount(totals, "candidateCount", out var candidateCount, out error) ||
                !TryLong(totals, "reclaimableBytes", out var reclaimable, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("worktrees", out var worktrees) || worktrees.ValueKind != JsonValueKind.Array)
            {
                error = "Summary worktrees must be an array.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = 0;
            var candidates = 0;
            long reclaimableSum = 0;
            foreach (var row in worktrees.EnumerateArray())
            {
                if (!TryValidateRow(row, seen, out var action, out var size, out error))
                {
                    return false;
                }

                rows++;
                if (action is WorktreeHygieneActions.Remove or WorktreeHygieneActions.Prune)
                {
                    candidates++;
                }

                if (action == WorktreeHygieneActions.Remove && size is { } bytes)
                {
                    reclaimableSum += bytes;
                }
            }

            if (rows != worktreeCount || candidates != candidateCount || reclaimableSum != reclaimable)
            {
                error = "Summary totals do not match the worktrees.";
                return false;
            }

            if (rows > MaxWorktrees)
            {
                error = "Summary has too many worktrees.";
                return false;
            }

            return true;
        }
    }

    /// <summary>Property names only. A branch name may still contain the word "token".</summary>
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

    private static bool TryValidateRow(JsonElement row, HashSet<string> seen, out string? action, out long? size, out string? error)
    {
        action = null;
        size = null;
        error = null;
        if (row.ValueKind != JsonValueKind.Object || !HasOnly(row, RowFields, out error))
        {
            error ??= "A worktree must be an object.";
            return false;
        }

        if (!TryReadText(row, "id", required: true, max: 32, out var id, out error) || !WorktreeHygieneRules.IsId(id))
        {
            error ??= "A worktree id is not a hygiene id.";
            return false;
        }

        if (!seen.Add(id!))
        {
            error = "Worktree ids must be unique.";
            return false;
        }

        if (!TryReadText(row, "projectId", required: true, max: 80, out var projectId, out error) ||
            string.IsNullOrWhiteSpace(projectId) || projectId.Contains('/') || projectId.Contains('\\') || projectId.Contains("..", StringComparison.Ordinal))
        {
            error ??= "A worktree projectId cannot be a path.";
            return false;
        }

        if (!TryReadText(row, "projectName", required: true, max: MaxProjectNameChars, out var projectName, out error) ||
            string.IsNullOrWhiteSpace(projectName) ||
            !TryReadText(row, "branch", required: true, max: MaxBranchChars, out var branch, out error) ||
            branch is null)
        {
            return false;
        }

        if (projectName!.Contains('/') || projectName.Contains('\\'))
        {
            error = "A project name cannot be a path.";
            return false;
        }

        if (!TryReadText(row, "grade", required: true, max: 20, out var grade, out error) ||
            !TryReadText(row, "action", required: true, max: 20, out action, out error))
        {
            return false;
        }

        if (grade is not (WorktreeHygieneGrades.Safe or WorktreeHygieneGrades.Caution or WorktreeHygieneGrades.Blocked))
        {
            error = "Worktree grade is not one this card knows.";
            return false;
        }

        if (action is not (WorktreeHygieneActions.Remove or WorktreeHygieneActions.Prune or WorktreeHygieneActions.None))
        {
            error = "Worktree action is not one this card knows.";
            return false;
        }

        if (!TryReadReasons(row, out var reasons, out error) ||
            !TryBool(row, "isMain", out var isMain, out error) ||
            !TryBool(row, "folderMissing", out var folderMissing, out error) ||
            !TryBool(row, "locked", out var locked, out error) ||
            !TryBool(row, "isOpen", out var isOpen, out error) ||
            !TryBool(row, "isRunning", out var isRunning, out error) ||
            !TryOptionalCount(row, "uncommittedCount", out var uncommitted, out error) ||
            !TryOptionalCount(row, "unpushedCount", out var unpushed, out error) ||
            !TryBool(row, "merged", out var merged, out error) ||
            !TryReadText(row, "baseBranch", required: false, max: 40, out var baseBranch, out error) ||
            !TryOptionalLong(row, "sizeBytes", out size, out error) ||
            !TryReadTimestamp(row, "sizeMeasuredAt", required: false, out _, out error) ||
            !TryReadTimestamp(row, "lastActivityAt", required: false, out _, out error))
        {
            return false;
        }

        if (baseBranch is not null && !KnownBases.Contains(baseBranch, StringComparer.Ordinal))
        {
            error = "baseBranch must be a local default branch the core compared.";
            return false;
        }

        if (merged && baseBranch is null)
        {
            error = "A merged worktree needs the branch it was compared with.";
            return false;
        }

        if (size is null && row.TryGetProperty("sizeMeasuredAt", out var measured) && measured.ValueKind != JsonValueKind.Null)
        {
            error = "sizeMeasuredAt requires sizeBytes.";
            return false;
        }

        // The published grade has to be the one Decide would produce from these same facts.
        // A row cannot call itself safe while also saying it is the main checkout.
        var snapshot = new WorktreeHygieneSnapshot(
            id!,
            projectId!,
            projectName,
            RepositoryPath: "/hygiene-repo",
            WorktreePath: isMain ? "/hygiene-repo" : "/hygiene-repo/wt",
            RegisteredWorktreeId: null,
            branch!,
            BranchRef: null,
            HeadSha: null,
            isMain,
            FolderExists: !folderMissing,
            locked,
            uncommitted,
            unpushed,
            Merged: merged && baseBranch is not null,
            MergeKnown: baseBranch is not null,
            baseBranch,
            isOpen,
            isRunning,
            size,
            SizeMeasuredAt: null,
            LastActivityAt: null,
            Unlisted: reasons.Contains(WorktreeHygieneReasons.Unlisted, StringComparer.Ordinal));
        var verdict = WorktreeHygieneRules.Decide(snapshot);
        if (verdict.Grade != grade || verdict.Action != action || !verdict.Reasons.SequenceEqual(reasons))
        {
            error = "Worktree grade does not match its facts.";
            return false;
        }

        return true;
    }

    private static bool TryReadReasons(JsonElement row, out List<string> reasons, out string? error)
    {
        reasons = [];
        error = null;
        if (!row.TryGetProperty("reasons", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            error = "Worktree reasons must be an array.";
            return false;
        }

        foreach (var reason in value.EnumerateArray())
        {
            if (reason.ValueKind != JsonValueKind.String)
            {
                error = "A worktree reason must be a string.";
                return false;
            }

            var code = reason.GetString() ?? "";
            if (!WorktreeHygieneReasons.All.Contains(code, StringComparer.Ordinal))
            {
                error = "Unknown worktree reason '" + code + "'.";
                return false;
            }

            if (reasons.Contains(code, StringComparer.Ordinal))
            {
                error = "Worktree reasons must be unique.";
                return false;
            }

            reasons.Add(code);
        }

        return true;
    }

    public static WorktreeHygieneSummary Build(IReadOnlyList<WorktreeHygieneSnapshot> snapshots, DateTimeOffset generatedAt)
    {
        var ordered = snapshots
            .GroupBy(s => s.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .Select(snapshot => (snapshot, WorktreeHygieneRules.Decide(snapshot)))
            .OrderBy(pair => ActionRank(pair.Item2.Action))
            .ThenBy(pair => GradeRank(pair.Item2.Grade))
            .ThenByDescending(pair => pair.snapshot.SizeBytes ?? -1)
            .ThenBy(pair => pair.snapshot.ProjectName, StringComparer.Ordinal)
            .ThenBy(pair => pair.snapshot.Branch, StringComparer.Ordinal)
            .ToList();

        var truncated = ordered.Count > MaxWorktrees;
        var kept = truncated ? ordered.Take(MaxWorktrees).ToList() : ordered;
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

    private static WorktreeHygieneSummary ToSummary(
        List<(WorktreeHygieneSnapshot snapshot, WorktreeHygieneVerdict verdict)> rows,
        bool truncated,
        DateTimeOffset generatedAt)
    {
        var published = rows.Select(pair => ToRow(pair.snapshot, pair.verdict)).ToList();
        var candidates = published.Count(row => row.Action is WorktreeHygieneActions.Remove or WorktreeHygieneActions.Prune);
        var reclaimable = published.Where(row => row.Action == WorktreeHygieneActions.Remove).Sum(row => row.SizeBytes ?? 0);
        return new WorktreeHygieneSummary(
            Version,
            generatedAt,
            truncated,
            new WorktreeHygieneTotals(published.Count, candidates, reclaimable),
            published);
    }

    private static WorktreeHygieneRow ToRow(WorktreeHygieneSnapshot snapshot, WorktreeHygieneVerdict verdict)
    {
        var projectName = DisplayName(snapshot.ProjectName);
        var branch = snapshot.Branch.Length <= MaxBranchChars ? snapshot.Branch : snapshot.Branch[..MaxBranchChars];
        return new WorktreeHygieneRow(
            snapshot.Id,
            snapshot.ProjectId,
            projectName,
            branch,
            verdict.Grade,
            verdict.Action,
            verdict.Reasons,
            WorktreeHygieneRules.IsMainCheckout(snapshot),
            !snapshot.FolderExists,
            snapshot.Locked,
            snapshot.IsOpen,
            snapshot.IsRunning,
            snapshot.UncommittedCount,
            snapshot.UnpushedCount,
            snapshot.MergeKnown && snapshot.Merged,
            snapshot.MergeKnown ? snapshot.BaseBranch : null,
            snapshot.SizeBytes,
            snapshot.SizeBytes is null ? null : snapshot.SizeMeasuredAt,
            snapshot.LastActivityAt);
    }

    /// <summary>A project titled with a full path would leak the account name. Keep the last segment only.</summary>
    public static string DisplayName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            trimmed = trimmed.TrimEnd('/', '\\');
            var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            trimmed = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        }

        trimmed = new string(trimmed.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (trimmed.Length == 0)
        {
            trimmed = "project";
        }

        return trimmed.Length <= MaxProjectNameChars ? trimmed : trimmed[..MaxProjectNameChars];
    }

    private static int ActionRank(string action) => action switch
    {
        WorktreeHygieneActions.Remove => 0,
        WorktreeHygieneActions.Prune => 1,
        _ => 2
    };

    private static int GradeRank(string grade) => grade switch
    {
        WorktreeHygieneGrades.Safe => 0,
        WorktreeHygieneGrades.Caution => 1,
        _ => 2
    };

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

    private static bool TryLong(JsonElement obj, string name, out long number, out string? error)
    {
        number = 0;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out number) || number < 0)
        {
            error = name + " must be a non-negative integer.";
            return false;
        }

        return true;
    }

    private static bool TryOptionalCount(JsonElement obj, string name, out int? count, out string? error)
    {
        count = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind is JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 0)
        {
            error = name + " must be a non-negative integer, or null.";
            return false;
        }

        count = number;
        return true;
    }

    private static bool TryOptionalLong(JsonElement obj, string name, out long? number, out string? error)
    {
        number = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind is JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed) || parsed < 0)
        {
            error = name + " must be a non-negative integer, or null.";
            return false;
        }

        number = parsed;
        return true;
    }

    private static bool TryBool(JsonElement obj, string name, out bool flag, out string? error)
    {
        flag = false;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = name + " must be a boolean.";
            return false;
        }

        flag = value.GetBoolean();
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
        if (text.Length > max || text.Any(char.IsControl))
        {
            error = name + " is too long.";
            return false;
        }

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
}

public sealed record WorktreeHygieneSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    bool Truncated,
    WorktreeHygieneTotals Totals,
    IReadOnlyList<WorktreeHygieneRow> Worktrees);

public sealed record WorktreeHygieneTotals(int WorktreeCount, int CandidateCount, long ReclaimableBytes);

public sealed record WorktreeHygieneRow(
    string Id,
    string ProjectId,
    string ProjectName,
    string Branch,
    string Grade,
    string Action,
    IReadOnlyList<string> Reasons,
    bool IsMain,
    bool FolderMissing,
    bool Locked,
    bool IsOpen,
    bool IsRunning,
    int? UncommittedCount,
    int? UnpushedCount,
    bool Merged,
    string? BaseBranch,
    long? SizeBytes,
    DateTimeOffset? SizeMeasuredAt,
    DateTimeOffset? LastActivityAt);
