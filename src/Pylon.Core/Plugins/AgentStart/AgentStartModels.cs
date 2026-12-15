using Pylon.Core.Domain;

namespace Pylon.Core.Plugins.AgentStart;

public enum AgentStartKind
{
    Issue,
    PullRequest
}

/// <summary>An issue or PR/MR exactly as a plugin wrote it to items.json. Nothing here comes from the card page.</summary>
public sealed record AgentStartItem(
    string PluginId,
    string Id,
    AgentStartKind Kind,
    /// <summary>"github" or "gitlab".</summary>
    string HostKind,
    /// <summary>Server name used for matching remotes, e.g. github.com or gitlab.example.com.</summary>
    string HostName,
    string Repo,
    int Number,
    string Title,
    string Author,
    IReadOnlyList<string> Labels,
    string Url,
    string Body,
    bool Draft,
    bool FromFork,
    string Branch,
    string Ci,
    string Review)
{
    public bool IsGitLab => string.Equals(HostKind, "gitlab", StringComparison.OrdinalIgnoreCase);
    public string KindLabel => Kind == AgentStartKind.Issue ? "이슈" : (IsGitLab ? "MR" : "PR");
}

/// <summary>Which Pylon Work to attach the new worktree to when starting an agent from a plugin card.</summary>
public sealed record AgentStartWorkSelection(string? WorkId, bool CreateNew = false, string? NewWorkTitle = null)
{
    public static AgentStartWorkSelection None { get; } = new(WorkId: null);
    public static AgentStartWorkSelection Existing(string workId) => new(workId);
    public static AgentStartWorkSelection Create(string? title = null) => new(null, CreateNew: true, NewWorkTitle: title);
}

/// <summary>Everything the confirmation dialog shows, and everything <see cref="IAgentStartService.StartAsync"/> needs.</summary>
public sealed record AgentStartPlan(
    AgentStartItem Item,
    ProjectModel? Project,
    string? RemoteName,
    string BranchName,
    string WorktreeName,
    /// <summary>
    /// Refspec fetched before creating the worktree (PR/MR head into refs/pylon/...); null for issues.
    /// With <see cref="OnPrBranch"/> it brings the PR's branch into its remote-tracking ref.
    /// </summary>
    string? FetchRefspec,
    /// <summary>
    /// What the new branch is cut from: the PR head ref, or the default branch.
    /// With <see cref="OnPrBranch"/> it is the remote-tracking ref of the PR's branch (e.g. origin/feature).
    /// </summary>
    string BaseRef,
    string? ExistingWorktreeId,
    string TargetPathPreview,
    string ContextMarkdown,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<AgentType> Agents,
    string? BlockReason,
    IReadOnlyList<WorkModel>? AvailableWorks = null,
    string? ExistingWorkId = null,
    string? WorksRoot = null,
    /// <summary>
    /// The agent works on the PR's own head branch (a start from the PR traffic card), not on a new review
    /// branch: <see cref="BranchName"/> is that branch and commits made there are commits on the PR.
    /// </summary>
    bool OnPrBranch = false,
    /// <summary>The branch is already checked out in the project's own folder. The agent starts there and no worktree is involved.</summary>
    bool InProjectRoot = false)
{
    public bool CanStart => BlockReason is null && Project is not null && Agents.Count > 0;
    public IReadOnlyList<WorkModel> Works => AvailableWorks ?? [];

    /// <summary>The agent starts in a folder that already exists (a registered worktree or the project folder). Nothing is created.</summary>
    public bool ReusesFolder => ExistingWorktreeId is not null || InProjectRoot;

    public string PreviewPathFor(WorkModel? work)
    {
        if (ReusesFolder)
        {
            return TargetPathPreview;
        }

        if (Project is null)
        {
            return string.Empty;
        }

        return Pylon.Core.Services.PylonPaths.BuildDefaultWorktreePath(
            work?.EffectiveFolderName,
            Project.Name,
            WorktreeName,
            WorksRoot);
    }
}

public sealed record AgentStartResult(bool Succeeded, string Message, WorktreeModel? Worktree = null, WorkModel? Work = null);
