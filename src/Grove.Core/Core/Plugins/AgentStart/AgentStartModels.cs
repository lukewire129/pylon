using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Plugins.AgentStart;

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

/// <summary>Everything the confirmation dialog shows, and everything <see cref="IAgentStartService.StartAsync"/> needs.</summary>
public sealed record AgentStartPlan(
    AgentStartItem Item,
    ProjectModel? Project,
    string? RemoteName,
    string BranchName,
    string WorktreeName,
    /// <summary>Refspec fetched before creating the worktree (PR/MR head into refs/grove/...); null for issues.</summary>
    string? FetchRefspec,
    /// <summary>What the new branch is cut from: the PR head ref, or the default branch.</summary>
    string BaseRef,
    string? ExistingWorktreeId,
    string TargetPathPreview,
    string ContextMarkdown,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<AgentType> Agents,
    string? BlockReason)
{
    public bool CanStart => BlockReason is null && Project is not null && Agents.Count > 0;
}

public sealed record AgentStartResult(bool Succeeded, string Message, WorktreeModel? Worktree = null);
