using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.InstructionHealth;

/// <summary>
/// Wire format of the instruction-health summary. Version 1 is the only format the core will write.
/// The document is derived status: file names, relative paths, token estimates, and short evidence.
/// It has no absolute paths, no file bodies, and no tokens. The core validates it before a plugin can see it.
/// </summary>
public static class InstructionHealthSchema
{
    public const int Version = 1;
    public const int MaxFiles = 80;
    public const int MaxFindings = 200;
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
        "version", "generatedAt", "truncated", "totals", "files", "findings"
    };

    private static readonly HashSet<string> TotalFields = new(StringComparer.Ordinal)
    {
        "fileCount", "findingCount", "estimate"
    };

    private static readonly HashSet<string> FileFields = new(StringComparer.Ordinal)
    {
        "id", "projectId", "projectName", "name", "relativePath",
        "estimate", "lineCount", "heaviestLineShare", "truncatedRead"
    };

    private static readonly HashSet<string> FindingFields = new(StringComparer.Ordinal)
    {
        "id", "fileId", "severity", "rule", "projectId", "projectName", "name",
        "relativePath", "line", "sharePercent", "evidence", "canFix"
    };

    public static string Serialize(InstructionHealthSummary summary) =>
        JsonSerializer.Serialize(summary, JsonOptions);

    public static IdentifiedInstructionTree Identify(InstructionHealthTree tree)
    {
        var projectId = InstructionHealthRules.SafeProjectId(tree.ProjectId);
        var projectName = InstructionHealthRules.DisplayName(tree.ProjectName);
        var files = new List<InstructionHealthFileRow>();
        var byPath = new Dictionary<string, InstructionHealthFileRow>(StringComparer.Ordinal);
        foreach (var file in tree.Files)
        {
            if (!IsPublishablePath(file.RelativePath, file.Name) ||
                file.EstimatedTokens < 0 || file.LineCount < 0 ||
                file.HeaviestLineShare is < 0 or > 100 ||
                byPath.ContainsKey(file.RelativePath))
            {
                continue;
            }

            var row = new InstructionHealthFileRow(
                InstructionHealthRules.FileIdFor(tree.RootPath, file.RelativePath),
                projectId,
                projectName,
                file.Name,
                file.RelativePath,
                file.EstimatedTokens,
                file.LineCount,
                file.HeaviestLineShare,
                file.TruncatedRead);
            byPath.Add(file.RelativePath, row);
            files.Add(row);
        }

        var findings = new List<InstructionHealthFindingRow>();
        foreach (var finding in tree.Findings)
        {
            if (!byPath.TryGetValue(finding.RelativePath, out var file) || !IsPublishableFinding(finding, file))
            {
                continue;
            }

            var evidence = InstructionHealthRules.SafeEvidence(finding.Evidence);
            if (evidence is null)
            {
                continue;
            }

            findings.Add(new InstructionHealthFindingRow(
                InstructionHealthRules.FindingIdFor(file.Id, finding.Rule, finding.Line, finding.DetailKey),
                file.Id,
                finding.Severity,
                finding.Rule,
                file.ProjectId,
                file.ProjectName,
                file.Name,
                file.RelativePath,
                finding.Line,
                finding.SharePercent,
                evidence,
                finding.CanFix));
        }

        return new IdentifiedInstructionTree(tree, files, findings);
    }

    public static InstructionHealthSummary Build(IReadOnlyList<InstructionHealthTree> trees, DateTimeOffset generatedAt)
    {
        var truncated = false;
        var files = new List<InstructionHealthFileRow>();
        var findings = new List<InstructionHealthFindingRow>();
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var seenFindings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in trees)
        {
            if (tree.Truncated)
            {
                truncated = true;
            }

            var identified = Identify(tree);
            foreach (var file in identified.Files)
            {
                if (seenFiles.Add(file.Id))
                {
                    files.Add(file);
                }
            }

            foreach (var finding in identified.Findings)
            {
                if (seenFiles.Contains(finding.FileId) && seenFindings.Add(finding.Id))
                {
                    findings.Add(finding);
                }
            }
        }

        var rank = findings
            .GroupBy(finding => finding.FileId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Min(finding => finding.Severity == InstructionHealthSeverities.High ? 0 : 1), StringComparer.Ordinal);
        files = files
            .OrderBy(file => rank.TryGetValue(file.Id, out var order) ? order : 2)
            .ThenByDescending(file => file.Estimate)
            .ThenBy(file => file.RelativePath, StringComparer.Ordinal)
            .ToList();
        findings = findings
            .OrderBy(finding => finding.Severity == InstructionHealthSeverities.High ? 0 : 1)
            .ThenBy(finding => finding.RelativePath, StringComparer.Ordinal)
            .ThenBy(finding => finding.Line)
            .ThenBy(finding => finding.Rule, StringComparer.Ordinal)
            .ToList();

        if (files.Count > MaxFiles)
        {
            truncated = true;
            files = files.Take(MaxFiles).ToList();
        }

        var keptIds = files.Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
        findings = findings.Where(finding => keptIds.Contains(finding.FileId)).ToList();
        if (findings.Count > MaxFindings)
        {
            truncated = true;
            findings = findings.Take(MaxFindings).ToList();
        }

        var summary = ToSummary(files, findings, truncated, generatedAt);
        var json = Serialize(summary);
        while (files.Count + findings.Count > 0 && Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            truncated = true;
            if (findings.Count > 0)
            {
                findings.RemoveAt(findings.Count - 1);
            }
            else
            {
                files.RemoveAt(files.Count - 1);
                keptIds = files.Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
                findings = findings.Where(finding => keptIds.Contains(finding.FileId)).ToList();
            }

            summary = ToSummary(files, findings, true, generatedAt);
            json = Serialize(summary);
        }

        return summary;
    }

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

            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out _, out error) ||
                !TryBool(root, "truncated", out _, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object || !HasOnly(totals, TotalFields, out error))
            {
                error ??= "Summary totals are missing.";
                return false;
            }

            if (!TryCount(totals, "fileCount", out var fileCount, out error) ||
                !TryCount(totals, "findingCount", out var findingCount, out error) ||
                !TryLong(totals, "estimate", out var estimated, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array)
            {
                error = "Summary files and findings must be arrays.";
                return false;
            }

            var seenFiles = new Dictionary<string, string>(StringComparer.Ordinal);
            long tokenSum = 0;
            foreach (var file in files.EnumerateArray())
            {
                if (!TryValidateFile(file, seenFiles, out var tokens, out error))
                {
                    return false;
                }

                tokenSum += tokens;
            }

            var seenFindings = new HashSet<string>(StringComparer.Ordinal);
            var findingRows = 0;
            foreach (var finding in findings.EnumerateArray())
            {
                if (!TryValidateFinding(finding, seenFiles, seenFindings, out error))
                {
                    return false;
                }

                findingRows++;
            }

            if (seenFiles.Count != fileCount || findingRows != findingCount || tokenSum != estimated)
            {
                error = "Summary totals do not match the files.";
                return false;
            }

            if (seenFiles.Count > MaxFiles || findingRows > MaxFindings)
            {
                error = "Summary has too many rows.";
                return false;
            }

            return true;
        }
    }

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

    private static InstructionHealthSummary ToSummary(
        List<InstructionHealthFileRow> files,
        List<InstructionHealthFindingRow> findings,
        bool truncated,
        DateTimeOffset generatedAt) =>
        new(
            Version,
            generatedAt,
            truncated,
            new InstructionHealthTotals(files.Count, findings.Count, files.Sum(file => file.Estimate)),
            files,
            findings);

    private static bool IsPublishablePath(string relativePath, string name) =>
        (name is "AGENTS.md" or "CLAUDE.md") && IsRelativePath(relativePath, name);

    private static bool IsPublishableFinding(InstructionHealthFinding finding, InstructionHealthFileRow file)
    {
        if (!InstructionHealthRulesCodes.All.Contains(finding.Rule, StringComparer.Ordinal))
        {
            return false;
        }

        if (finding.Line < 1 || finding.CanFix != InstructionHealthRulesCodes.CanFix(finding.Rule))
        {
            return false;
        }

        if (finding.Rule == InstructionHealthRulesCodes.HeavyLine)
        {
            if (finding.Severity != InstructionHealthSeverities.Warning || finding.SharePercent is < 1 or > 100)
            {
                return false;
            }
        }
        else if (finding.SharePercent is not null)
        {
            return false;
        }
        else if (finding.Rule == InstructionHealthRulesCodes.Bloated)
        {
            if (finding.Severity is not (InstructionHealthSeverities.High or InstructionHealthSeverities.Warning))
            {
                return false;
            }
        }
        else if (finding.Rule is InstructionHealthRulesCodes.MissingPath or InstructionHealthRulesCodes.OutsidePath or InstructionHealthRulesCodes.UnknownScript)
        {
            if (finding.Severity != InstructionHealthSeverities.High)
            {
                return false;
            }
        }
        else if (finding.Severity != InstructionHealthSeverities.Warning)
        {
            return false;
        }

        return finding.RelativePath == file.RelativePath && InstructionHealthRules.SafeEvidence(finding.Evidence) == finding.Evidence;
    }

    private static bool TryValidateFile(JsonElement row, Dictionary<string, string> seen, out long tokens, out string? error)
    {
        tokens = 0;
        error = null;
        if (row.ValueKind != JsonValueKind.Object || !HasOnly(row, FileFields, out error))
        {
            error ??= "A file must be an object.";
            return false;
        }

        if (!TryReadText(row, "id", 32, out var id, out error) || !InstructionHealthRules.IsFileId(id) || !seen.TryAdd(id!, ""))
        {
            error ??= "A file id is not valid.";
            if (error == "A file id is not valid." && id is not null && seen.ContainsKey(id))
            {
                error = "File ids must be unique.";
            }

            return false;
        }

        if (!TryReadText(row, "projectId", 80, out var projectId, out error) ||
            projectId != InstructionHealthRules.SafeProjectId(projectId) ||
            !TryReadText(row, "projectName", InstructionHealthRules.MaxProjectNameChars, out var projectName, out error) ||
            projectName != InstructionHealthRules.DisplayName(projectName) ||
            !TryReadText(row, "name", 20, out var name, out error) ||
            name is not ("AGENTS.md" or "CLAUDE.md") ||
            !TryReadText(row, "relativePath", InstructionHealthRules.MaxRelativeChars, out var relativePath, out error) ||
            relativePath is null || !IsRelativePath(relativePath, name))
        {
            error ??= "A file path is not valid.";
            return false;
        }

        if (!TryLong(row, "estimate", out tokens, out error) ||
            !TryCount(row, "lineCount", out _, out error) ||
            !TryCount(row, "heaviestLineShare", out var share, out error) ||
            share > 100 ||
            !TryBool(row, "truncatedRead", out _, out error))
        {
            return false;
        }

        seen[id!] = relativePath;
        return true;
    }

    private static bool TryValidateFinding(JsonElement row, Dictionary<string, string> files, HashSet<string> seen, out string? error)
    {
        error = null;
        if (row.ValueKind != JsonValueKind.Object || !HasOnly(row, FindingFields, out error))
        {
            error ??= "A finding must be an object.";
            return false;
        }

        if (!TryReadText(row, "id", 32, out var id, out error) || !InstructionHealthRules.IsFindingId(id) || !seen.Add(id!))
        {
            error ??= "Finding ids must be unique.";
            return false;
        }

        if (!TryReadText(row, "fileId", 32, out var fileId, out error) || fileId is null || !files.TryGetValue(fileId, out var filePath))
        {
            error ??= "A finding points at an unknown file.";
            return false;
        }

        if (!TryReadText(row, "severity", 20, out var severity, out error) ||
            !TryReadText(row, "rule", 40, out var rule, out error) ||
            rule is null || !InstructionHealthRulesCodes.All.Contains(rule, StringComparer.Ordinal) ||
            !TryReadText(row, "projectId", 80, out _, out error) ||
            !TryReadText(row, "projectName", InstructionHealthRules.MaxProjectNameChars, out _, out error) ||
            !TryReadText(row, "name", 20, out var name, out error) ||
            !TryReadText(row, "relativePath", InstructionHealthRules.MaxRelativeChars, out var relativePath, out error) ||
            relativePath is null || relativePath != filePath ||
            !TryCount(row, "line", out var line, out error) || line < 1 ||
            !TryReadText(row, "evidence", InstructionHealthRules.MaxEvidenceChars, out var evidence, out error) ||
            evidence != InstructionHealthRules.SafeEvidence(evidence) ||
            !TryBool(row, "canFix", out var canFix, out error))
        {
            error ??= "A finding is not valid.";
            return false;
        }

        if (!TryOptionalCount(row, "sharePercent", out var share, out error))
        {
            return false;
        }

        if (canFix != InstructionHealthRulesCodes.CanFix(rule!) || !SeverityMatches(rule!, severity, share))
        {
            error = "A finding does not match its rule.";
            return false;
        }

        return true;
    }

    private static bool SeverityMatches(string rule, string? severity, int? share)
    {
        if (rule == InstructionHealthRulesCodes.HeavyLine)
        {
            return severity == InstructionHealthSeverities.Warning && share is >= 1 and <= 100;
        }

        if (share is not null)
        {
            return false;
        }

        if (rule == InstructionHealthRulesCodes.Bloated)
        {
            return severity is InstructionHealthSeverities.High or InstructionHealthSeverities.Warning;
        }

        if (rule is InstructionHealthRulesCodes.MissingPath or InstructionHealthRulesCodes.OutsidePath or InstructionHealthRulesCodes.UnknownScript)
        {
            return severity == InstructionHealthSeverities.High;
        }

        return severity == InstructionHealthSeverities.Warning;
    }

    private static bool IsRelativePath(string path, string name)
    {
        if (path.Length is 0 or > InstructionHealthRules.MaxRelativeChars ||
            path.Any(char.IsControl) || path.Contains('\\') || path.Contains(':') ||
            path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = path.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            return false;
        }

        return segments[^1].Equals(name, StringComparison.OrdinalIgnoreCase);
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

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number is < 0 or > 100)
        {
            error = name + " must be a percentage, or null.";
            return false;
        }

        count = number;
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

    private static bool TryReadText(JsonElement obj, string name, int max, out string? text, out string? error)
    {
        text = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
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

public sealed record IdentifiedInstructionTree(
    InstructionHealthTree Tree,
    IReadOnlyList<InstructionHealthFileRow> Files,
    IReadOnlyList<InstructionHealthFindingRow> Findings);

public sealed record InstructionHealthSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    bool Truncated,
    InstructionHealthTotals Totals,
    IReadOnlyList<InstructionHealthFileRow> Files,
    IReadOnlyList<InstructionHealthFindingRow> Findings);

public sealed record InstructionHealthTotals(int FileCount, int FindingCount, long Estimate);

public sealed record InstructionHealthFileRow(
    string Id,
    string ProjectId,
    string ProjectName,
    string Name,
    string RelativePath,
    long Estimate,
    int LineCount,
    int HeaviestLineShare,
    bool TruncatedRead);

public sealed record InstructionHealthFindingRow(
    string Id,
    string FileId,
    string Severity,
    string Rule,
    string ProjectId,
    string ProjectName,
    string Name,
    string RelativePath,
    int Line,
    int? SharePercent,
    string Evidence,
    bool CanFix);
