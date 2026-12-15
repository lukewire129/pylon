using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Wire format of the safety-scan summary. Version 1 is the only format the core will write.
/// The document is findings the card can render. It has no absolute paths, file text, or secret values.
/// </summary>
public static class SafetyScanSchema
{
    public const int Version = 1;
    public const int MaxFindings = 200;
    public const int MaxScopeNameChars = 80;
    public const int MaxLocationChars = 180;
    public const long MaxFileBytes = 1024 * 1024;
    public const string Notice = "수상한 패턴을 찾은 것이며 안전하다는 뜻이 아닙니다.";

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
        "version", "generatedAt", "truncated", "notice", "projectIncluded", "projectName", "totals", "findings"
    };

    private static readonly HashSet<string> TotalFields = new(StringComparer.Ordinal)
    {
        "fileCount", "findingCount", "highCount", "mediumCount", "lowCount"
    };

    private static readonly HashSet<string> RowFields = new(StringComparer.Ordinal)
    {
        "id", "severity", "rule", "scope", "scopeName", "location", "reason", "keyName"
    };

    public static string Serialize(SafetyScanSummary summary) =>
        JsonSerializer.Serialize(summary, JsonOptions);

    public static string IdFor(string realPath, int line, string rule, string contentStamp)
    {
        var payload = SafetyScanFiles.Normalize(realPath)
            + "\n" + line.ToString(CultureInfo.InvariantCulture)
            + "\n" + rule
            + "\n" + contentStamp;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return "ss_" + Convert.ToHexString(hash)[..20].ToLowerInvariant();
    }

    public static bool IsId(string? id) =>
        id is not null
        && id.Length == 23
        && id.StartsWith("ss_", StringComparison.Ordinal)
        && id[3..].All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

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

        // TryValidate reads ".." in a name as a path and rejects the whole summary.
        // A project called "notes..." keeps one dot here so its card still updates.
        while (trimmed.Contains("..", StringComparison.Ordinal))
        {
            trimmed = trimmed.Replace("..", ".", StringComparison.Ordinal);
        }

        if (trimmed.Length == 0)
        {
            trimmed = "project";
        }

        return trimmed.Length <= MaxScopeNameChars ? trimmed : trimmed[..MaxScopeNameChars];
    }

    public static string LocationFor(string label, string relative, int line)
    {
        var rel = (relative ?? "").Replace('\\', '/').Trim('/');
        var body = string.IsNullOrEmpty(rel) ? label : label + "/" + rel;
        body = body.Replace("//", "/", StringComparison.Ordinal);
        body = new string(body.Where(ch => !char.IsControl(ch)).ToArray());
        if (body.Contains("..", StringComparison.Ordinal) || body.Contains("://", StringComparison.Ordinal) || body.StartsWith('/'))
        {
            body = "redacted-path";
        }

        if (body.Length > MaxLocationChars)
        {
            body = body[..MaxLocationChars];
        }

        var number = line < 1 ? 1 : line;
        return body + ":" + number.ToString(CultureInfo.InvariantCulture);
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

        if (SafetyScanRedactor.ContainsSecret(json))
        {
            error = "Summary contains a secret value.";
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
            if (root.ValueKind != JsonValueKind.Object || !HasOnly(root, RootFields, out error))
            {
                error ??= "Summary root must be an object.";
                return false;
            }

            if (ContainsSecretName(root))
            {
                error = "Summary contains a credential field.";
                return false;
            }

            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out _, out error))
            {
                return false;
            }

            if (!TryBool(root, "truncated", out _, out error) || !TryBool(root, "projectIncluded", out var projectIncluded, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("notice", out var notice) || notice.ValueKind != JsonValueKind.String || notice.GetString() != Notice)
            {
                error = "Summary notice is not the fixed disclaimer.";
                return false;
            }

            if (!TryReadText(root, "projectName", required: false, MaxScopeNameChars, out var projectName, out error))
            {
                return false;
            }

            if (projectIncluded && string.IsNullOrWhiteSpace(projectName))
            {
                error = "A scanned project needs a display name.";
                return false;
            }

            if (!projectIncluded && projectName is not null)
            {
                error = "projectName is set without a project.";
                return false;
            }

            if (projectName is not null && (projectName.Contains('/') || projectName.Contains('\\') || projectName.Contains("..", StringComparison.Ordinal)))
            {
                error = "projectName cannot be a path.";
                return false;
            }

            if (!root.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object || !HasOnly(totals, TotalFields, out error))
            {
                error ??= "Summary totals are missing.";
                return false;
            }

            if (!TryCount(totals, "fileCount", out _, out error)
                || !TryCount(totals, "findingCount", out var findingCount, out error)
                || !TryCount(totals, "highCount", out var highCount, out error)
                || !TryCount(totals, "mediumCount", out var mediumCount, out error)
                || !TryCount(totals, "lowCount", out var lowCount, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array)
            {
                error = "Summary findings must be an array.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = 0;
            var highs = 0;
            var mediums = 0;
            var lows = 0;
            foreach (var row in findings.EnumerateArray())
            {
                if (!TryValidateRow(row, seen, out var severity, out error))
                {
                    return false;
                }

                rows++;
                switch (severity)
                {
                    case SafetyScanRules.High:
                        highs++;
                        break;
                    case SafetyScanRules.Medium:
                        mediums++;
                        break;
                    default:
                        lows++;
                        break;
                }
            }

            if (rows != findingCount || highs != highCount || mediums != mediumCount || lows != lowCount)
            {
                error = "Summary totals do not match the findings.";
                return false;
            }

            if (rows > MaxFindings)
            {
                error = "Summary has too many findings.";
                return false;
            }

            return true;
        }
    }

    public static SafetyScanSummary Build(
        IReadOnlyList<SafetyScanDraft> drafts,
        int fileCount,
        bool truncated,
        bool projectIncluded,
        string? projectName,
        DateTimeOffset generatedAt)
    {
        var rows = drafts
            .Select(ToRow)
            .GroupBy(row => row.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(row => SafetyScanRules.SeverityRank(row.Severity))
            .ThenBy(row => row.Location, StringComparer.Ordinal)
            .ThenBy(row => row.Rule, StringComparer.Ordinal)
            .ToList();

        if (rows.Count > MaxFindings)
        {
            rows = rows.Take(MaxFindings).ToList();
            truncated = true;
        }

        var name = projectIncluded ? DisplayName(projectName) : null;
        var summary = ToSummary(rows, fileCount, truncated, projectIncluded, name, generatedAt);
        var json = Serialize(summary);
        while (rows.Count > 0 && Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            rows.RemoveAt(rows.Count - 1);
            summary = ToSummary(rows, fileCount, true, projectIncluded, name, generatedAt);
            json = Serialize(summary);
        }

        return summary;
    }

    private static SafetyScanRow ToRow(SafetyScanDraft draft)
    {
        var line = draft.Line < 1 ? 1 : draft.Line;
        var keyName = SafetyScanRules.IsSecretIdentifier(draft.KeyName) ? draft.KeyName : null;
        if (SafetyScanRedactor.ContainsSecret(keyName))
        {
            keyName = null;
        }

        return new SafetyScanRow(
            IdFor(draft.RealPath, line, draft.Rule, draft.ContentStamp),
            draft.Severity,
            draft.Rule,
            draft.Scope,
            DisplayName(draft.ScopeName),
            LocationFor(draft.Label, draft.Relative, line),
            SafetyScanRules.ReasonFor(draft.Rule),
            keyName);
    }

    private static SafetyScanSummary ToSummary(
        List<SafetyScanRow> rows,
        int fileCount,
        bool truncated,
        bool projectIncluded,
        string? projectName,
        DateTimeOffset generatedAt)
    {
        return new SafetyScanSummary(
            Version,
            generatedAt,
            truncated,
            Notice,
            projectIncluded,
            projectName,
            new SafetyScanTotals(
                Math.Max(0, fileCount),
                rows.Count,
                rows.Count(row => row.Severity == SafetyScanRules.High),
                rows.Count(row => row.Severity == SafetyScanRules.Medium),
                rows.Count(row => row.Severity == SafetyScanRules.Low)),
            rows);
    }

    private static bool TryValidateRow(JsonElement row, HashSet<string> seen, out string? severity, out string? error)
    {
        severity = null;
        error = null;
        if (row.ValueKind != JsonValueKind.Object || !HasOnly(row, RowFields, out error))
        {
            error ??= "A finding must be an object.";
            return false;
        }

        if (!TryReadText(row, "id", required: true, 32, out var id, out error) || !IsId(id))
        {
            error ??= "A finding id is not a scan id.";
            return false;
        }

        if (!seen.Add(id!))
        {
            error = "Finding ids must be unique.";
            return false;
        }

        if (!TryReadText(row, "severity", required: true, 20, out severity, out error) || !SafetyScanRules.IsSeverity(severity))
        {
            error ??= "Finding severity is not one this card knows.";
            return false;
        }

        if (!TryReadText(row, "rule", required: true, 40, out var rule, out error) || !SafetyScanRules.IsKnownRule(rule))
        {
            error ??= "Finding rule is not one this card knows.";
            return false;
        }

        if (!TryReadText(row, "scope", required: true, 20, out var scope, out error) || !SafetyScanRules.IsScope(scope))
        {
            error ??= "Finding scope is not one this card knows.";
            return false;
        }

        if (!TryReadText(row, "scopeName", required: true, MaxScopeNameChars, out var scopeName, out error)
            || string.IsNullOrWhiteSpace(scopeName)
            || scopeName.Contains('/')
            || scopeName.Contains('\\')
            || scopeName.Contains("..", StringComparison.Ordinal))
        {
            error ??= "scopeName cannot be a path.";
            return false;
        }

        if (!TryReadText(row, "location", required: true, MaxLocationChars + 8, out var location, out error) || !IsRelativeLocation(location))
        {
            error ??= "location must be a relative file and a line number.";
            return false;
        }

        if (!TryReadText(row, "reason", required: true, 200, out var reason, out error) || reason != SafetyScanRules.ReasonFor(rule!))
        {
            error ??= "Finding reason does not match its rule.";
            return false;
        }

        if (!TryReadText(row, "keyName", required: false, 80, out var keyName, out error))
        {
            return false;
        }

        if (keyName is not null && !SafetyScanRules.IsSecretIdentifier(keyName))
        {
            error = "keyName must be an environment or key name.";
            return false;
        }

        if (rule == SafetyScanRules.CredentialEnv && keyName is null)
        {
            error = "An environment-variable finding needs the variable name.";
            return false;
        }

        if (SafetyScanRedactor.ContainsSecret(location) || SafetyScanRedactor.ContainsSecret(scopeName) || SafetyScanRedactor.ContainsSecret(keyName))
        {
            error = "A finding contains a secret value.";
            return false;
        }

        return true;
    }

    public static bool IsRelativeLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location) || location.Length > MaxLocationChars + 8)
        {
            return false;
        }

        if (location.Contains('\\') || location.Contains("..", StringComparison.Ordinal) || location.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        var colon = location.LastIndexOf(':');
        if (colon <= 0 || colon == location.Length - 1)
        {
            return false;
        }

        var path = location[..colon];
        var number = location[(colon + 1)..];
        if (path.StartsWith('/') || (path.Length >= 2 && path[1] == ':'))
        {
            return false;
        }

        return number.All(char.IsDigit) && number.Length <= 7;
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
                    if (IsSecretField(property.Name) || ContainsSecretName(property.Value))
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

    /// <summary>Property names only. A variable name stored in keyName may still contain the word "token".</summary>
    private static bool IsSecretField(string name)
    {
        if (name.Equals("keyName", StringComparison.Ordinal))
        {
            return false;
        }

        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return compact.Contains("token", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("password", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("authorization", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("apikey", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record SafetyScanDraft(
    string RealPath,
    string ContentStamp,
    string Rule,
    string Severity,
    int Line,
    string Scope,
    string ScopeName,
    string Label,
    string Relative,
    string? KeyName);

public sealed record SafetyScanSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    bool Truncated,
    string Notice,
    bool ProjectIncluded,
    string? ProjectName,
    SafetyScanTotals Totals,
    IReadOnlyList<SafetyScanRow> Findings);

public sealed record SafetyScanTotals(int FileCount, int FindingCount, int HighCount, int MediumCount, int LowCount);

public sealed record SafetyScanRow(
    string Id,
    string Severity,
    string Rule,
    string Scope,
    string ScopeName,
    string Location,
    string Reason,
    string? KeyName);
