using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Core.ViewModels.Features.Sidebar;

public sealed record AgentActivityGroupSnapshot(
    AgentActivityBucket Bucket,
    string Title,
    string AccentKey,
    IReadOnlyList<SidebarAgentActivityItem> Items);

/// <summary>
/// Single source of truth for the sidebar "에이전트" list, shared by the WPF sidebar and the `grove` TUI
/// so both show the same agents, in the same groups, with the same review state.
/// Not thread-safe: callers serialize access (WPF under its refresh lock, TUI on its refresh path).
/// </summary>
/// <summary>
/// Single source of truth for the sidebar "에이전트" list, shared by the WPF sidebar and the `grove` TUI
/// so both show the same agents, in the same groups. Review state ("검토 요청") comes from the persisted
/// <see cref="ProjectModel.RunNeedsReview"/> / <see cref="WorktreeModel.RunNeedsReview"/> flags, so opening
/// a run in either client clears it for both.
/// </summary>
public static class AgentActivityBoard
{
    public static string ProjectKey(string projectId) => $"proj:{projectId}";

    public static string WorktreeKey(string worktreeId) => $"wt:{worktreeId}";

    /// <summary>Splits a board key back into the worktree or project id it refers to.</summary>
    public static (string? WorktreeId, string? ProjectId) ParseKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return (null, null);
        if (key.StartsWith("wt:", StringComparison.OrdinalIgnoreCase)) return (key[3..], null);
        if (key.StartsWith("proj:", StringComparison.OrdinalIgnoreCase)) return (null, key[5..]);
        return (null, null);
    }

    /// <param name="liveAgents">Agents seen running in a terminal, by board key. Listed even without hook status.</param>
    /// <param name="locallyReviewed">Keys the caller already marked reviewed but whose flag may not be persisted yet.</param>
    public static IReadOnlyList<AgentActivityGroupSnapshot> Build(
        IEnumerable<ProjectModel> projects,
        IEnumerable<WorktreeModel> worktrees,
        IReadOnlyDictionary<string, AgentType> liveAgents,
        IReadOnlySet<string>? locallyReviewed = null)
    {
        var waiting = new List<SidebarAgentActivityItem>();
        var needsReview = new List<SidebarAgentActivityItem>();
        var running = new List<SidebarAgentActivityItem>();
        var idleOrReviewed = new List<SidebarAgentActivityItem>();

        var projectsById = new Dictionary<string, ProjectModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
        {
            projectsById[p.Id] = p;
        }

        foreach (var project in projectsById.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var key = ProjectKey(project.Id);
            var item = TryBuildItem(key, project.RunStatus, project.RunNeedsReview, project.RunAgentType, liveAgents, locallyReviewed,
                (bucket, agent, color) => new SidebarAgentActivityItem(key, project.Id, project.Name, null, null, agent, bucket, color));
            Add(item, waiting, needsReview, running, idleOrReviewed);
        }

        foreach (var wt in worktrees.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!projectsById.TryGetValue(wt.ProjectId, out var parent))
            {
                continue;
            }

            var key = WorktreeKey(wt.Id);
            var item = TryBuildItem(key, wt.RunStatus, wt.RunNeedsReview, wt.RunAgentType, liveAgents, locallyReviewed,
                (bucket, agent, color) => new SidebarAgentActivityItem(key, parent.Id, parent.Name, wt.Id, wt.Name, agent, bucket, color));
            Add(item, waiting, needsReview, running, idleOrReviewed);
        }

        var groups = new List<AgentActivityGroupSnapshot>();
        AddGroup(groups, AgentActivityBucket.WaitingForUser, "사용자 응답 대기", "waiting", waiting);
        AddGroup(groups, AgentActivityBucket.NeedsReview, "검토 요청", "review", needsReview);
        AddGroup(groups, AgentActivityBucket.Running, "진행 중", "running", running);
        AddGroup(groups, AgentActivityBucket.IdleOrReviewed, "대기 / 완료", "idle", idleOrReviewed);
        return groups;
    }

    private static SidebarAgentActivityItem? TryBuildItem(
        string key,
        WorktreeRunStatus status,
        bool needsReviewFlag,
        AgentType? runAgentType,
        IReadOnlyDictionary<string, AgentType> liveAgents,
        IReadOnlySet<string>? locallyReviewed,
        Func<AgentActivityBucket, AgentType?, string, SidebarAgentActivityItem> create)
    {
        var hasLive = liveAgents.TryGetValue(key, out var liveAgent);
        var needsReview = needsReviewFlag && AgentReviewRules.IsDone(status) && locallyReviewed?.Contains(key) != true;
        var bucket = status switch
        {
            WorktreeRunStatus.Waiting => AgentActivityBucket.WaitingForUser,
            WorktreeRunStatus.Running => AgentActivityBucket.Running,
            _ when needsReview => AgentActivityBucket.NeedsReview,
            _ => AgentActivityBucket.IdleOrReviewed
        };

        var shouldShow = hasLive
            || status is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting
            || bucket == AgentActivityBucket.NeedsReview;
        if (!shouldShow)
        {
            return null;
        }

        return create(bucket, hasLive ? liveAgent : runAgentType, ResolveStatusColorKey(bucket, status));
    }

    /// <summary>
    /// Agents running in terminal-daemon sessions, keyed like the board (worktree first, then project),
    /// so the WPF sidebar and the TUI see the same live agents no matter which client opened the terminal.
    /// </summary>
    public static Dictionary<string, AgentType> MapDaemonAgents(
        IEnumerable<DaemonSessionInfo> sessions,
        IEnumerable<ProjectModel> projects,
        IEnumerable<WorktreeModel> worktrees)
    {
        var result = new Dictionary<string, AgentType>(StringComparer.OrdinalIgnoreCase);
        var projectList = projects.ToList();
        var worktreeList = worktrees.ToList();

        foreach (var session in sessions)
        {
            if (!session.IsRunning ||
                string.IsNullOrWhiteSpace(session.ActiveAgent) ||
                !Enum.TryParse<AgentType>(session.ActiveAgent, ignoreCase: true, out var agent))
            {
                continue;
            }

            var key = ResolveBoardKeyForDirectory(session.WorkingDirectory, projectList, worktreeList);
            if (key is not null)
            {
                result[key] = agent;
            }
        }

        return result;
    }

    /// <summary>The board key (worktree first, then project) a terminal directory belongs to.</summary>
    public static string? ResolveBoardKeyForDirectory(
        string? directory,
        IReadOnlyCollection<ProjectModel> projects,
        IReadOnlyCollection<WorktreeModel> worktrees)
    {
        var dir = NormalizeDir(directory);
        if (dir.Length == 0)
        {
            return null;
        }

        var wt = worktrees
            .Where(w => IsSameOrUnder(dir, NormalizeDir(w.Path)))
            .OrderByDescending(w => NormalizeDir(w.Path).Length)
            .FirstOrDefault();
        if (wt is not null)
        {
            return WorktreeKey(wt.Id);
        }

        var project = projects
            .Where(p => IsSameOrUnder(dir, NormalizeDir(p.RootPath)))
            .OrderByDescending(p => NormalizeDir(p.RootPath).Length)
            .FirstOrDefault();
        return project is null ? null : ProjectKey(project.Id);
    }

    private static string NormalizeDir(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsSameOrUnder(string dir, string root) =>
        root.Length > 0 &&
        (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase) ||
         dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static string ResolveStatusColorKey(AgentActivityBucket bucket, WorktreeRunStatus status)
    {
        if (status == WorktreeRunStatus.Failed)
        {
            return "failed";
        }

        return bucket switch
        {
            AgentActivityBucket.WaitingForUser => "waiting",
            AgentActivityBucket.NeedsReview => "review",
            AgentActivityBucket.Running => "running",
            _ => "idle"
        };
    }

    private static void Add(
        SidebarAgentActivityItem? item,
        List<SidebarAgentActivityItem> waiting,
        List<SidebarAgentActivityItem> needsReview,
        List<SidebarAgentActivityItem> running,
        List<SidebarAgentActivityItem> idleOrReviewed)
    {
        if (item is null)
        {
            return;
        }

        (item.Bucket switch
        {
            AgentActivityBucket.WaitingForUser => waiting,
            AgentActivityBucket.NeedsReview => needsReview,
            AgentActivityBucket.Running => running,
            _ => idleOrReviewed
        }).Add(item);
    }

    private static void AddGroup(
        List<AgentActivityGroupSnapshot> groups,
        AgentActivityBucket bucket,
        string title,
        string accentKey,
        List<SidebarAgentActivityItem> items)
    {
        if (items.Count > 0)
        {
            groups.Add(new AgentActivityGroupSnapshot(bucket, title, accentKey, items));
        }
    }
}
