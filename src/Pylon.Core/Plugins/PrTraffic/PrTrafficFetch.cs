using System.Text;
using System.Text.Json;
using Pylon.Core.Plugins.Catalog;

namespace Pylon.Core.Plugins.PrTraffic;

/// <summary>Facts taken from one gh or glab row. The pull-request body and check logs are not fields here.</summary>
public sealed record PrTrafficParsed(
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
    DateTimeOffset? UpdatedAt);

/// <summary>
/// Reads the signed-in user's open pull requests through gh or glab.
/// The CLI's own login is reused. This type never puts a token on the command line or into the summary.
/// Check logs are not requested.
/// </summary>
public static class PrTrafficFetch
{
    public const int ListLimit = 50;
    internal static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    internal const int UserByteLimit = 64 * 1024;
    internal const int ListByteLimit = 2 * 1024 * 1024;

    /// <summary>
    /// How many single merge requests one refresh may read for their pipeline state.
    /// glab's list output has no pipeline, so each open merge request of mine costs one more glab call.
    /// </summary>
    public const int GitLabPipelineReadLimit = 20;

    internal const string GitHubFields =
        "number,title,url,author,updatedAt,headRefName,isDraft,isCrossRepository,reviewDecision,statusCheckRollup,mergeable,mergeStateStatus";

    public static bool TryReadLogin(string json, string hostKind, out string login)
    {
        login = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var name = hostKind == PrTrafficHosts.GitLab ? "username" : "login";
            if (!doc.RootElement.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            login = value.GetString() ?? string.Empty;
            return PrTrafficRules.IsSafeLogin(login);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryParseGitHub(string json, out IReadOnlyList<PrTrafficParsed> items, out string? error) =>
        TryParseList(json, ParseGitHubItem, out items, out error);

    public static bool TryParseGitLab(string json, out IReadOnlyList<PrTrafficParsed> items, out string? error) =>
        TryParseList(json, ParseGitLabItem, out items, out error);

    /// <summary>
    /// Pipeline state of one merge request, from <c>glab api projects/:id/merge_requests/:iid</c>.
    /// The list endpoint leaves <c>head_pipeline</c> out, so this is the only place a failed pipeline shows.
    /// False when the document is not that merge request. <see cref="PrTrafficCi.None"/> when it has no pipeline.
    /// </summary>
    public static bool TryReadGitLabPipeline(string json, int number, out string ci)
    {
        ci = PrTrafficCi.None;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryNumber(root, "iid", out var iid) || iid != number)
            {
                return false;
            }

            if (root.TryGetProperty("head_pipeline", out var pipeline) && pipeline.ValueKind == JsonValueKind.Object)
            {
                ci = PrTrafficRules.SummarizePipeline(FirstString(pipeline, "status"));
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string ClassifyFailure(CliResult result)
    {
        var text = result.Error ?? string.Empty;
        if (text.Contains("실행할 수 없습니다", StringComparison.Ordinal))
        {
            return "missing";
        }

        if (text.Contains("응답이", StringComparison.Ordinal) && text.Contains('초'))
        {
            return "timeout";
        }

        if (text.Contains("auth", StringComparison.OrdinalIgnoreCase)
            || text.Contains("login", StringComparison.OrdinalIgnoreCase)
            || text.Contains("401", StringComparison.Ordinal)
            || text.Contains("403", StringComparison.Ordinal))
        {
            return "login";
        }

        return "failed";
    }

    private static bool TryParseList(string json, Func<JsonElement, PrTrafficParsed?> parse, out IReadOnlyList<PrTrafficParsed> items, out string? error)
    {
        items = [];
        error = null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        }
        catch (JsonException)
        {
            error = "failed";
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "failed";
                return false;
            }

            var list = new List<PrTrafficParsed>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (list.Count >= ListLimit)
                {
                    break;
                }

                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var item = parse(element);
                if (item is not null)
                {
                    list.Add(item);
                }
            }

            items = list;
            return true;
        }
    }

    private static PrTrafficParsed? ParseGitHubItem(JsonElement raw)
    {
        if (!TryNumber(raw, "number", out var number))
        {
            return null;
        }

        var states = new List<string?>();
        var failed = new List<string>();
        if (raw.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in rollup.EnumerateArray())
            {
                if (check.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var state = FirstString(check, "conclusion", "state", "status");
                states.Add(state);
                if (IsFailure(state))
                {
                    var name = PrTrafficRules.CleanCheckName(FirstString(check, "name", "context"));
                    if (name is not null && !failed.Contains(name, StringComparer.Ordinal))
                    {
                        failed.Add(name);
                    }
                }
            }
        }

        var ci = states.Count == 0 ? PrTrafficCi.None : PrTrafficRules.SummarizeChecks(states, out _);
        bool? conflict = Mergeable(FirstString(raw, "mergeable"));
        var mergeState = PrTrafficRules.NormalizeMergeState(FirstString(raw, "mergeStateStatus"));
        if (mergeState == "dirty")
        {
            conflict = true;
        }

        return new PrTrafficParsed(
            number,
            Str(raw, "title"),
            Str(raw, "url"),
            AuthorLogin(raw),
            Str(raw, "headRefName"),
            Bool(raw, "isDraft"),
            Bool(raw, "isCrossRepository"),
            ci,
            failed,
            PrTrafficRules.ReviewFromGitHub(FirstString(raw, "reviewDecision")),
            conflict,
            mergeState,
            Timestamp(raw, "updatedAt"));
    }

    private static PrTrafficParsed? ParseGitLabItem(JsonElement raw)
    {
        if (!TryNumber(raw, "iid", out var number))
        {
            return null;
        }

        var ci = PrTrafficCi.None;
        if (raw.TryGetProperty("head_pipeline", out var pipeline) && pipeline.ValueKind == JsonValueKind.Object)
        {
            ci = PrTrafficRules.SummarizePipeline(FirstString(pipeline, "status"));
        }

        bool? conflict = null;
        if (raw.TryGetProperty("has_conflicts", out var conflicts) && conflicts.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            conflict = conflicts.GetBoolean();
        }

        var draft = Bool(raw, "draft") || Bool(raw, "work_in_progress");
        var review = PrTrafficReview.None;
        string? mergeState = null;
        ApplyDetailed(FirstString(raw, "detailed_merge_status"), ref ci, ref review, ref conflict, ref mergeState, ref draft);
        if (mergeState is null)
        {
            mergeState = PrTrafficRules.NormalizeMergeState(FirstString(raw, "merge_status"));
            if (mergeState == "dirty")
            {
                conflict = true;
            }
        }

        var fromFork = false;
        if (TryNumber(raw, "source_project_id", out var source) && TryNumber(raw, "target_project_id", out var target))
        {
            fromFork = source > 0 && target > 0 && source != target;
        }

        return new PrTrafficParsed(
            number,
            Str(raw, "title"),
            Str(raw, "web_url"),
            AuthorLogin(raw),
            Str(raw, "source_branch"),
            draft,
            fromFork,
            ci,
            [],
            review,
            conflict,
            mergeState,
            Timestamp(raw, "updated_at") ?? Timestamp(raw, "updatedAt"));
    }

    private static void ApplyDetailed(string detailed, ref string ci, ref string review, ref bool? conflict, ref string? mergeState, ref bool draft)
    {
        switch (detailed.Trim().ToLowerInvariant().Replace('-', '_'))
        {
            case "":
                return;
            case "mergeable":
                mergeState = "clean";
                conflict ??= false;
                return;
            case "conflict":
            case "conflicts":
                conflict = true;
                mergeState = "dirty";
                return;
            case "not_approved":
            case "approvals_syncing":
                if (review == PrTrafficReview.None)
                {
                    review = PrTrafficReview.Required;
                }

                return;
            case "requested_changes":
                review = PrTrafficReview.Changes;
                return;
            case "need_rebase":
                mergeState = "behind";
                return;
            case "discussions_not_resolved":
            case "not_open":
            case "ci_must_pass":
                mergeState = "blocked";
                return;
            case "ci_still_running":
            case "checking":
            case "preparing":
                if (ci == PrTrafficCi.None)
                {
                    ci = PrTrafficCi.Pending;
                }

                return;
            case "unchecked":
                mergeState = "unknown";
                return;
            case "draft_status":
                draft = true;
                mergeState = "draft";
                return;
            default:
                mergeState ??= "unknown";
                return;
        }
    }

    private static bool? Mergeable(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "CONFLICTING" => true,
        "MERGEABLE" => false,
        _ => null
    };

    private static bool IsFailure(string state) =>
        state.Trim().ToUpperInvariant() is "FAILURE" or "ERROR" or "TIMED_OUT" or "CANCELLED" or "CANCELED" or "STARTUP_FAILURE" or "ACTION_REQUIRED";

    private static string AuthorLogin(JsonElement raw)
    {
        if (!raw.TryGetProperty("author", out var author))
        {
            return string.Empty;
        }

        if (author.ValueKind == JsonValueKind.String)
        {
            return author.GetString() ?? string.Empty;
        }

        if (author.ValueKind == JsonValueKind.Object)
        {
            return FirstString(author, "login", "username");
        }

        return string.Empty;
    }

    private static string FirstString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return string.Empty;
    }

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static bool Bool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool TryNumber(JsonElement obj, string name, out int number)
    {
        number = 0;
        return obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number) && number > 0;
    }

    private static DateTimeOffset? Timestamp(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}

/// <summary>What one pass read from gh / glab, before it is compared with the lights of the previous pass.</summary>
public sealed record PrTrafficScan(
    IReadOnlyList<PrTrafficSnapshot> Snapshots,
    IReadOnlyList<PrTrafficRepoStatus> Repos);

public static class PrTrafficScanner
{
    public static PrTrafficSummary Scan(
        IReadOnlyList<PrTrafficRepoTarget> targets,
        IReadOnlyList<PrTrafficWorktreeLink> worktrees,
        ICliRunner cli,
        PrTrafficSeen seen,
        DateTimeOffset now)
    {
        var scan = Collect(targets, worktrees, cli);
        return PrTrafficSchema.Build(scan.Snapshots, scan.Repos, seen, now);
    }

    /// <summary>
    /// The slow part of a pass (gh / glab calls). It does not look at the previous lights, so the store can
    /// read them afterwards, right before it writes.
    /// </summary>
    public static PrTrafficScan Collect(
        IReadOnlyList<PrTrafficRepoTarget> targets,
        IReadOnlyList<PrTrafficWorktreeLink> worktrees,
        ICliRunner cli)
    {
        var groups = Group(targets);
        var repos = new List<PrTrafficRepoStatus>();
        var snapshots = new List<PrTrafficSnapshot>();
        var logins = new Dictionary<string, (string? Login, string? Error)>(StringComparer.OrdinalIgnoreCase);
        var pipelineReads = PrTrafficFetch.GitLabPipelineReadLimit;
        foreach (var group in groups)
        {
            var (login, loginError) = LoginFor(group, cli, logins);
            if (login is null)
            {
                repos.Add(new PrTrafficRepoStatus(group.Repo, group.HostKind, false, loginError ?? "login"));
                continue;
            }

            var listed = List(group, login, cli);
            if (listed.Error is not null)
            {
                repos.Add(new PrTrafficRepoStatus(group.Repo, group.HostKind, false, listed.Error));
                continue;
            }

            repos.Add(new PrTrafficRepoStatus(group.Repo, group.HostKind, true, null));
            foreach (var pr in listed.Items)
            {
                if (!PrTrafficRules.IsSafeLogin(pr.Author) ||
                    !string.Equals(pr.Author, login, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var mine = group.HostKind == PrTrafficHosts.GitLab
                    ? WithGitLabPipeline(group, pr, cli, ref pipelineReads)
                    : pr;
                snapshots.Add(ToSnapshot(group, mine, worktrees));
            }
        }

        return new PrTrafficScan(snapshots, repos);
    }

    private static (string? Login, string? Error) LoginFor(RepoGroup group, ICliRunner cli, Dictionary<string, (string? Login, string? Error)> cache)
    {
        var key = group.HostKind + "\n" + group.HostName;
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var result = cli.Run(Executable(group), ["api", "user"], Env(group), PrTrafficFetch.CommandTimeout, PrTrafficFetch.UserByteLimit);
        (string? Login, string? Error) resolved;
        if (result.ExitCode != 0)
        {
            resolved = (null, PrTrafficFetch.ClassifyFailure(result));
        }
        else if (PrTrafficFetch.TryReadLogin(Encoding.UTF8.GetString(result.Output), group.HostKind, out var read))
        {
            resolved = (read, null);
        }
        else
        {
            resolved = (null, "login");
        }

        cache[key] = resolved;
        return resolved;
    }

    private static (IReadOnlyList<PrTrafficParsed> Items, string? Error) List(RepoGroup group, string login, ICliRunner cli)
    {
        IReadOnlyList<string> args = group.HostKind == PrTrafficHosts.GitLab
            ? ["mr", "list", "-R", group.Repo, "--author", login, "-F", "json", "-P", PrTrafficFetch.ListLimit.ToString()]
            : ["pr", "list", "-R", group.Repo, "--author", "@me", "--state", "open", "--limit", PrTrafficFetch.ListLimit.ToString(), "--json", PrTrafficFetch.GitHubFields];
        var result = cli.Run(Executable(group), args, Env(group), PrTrafficFetch.CommandTimeout, PrTrafficFetch.ListByteLimit);
        if (result.ExitCode != 0)
        {
            return ([], PrTrafficFetch.ClassifyFailure(result));
        }

        var json = Encoding.UTF8.GetString(result.Output);
        IReadOnlyList<PrTrafficParsed> items;
        string? error;
        var parsed = group.HostKind == PrTrafficHosts.GitLab
            ? PrTrafficFetch.TryParseGitLab(json, out items, out error)
            : PrTrafficFetch.TryParseGitHub(json, out items, out error);
        return parsed ? (items, null) : ([], error ?? "failed");
    }

    /// <summary>
    /// Adds the pipeline state the list could not give. A failed pipeline always wins. Any other state only
    /// fills an empty one, so what the list already said (for example "still running") stays as it was.
    /// When the read fails the row is kept as listed.
    /// </summary>
    private static PrTrafficParsed WithGitLabPipeline(RepoGroup group, PrTrafficParsed pr, ICliRunner cli, ref int readsLeft)
    {
        if (readsLeft <= 0 || pr.Ci == PrTrafficCi.Failure)
        {
            return pr;
        }

        readsLeft--;
        var endpoint = "projects/" + Uri.EscapeDataString(group.Repo) + "/merge_requests/" + pr.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var result = cli.Run(Executable(group), ["api", endpoint], Env(group), PrTrafficFetch.CommandTimeout, PrTrafficFetch.ListByteLimit);
        if (result.ExitCode != 0)
        {
            if (PrTrafficFetch.ClassifyFailure(result) is "timeout" or "missing")
            {
                // Do not wait out the timeout again for every remaining merge request in this pass.
                readsLeft = 0;
            }

            return pr;
        }

        if (!PrTrafficFetch.TryReadGitLabPipeline(Encoding.UTF8.GetString(result.Output), pr.Number, out var ci))
        {
            return pr;
        }

        if (ci == PrTrafficCi.Failure || (pr.Ci == PrTrafficCi.None && ci != PrTrafficCi.None))
        {
            return pr with { Ci = ci };
        }

        return pr;
    }

    private static PrTrafficSnapshot ToSnapshot(RepoGroup group, PrTrafficParsed pr, IReadOnlyList<PrTrafficWorktreeLink> worktrees)
    {
        var projectId = group.Projects[0].Id;
        var projectName = group.Projects[0].Name;
        string? worktreeId = null;
        var branch = PrTrafficRules.OneLine(pr.Branch, PrTrafficRules.MaxBranchChars);
        if (branch.Length > 0)
        {
            foreach (var link in worktrees)
            {
                if (!group.Projects.Any(project => string.Equals(project.Id, link.ProjectId, StringComparison.Ordinal)))
                {
                    continue;
                }

                var linkBranch = PrTrafficRules.OneLine(link.Branch, PrTrafficRules.MaxBranchChars);
                if (!string.Equals(linkBranch, branch, StringComparison.OrdinalIgnoreCase) || !PrTrafficRules.IsSafeToken(link.WorktreeId))
                {
                    continue;
                }

                worktreeId = link.WorktreeId;
                projectId = link.ProjectId;
                projectName = group.Projects.First(project => string.Equals(project.Id, link.ProjectId, StringComparison.Ordinal)).Name;
                break;
            }
        }

        return new PrTrafficSnapshot(
            group.HostKind,
            group.HostName,
            group.Repo,
            projectId,
            projectName,
            pr.Number,
            pr.Title,
            string.IsNullOrWhiteSpace(pr.Url) ? null : pr.Url,
            pr.Author,
            branch,
            pr.Draft,
            pr.FromFork,
            pr.Ci,
            pr.FailedChecks,
            pr.Review,
            pr.Conflict,
            pr.MergeState,
            pr.UpdatedAt,
            worktreeId);
    }

    private static List<RepoGroup> Group(IReadOnlyList<PrTrafficRepoTarget> targets)
    {
        var groups = new List<RepoGroup>();
        foreach (var target in targets)
        {
            if (!PrTrafficRules.IsSafeRepo(target.Repo) || !PrTrafficRules.IsSafeHost(target.HostName) ||
                !PrTrafficRules.IsSafeToken(target.ProjectId) ||
                target.HostKind is not (PrTrafficHosts.GitHub or PrTrafficHosts.GitLab))
            {
                continue;
            }

            var host = target.HostName.ToLowerInvariant();
            var existing = groups.FirstOrDefault(group =>
                group.HostKind == target.HostKind &&
                string.Equals(group.HostName, host, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(group.Repo, target.Repo, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new RepoGroup(target.HostKind, host, target.Repo);
                groups.Add(existing);
            }

            if (!existing.Projects.Any(project => project.Id == target.ProjectId))
            {
                existing.Projects.Add((target.ProjectId, target.ProjectName));
            }
        }

        return groups;
    }

    private static string Executable(RepoGroup group) => group.HostKind == PrTrafficHosts.GitLab ? "glab" : "gh";

    /// <summary>
    /// The host is always named, github.com and gitlab.com included. Without GH_HOST / GITLAB_HOST the CLI
    /// uses its own default host, which is a company server when gh or glab is set up for one.
    /// </summary>
    private static IReadOnlyDictionary<string, string> Env(RepoGroup group) =>
        new Dictionary<string, string>
        {
            [group.HostKind == PrTrafficHosts.GitLab ? "GITLAB_HOST" : "GH_HOST"] = group.HostName
        };

    private sealed class RepoGroup(string hostKind, string hostName, string repo)
    {
        public string HostKind { get; } = hostKind;
        public string HostName { get; } = hostName;
        public string Repo { get; } = repo;
        public List<(string Id, string Name)> Projects { get; } = [];
    }
}
