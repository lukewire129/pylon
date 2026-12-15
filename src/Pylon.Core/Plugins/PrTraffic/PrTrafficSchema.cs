using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.PrTraffic;

/// <summary>One pull request after the remote document was reduced to facts. No body and no logs.</summary>
public sealed record PrTrafficSnapshot(
    string HostKind,
    string HostName,
    string Repo,
    string ProjectId,
    string ProjectName,
    int Number,
    string Title,
    string? Url,
    string Author,
    string Branch,
    bool Draft,
    bool FromFork,
    string Ci,
    IReadOnlyList<string> FailedChecks,
    string Review,
    bool? Conflict,
    string? MergeState,
    DateTimeOffset? UpdatedAt,
    string? WorktreeId);

/// <summary>
/// Wire format of the PR traffic summary. Version 1 is the only format the core writes.
/// The document has no paths, tokens, pull-request bodies, or check logs.
/// </summary>
public static class PrTrafficSchema
{
    public const int Version = 1;
    public const int MaxPullRequests = 100;
    public const int MaxRepos = 40;
    public const long MaxFileBytes = 1024 * 1024;

    public static readonly string[] Statuses = ["ok", "empty", "partial", "error", "truncated"];
    public static readonly string[] RepoErrors = ["missing", "login", "timeout", "failed"];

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
        "version", "generatedAt", "truncated", "status", "message", "totals", "repos", "pullRequests"
    };

    private static readonly HashSet<string> TotalFields = new(StringComparer.Ordinal)
    {
        "prCount", "redCount", "yellowCount", "greenCount", "newlyRedCount"
    };

    private static readonly HashSet<string> RepoFields = new(StringComparer.Ordinal)
    {
        "repo", "host", "ok", "error"
    };

    private static readonly HashSet<string> RowFields = new(StringComparer.Ordinal)
    {
        "id", "projectId", "projectName", "host", "hostName", "repo", "number", "title", "url",
        "author", "branch", "draft", "fromFork", "ci", "failedChecks", "review", "conflict",
        "conflictKnown", "mergeState", "light", "reasons", "newlyRed", "action", "worktreeId",
        "updatedAt", "note"
    };

    public static string Serialize(PrTrafficSummary summary) => JsonSerializer.Serialize(summary, JsonOptions);

    public static PrTrafficSummary? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<PrTrafficSummary>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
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

            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out _, out error) ||
                !TryBool(root, "truncated", out var truncated, out error) ||
                !TryReadText(root, "status", required: true, max: 20, multiline: false, out var status, out error) ||
                !TryReadText(root, "message", required: true, max: 400, multiline: false, out _, out error))
            {
                return false;
            }

            if (!Statuses.Contains(status, StringComparer.Ordinal))
            {
                error = "Summary status is not one this card knows.";
                return false;
            }

            if (!root.TryGetProperty("totals", out var totals) || totals.ValueKind != JsonValueKind.Object || !HasOnly(totals, TotalFields, out error))
            {
                error ??= "Summary totals are missing.";
                return false;
            }

            if (!TryCount(totals, "prCount", out var prCount, out error) ||
                !TryCount(totals, "redCount", out var redCount, out error) ||
                !TryCount(totals, "yellowCount", out var yellowCount, out error) ||
                !TryCount(totals, "greenCount", out var greenCount, out error) ||
                !TryCount(totals, "newlyRedCount", out var newlyRedCount, out error))
            {
                return false;
            }

            if (!root.TryGetProperty("repos", out var repos) || repos.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("pullRequests", out var pulls) || pulls.ValueKind != JsonValueKind.Array)
            {
                error = "Summary repos and pullRequests must be arrays.";
                return false;
            }

            var repoKeys = new HashSet<string>(StringComparer.Ordinal);
            var repoCount = 0;
            var repoFailed = 0;
            foreach (var repo in repos.EnumerateArray())
            {
                if (!TryValidateRepo(repo, repoKeys, out var ok, out error))
                {
                    return false;
                }

                repoCount++;
                if (!ok)
                {
                    repoFailed++;
                }
            }

            if (repoCount > MaxRepos)
            {
                error = "Summary has too many repositories.";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = 0;
            var red = 0;
            var yellow = 0;
            var green = 0;
            var newly = 0;
            foreach (var row in pulls.EnumerateArray())
            {
                if (!TryValidateRow(row, seen, out var light, out var newlyRed, out error))
                {
                    return false;
                }

                rows++;
                if (light == PrTrafficLights.Red) red++;
                else if (light == PrTrafficLights.Yellow) yellow++;
                else green++;
                if (newlyRed) newly++;
            }

            if (rows > MaxPullRequests)
            {
                error = "Summary has too many pull requests.";
                return false;
            }

            if (rows != prCount || red != redCount || yellow != yellowCount || green != greenCount || newly != newlyRedCount)
            {
                error = "Summary totals do not match the pull requests.";
                return false;
            }

            if (status == "error" && (rows > 0 || repoFailed == 0))
            {
                error = "An error summary needs a failed repository and no pull requests.";
                return false;
            }

            if (truncated != string.Equals(status, "truncated", StringComparison.Ordinal))
            {
                error = "Truncated status does not match the flag.";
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

    public static PrTrafficSummary Build(
        IReadOnlyList<PrTrafficSnapshot> snapshots,
        IReadOnlyList<PrTrafficRepoStatus> repos,
        PrTrafficSeen seen,
        DateTimeOffset generatedAt,
        int maxRows = MaxPullRequests,
        int maxBytes = (int)MaxFileBytes)
    {
        var cap = maxRows > 0 ? maxRows : MaxPullRequests;
        var byteCap = maxBytes > 0 ? maxBytes : (int)MaxFileBytes;
        var prepared = new List<(PrTrafficSnapshot Snapshot, PrTrafficVerdict Verdict, string Id, bool NewlyRed)>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            if (!PrTrafficRules.IsSafeRepo(snapshot.Repo) || !PrTrafficRules.IsSafeHost(snapshot.HostName) ||
                !PrTrafficRules.IsSafeLogin(snapshot.Author) || snapshot.Number <= 0 ||
                snapshot.HostKind is not (PrTrafficHosts.GitHub or PrTrafficHosts.GitLab) ||
                !PrTrafficRules.IsSafeToken(snapshot.ProjectId))
            {
                continue;
            }

            var id = PrTrafficRules.IdFor(snapshot.HostName, snapshot.Repo, snapshot.Number);
            if (!seenIds.Add(id))
            {
                continue;
            }

            var mergeState = PrTrafficRules.NormalizeMergeState(snapshot.MergeState);
            bool? conflict = mergeState == "dirty" ? true : snapshot.Conflict;
            var verdict = PrTrafficRules.Decide(snapshot.Ci, snapshot.Review, conflict, mergeState, snapshot.Draft);
            prepared.Add((snapshot, verdict, id, seen.IsNewlyRed(id, verdict.Light)));
        }

        prepared.Sort(static (a, b) =>
        {
            var byNew = b.NewlyRed.CompareTo(a.NewlyRed);
            if (byNew != 0) return byNew;
            var byLight = LightRank(a.Verdict.Light).CompareTo(LightRank(b.Verdict.Light));
            if (byLight != 0) return byLight;
            var byTime = (b.Snapshot.UpdatedAt ?? DateTimeOffset.MinValue).CompareTo(a.Snapshot.UpdatedAt ?? DateTimeOffset.MinValue);
            if (byTime != 0) return byTime;
            var byRepo = string.CompareOrdinal(a.Snapshot.Repo, b.Snapshot.Repo);
            return byRepo != 0 ? byRepo : a.Snapshot.Number.CompareTo(b.Snapshot.Number);
        });

        var safeRepos = new List<PrTrafficRepoStatus>();
        var repoKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var repo in repos)
        {
            if (safeRepos.Count >= MaxRepos || !PrTrafficRules.IsSafeRepo(repo.Repo) ||
                repo.Host is not (PrTrafficHosts.GitHub or PrTrafficHosts.GitLab))
            {
                continue;
            }

            var error = repo.Ok ? null : RepoErrors.Contains(repo.Error, StringComparer.Ordinal) ? repo.Error : "failed";
            if (!repoKeys.Add(repo.Host + "\n" + repo.Repo))
            {
                continue;
            }

            safeRepos.Add(new PrTrafficRepoStatus(repo.Repo, repo.Host, repo.Ok && error is null, error));
        }

        var truncated = prepared.Count > cap;
        var kept = truncated ? prepared.Take(cap).ToList() : prepared;
        var summary = ToSummary(kept, safeRepos, truncated, generatedAt);
        var json = Serialize(summary);
        while (kept.Count > 0 && Encoding.UTF8.GetByteCount(json) > byteCap)
        {
            kept.RemoveAt(kept.Count - 1);
            truncated = true;
            summary = ToSummary(kept, safeRepos, true, generatedAt);
            json = Serialize(summary);
        }

        return summary;
    }

    private static PrTrafficSummary ToSummary(
        List<(PrTrafficSnapshot Snapshot, PrTrafficVerdict Verdict, string Id, bool NewlyRed)> rows,
        IReadOnlyList<PrTrafficRepoStatus> repos,
        bool truncated,
        DateTimeOffset generatedAt)
    {
        var published = rows.Select(row => ToRow(row.Snapshot, row.Verdict, row.Id, row.NewlyRed)).ToList();
        var red = published.Count(row => row.Light == PrTrafficLights.Red);
        var yellow = published.Count(row => row.Light == PrTrafficLights.Yellow);
        var green = published.Count(row => row.Light == PrTrafficLights.Green);
        var newly = published.Count(row => row.NewlyRed);
        var failedRepos = repos.Count(repo => !repo.Ok);
        string status;
        string message;
        if (truncated)
        {
            status = "truncated";
            message = failedRepos > 0
                ? "PR이 많아 일부만 표시합니다. 일부 저장소를 확인하지 못했습니다."
                : "PR이 많아 일부만 표시합니다.";
        }
        else if (repos.Count > 0 && failedRepos == repos.Count && published.Count == 0)
        {
            status = "error";
            message = repos.All(repo => repo.Error == "missing")
                ? "gh 또는 glab을 찾지 못했습니다."
                : repos.All(repo => repo.Error == "login")
                    ? "gh 또는 glab 로그인이 필요합니다."
                    : "PR 목록을 가져오지 못했습니다.";
        }
        else if (failedRepos > 0)
        {
            status = "partial";
            message = "일부 저장소를 확인하지 못했습니다.";
        }
        else if (published.Count == 0 && repos.Count == 0)
        {
            status = "empty";
            message = "등록된 GitHub·GitLab 저장소가 없습니다.";
        }
        else if (published.Count == 0)
        {
            status = "empty";
            message = "열린 PR이 없습니다.";
        }
        else
        {
            status = "ok";
            message = string.Empty;
        }

        return new PrTrafficSummary(
            Version,
            generatedAt,
            truncated,
            status,
            message,
            new PrTrafficTotals(published.Count, red, yellow, green, newly),
            repos,
            published);
    }

    private static PrTrafficRow ToRow(PrTrafficSnapshot snapshot, PrTrafficVerdict verdict, string id, bool newlyRed)
    {
        var mergeState = PrTrafficRules.NormalizeMergeState(snapshot.MergeState);
        bool? conflict = mergeState == "dirty" ? true : snapshot.Conflict;
        var ci = PrTrafficCi.All.Contains(snapshot.Ci, StringComparer.Ordinal) ? snapshot.Ci : PrTrafficCi.None;
        var checks = ci == PrTrafficCi.Failure
            ? snapshot.FailedChecks
                .Select(PrTrafficRules.CleanCheckName)
                .Where(name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.Ordinal)
                .Take(PrTrafficRules.MaxFailedChecks)
                .Select(name => name!)
                .ToList()
            : [];
        var url = PrTrafficRules.IsSafeUrl(snapshot.Url, snapshot.HostName) ? snapshot.Url : null;
        var worktree = PrTrafficRules.IsSafeToken(snapshot.WorktreeId) ? snapshot.WorktreeId : null;
        var title = PrTrafficRules.Redact(snapshot.Title);
        if (title.Length == 0)
        {
            title = "제목 없음";
        }

        if (title.Length > PrTrafficRules.MaxTitleChars)
        {
            title = title[..PrTrafficRules.MaxTitleChars];
        }

        var branch = PrTrafficRules.OneLine(snapshot.Branch, PrTrafficRules.MaxBranchChars);
        var note = PrTrafficRules.BuildNote(verdict.Light, checks, snapshot.Review, conflict, snapshot.Draft || mergeState == "draft");
        return new PrTrafficRow(
            id,
            snapshot.ProjectId,
            PrTrafficRules.DisplayName(snapshot.ProjectName),
            snapshot.HostKind,
            snapshot.HostName.ToLowerInvariant(),
            snapshot.Repo,
            snapshot.Number,
            title,
            url,
            snapshot.Author,
            branch,
            snapshot.Draft || mergeState == "draft",
            snapshot.FromFork,
            ci,
            checks,
            PrTrafficReview.All.Contains(snapshot.Review, StringComparer.Ordinal) ? snapshot.Review : PrTrafficReview.None,
            conflict == true,
            conflict is not null,
            mergeState,
            verdict.Light,
            verdict.Reasons,
            newlyRed && verdict.Light == PrTrafficLights.Red,
            verdict.Action,
            worktree,
            snapshot.UpdatedAt,
            note);
    }

    private static int LightRank(string light) => light switch
    {
        PrTrafficLights.Red => 0,
        PrTrafficLights.Yellow => 1,
        _ => 2
    };

    private static bool TryValidateRepo(JsonElement repo, HashSet<string> seen, out bool ok, out string? error)
    {
        ok = false;
        error = null;
        if (repo.ValueKind != JsonValueKind.Object || !HasOnly(repo, RepoFields, out error))
        {
            error ??= "A repository must be an object.";
            return false;
        }

        if (!TryReadText(repo, "repo", required: true, max: PrTrafficRules.MaxRepoChars, multiline: false, out var name, out error) ||
            !PrTrafficRules.IsSafeRepo(name) ||
            !TryReadText(repo, "host", required: true, max: 20, multiline: false, out var host, out error) ||
            host is not (PrTrafficHosts.GitHub or PrTrafficHosts.GitLab) ||
            !TryBool(repo, "ok", out ok, out error))
        {
            error ??= "A repository is not a GitHub or GitLab path.";
            return false;
        }

        if (!repo.TryGetProperty("error", out var errorValue))
        {
            error = "Missing summary field 'error'.";
            return false;
        }

        if (ok)
        {
            if (errorValue.ValueKind != JsonValueKind.Null)
            {
                error = "A repository that was read has no error code.";
                return false;
            }
        }
        else if (errorValue.ValueKind != JsonValueKind.String ||
                 !RepoErrors.Contains(errorValue.GetString(), StringComparer.Ordinal))
        {
            error = "Repository error is not one this card knows.";
            return false;
        }

        if (!seen.Add(host + "\n" + name))
        {
            error = "Repository entries must be unique.";
            return false;
        }

        return true;
    }

    private static bool TryValidateRow(JsonElement row, HashSet<string> seen, out string? light, out bool newlyRed, out string? error)
    {
        light = null;
        newlyRed = false;
        error = null;
        if (row.ValueKind != JsonValueKind.Object || !HasOnly(row, RowFields, out error))
        {
            error ??= "A pull request must be an object.";
            return false;
        }

        if (!TryReadText(row, "id", required: true, max: 32, multiline: false, out var id, out error) || !PrTrafficRules.IsId(id))
        {
            error ??= "A pull request id is not a traffic id.";
            return false;
        }

        if (!seen.Add(id!))
        {
            error = "Pull request ids must be unique.";
            return false;
        }

        if (!TryReadText(row, "projectId", required: true, max: 40, multiline: false, out var projectId, out error) ||
            !PrTrafficRules.IsSafeToken(projectId) ||
            !TryReadText(row, "projectName", required: true, max: 120, multiline: false, out var projectName, out error) ||
            string.IsNullOrWhiteSpace(projectName) || projectName.Contains('/') || projectName.Contains('\\') ||
            !TryReadText(row, "host", required: true, max: 20, multiline: false, out var host, out error) ||
            host is not (PrTrafficHosts.GitHub or PrTrafficHosts.GitLab) ||
            !TryReadText(row, "hostName", required: true, max: 200, multiline: false, out var hostName, out error) ||
            !PrTrafficRules.IsSafeHost(hostName) ||
            !TryReadText(row, "repo", required: true, max: PrTrafficRules.MaxRepoChars, multiline: false, out var repo, out error) ||
            !PrTrafficRules.IsSafeRepo(repo))
        {
            error ??= "A pull request repository is not safe to publish.";
            return false;
        }

        if (!row.TryGetProperty("number", out var numberValue) || numberValue.ValueKind != JsonValueKind.Number ||
            !numberValue.TryGetInt32(out var number) || number <= 0)
        {
            error = "Pull request number must be a positive integer.";
            return false;
        }

        if (id != PrTrafficRules.IdFor(hostName!, repo!, number))
        {
            error = "Pull request id does not match its repository.";
            return false;
        }

        if (!TryReadText(row, "title", required: true, max: PrTrafficRules.MaxTitleChars, multiline: false, out _, out error) ||
            !TryReadText(row, "author", required: true, max: 80, multiline: false, out var author, out error) ||
            !PrTrafficRules.IsSafeLogin(author) ||
            !TryReadText(row, "branch", required: true, max: PrTrafficRules.MaxBranchChars, multiline: false, out _, out error) ||
            !TryBool(row, "draft", out var draft, out error) ||
            !TryBool(row, "fromFork", out _, out error) ||
            !TryReadText(row, "ci", required: true, max: 20, multiline: false, out var ci, out error) ||
            !PrTrafficCi.All.Contains(ci, StringComparer.Ordinal) ||
            !TryReadText(row, "review", required: true, max: 20, multiline: false, out var review, out error) ||
            !PrTrafficReview.All.Contains(review, StringComparer.Ordinal) ||
            !TryBool(row, "conflict", out var conflictFlag, out error) ||
            !TryBool(row, "conflictKnown", out var conflictKnown, out error) ||
            !TryReadText(row, "light", required: true, max: 20, multiline: false, out light, out error) ||
            !TryBool(row, "newlyRed", out newlyRed, out error) ||
            !TryReadText(row, "action", required: true, max: 20, multiline: false, out var action, out error) ||
            !TryReadText(row, "note", required: true, max: PrTrafficRules.MaxNoteChars, multiline: true, out _, out error) ||
            !TryReadTimestamp(row, "updatedAt", required: false, out _, out error))
        {
            return false;
        }

        if (!conflictKnown && conflictFlag)
        {
            error = "A pull request cannot be in conflict when the conflict is unknown.";
            return false;
        }

        if (!TryReadText(row, "url", required: false, max: 500, multiline: false, out var url, out error) ||
            (url is not null && !PrTrafficRules.IsSafeUrl(url, hostName!)) ||
            !TryReadText(row, "mergeState", required: false, max: 40, multiline: false, out var mergeState, out error) ||
            (mergeState is not null && PrTrafficRules.NormalizeMergeState(mergeState) != mergeState) ||
            !TryReadText(row, "worktreeId", required: false, max: 40, multiline: false, out var worktreeId, out error) ||
            (worktreeId is not null && !PrTrafficRules.IsSafeToken(worktreeId)))
        {
            error ??= "A pull request link is not safe to publish.";
            return false;
        }

        if (mergeState == "dirty" && (!conflictKnown || !conflictFlag))
        {
            error = "A dirty pull request is a conflict.";
            return false;
        }

        if (!TryReadChecks(row, ci!, out var checks, out error) || !TryReadReasons(row, out var reasons, out error))
        {
            return false;
        }

        bool? conflict = conflictKnown ? conflictFlag : null;
        var verdict = PrTrafficRules.Decide(ci!, review!, conflict, mergeState, draft);
        if (verdict.Light != light || verdict.Action != action || !verdict.Reasons.SequenceEqual(reasons))
        {
            error = "Pull request light does not match its facts.";
            return false;
        }

        if (newlyRed && light != PrTrafficLights.Red)
        {
            error = "Only a red pull request can be newly red.";
            return false;
        }

        if (ci != PrTrafficCi.Failure && checks.Count > 0)
        {
            error = "Failed check names require a failed CI state.";
            return false;
        }

        return true;
    }

    private static bool TryReadChecks(JsonElement row, string ci, out List<string> checks, out string? error)
    {
        checks = [];
        error = null;
        if (!row.TryGetProperty("failedChecks", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            error = "failedChecks must be an array.";
            return false;
        }

        foreach (var check in value.EnumerateArray())
        {
            if (check.ValueKind != JsonValueKind.String)
            {
                error = "A failed check name must be a string.";
                return false;
            }

            var name = check.GetString() ?? "";
            if (name.Length == 0 || name.Length > PrTrafficRules.MaxCheckChars || name.Any(char.IsControl) || checks.Contains(name, StringComparer.Ordinal))
            {
                error = "A failed check name is empty, too long, or repeated.";
                return false;
            }

            checks.Add(name);
        }

        if (checks.Count > PrTrafficRules.MaxFailedChecks)
        {
            error = "Too many failed check names.";
            return false;
        }

        if (ci != PrTrafficCi.Failure && checks.Count > 0)
        {
            error = "Failed check names require a failed CI state.";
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
            error = "Pull request reasons must be an array.";
            return false;
        }

        foreach (var reason in value.EnumerateArray())
        {
            if (reason.ValueKind != JsonValueKind.String)
            {
                error = "A pull request reason must be a string.";
                return false;
            }

            var code = reason.GetString() ?? "";
            if (!PrTrafficReasons.All.Contains(code, StringComparer.Ordinal))
            {
                error = "Unknown pull request reason '" + code + "'.";
                return false;
            }

            if (reasons.Contains(code, StringComparer.Ordinal))
            {
                error = "Pull request reasons must be unique.";
                return false;
            }

            reasons.Add(code);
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

    private static bool TryReadText(JsonElement obj, string name, bool required, int max, bool multiline, out string? text, out string? error)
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
        if (text.Length > max || text.Any(ch => char.IsControl(ch) && !(multiline && ch is '\n' or '\r')))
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

public sealed class PrTrafficSeen
{
    private readonly Dictionary<string, string> _lights;
    private readonly Dictionary<string, DateTimeOffset> _newlyRedSince;

    public PrTrafficSeen(
        bool initialized,
        IReadOnlyDictionary<string, string>? lights,
        IReadOnlyDictionary<string, DateTimeOffset>? newlyRedSince = null)
    {
        Initialized = initialized;
        _lights = new Dictionary<string, string>(StringComparer.Ordinal);
        _newlyRedSince = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (lights is null)
        {
            return;
        }

        foreach (var pair in lights)
        {
            if (PrTrafficRules.IsId(pair.Key) && pair.Value is PrTrafficLights.Red or PrTrafficLights.Yellow or PrTrafficLights.Green)
            {
                _lights[pair.Key] = pair.Value;
            }
        }

        if (newlyRedSince is null)
        {
            return;
        }

        foreach (var pair in newlyRedSince)
        {
            // Only a row that was red when it was last seen can still be waiting for the user.
            if (_lights.TryGetValue(pair.Key, out var light) && light == PrTrafficLights.Red)
            {
                _newlyRedSince[pair.Key] = pair.Value;
            }
        }
    }

    public static PrTrafficSeen Fresh() => new(false, null);

    public bool Initialized { get; }

    /// <summary>The light each pull request had at the last pass that could see it.</summary>
    public IReadOnlyDictionary<string, string> Lights => _lights;

    /// <summary>
    /// Rows that turned red and that the user has not dealt with yet, each with the time the core first
    /// published it as newly red. A refresh pass does not remove an entry. It goes away when the row is no
    /// longer red, or through <see cref="PrTrafficStore.Acknowledge"/> / <see cref="PrTrafficStore.AcknowledgeShown"/>.
    /// </summary>
    public IReadOnlyDictionary<string, DateTimeOffset> NewlyRedSince => _newlyRedSince;

    public bool IsNewlyRed(string id, string light)
    {
        if (!Initialized || light != PrTrafficLights.Red)
        {
            return false;
        }

        if (_newlyRedSince.ContainsKey(id))
        {
            // Marked at an earlier pass and still waiting for the user.
            return true;
        }

        return !_lights.TryGetValue(id, out var previous) || previous != PrTrafficLights.Red;
    }

    public IReadOnlyDictionary<string, string> LightsFor(IReadOnlyList<PrTrafficRow> rows)
    {
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (PrTrafficRules.IsId(row.Id))
            {
                next[row.Id] = row.Light;
            }
        }

        return next;
    }
}

public sealed record PrTrafficSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    bool Truncated,
    string Status,
    string Message,
    PrTrafficTotals Totals,
    IReadOnlyList<PrTrafficRepoStatus> Repos,
    IReadOnlyList<PrTrafficRow> PullRequests);

public sealed record PrTrafficTotals(int PrCount, int RedCount, int YellowCount, int GreenCount, int NewlyRedCount);

public sealed record PrTrafficRepoStatus(string Repo, string Host, bool Ok, string? Error);

public sealed record PrTrafficRow(
    string Id,
    string ProjectId,
    string ProjectName,
    string Host,
    string HostName,
    string Repo,
    int Number,
    string Title,
    string? Url,
    string Author,
    string Branch,
    bool Draft,
    bool FromFork,
    string Ci,
    IReadOnlyList<string> FailedChecks,
    string Review,
    bool Conflict,
    bool ConflictKnown,
    string? MergeState,
    string Light,
    IReadOnlyList<string> Reasons,
    bool NewlyRed,
    string Action,
    string? WorktreeId,
    DateTimeOffset? UpdatedAt,
    string Note);
