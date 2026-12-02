namespace AgentIde.Core.Core.Domain;

public enum GraphNodeKind
{
    JobHub,
    Bot,
    Project,
    Worktree,
    Subtask
}

public enum GraphEdgeKind
{
    Contains,
    AssignedTo,
    DependsOn,
    A2ACommunication
}

public enum GraphSizeMode
{
    Duration,
    Connections
}

public sealed record GraphNode(
    string Id,
    string Label,
    string Subtitle,
    GraphNodeKind Kind,
    WorkStatus Status,
    int DurationMinutes,
    int ConnectionCount,
    string? AssignedBotId,
    string? AssignedBotName,
    string? WorktreeId,
    string? ProjectId,
    string? Path,
    string? TaskSummary,
    string? AgentBadge,
    string? Purpose = null);

public sealed record GraphEdge(
    string Id,
    string SourceId,
    string TargetId,
    GraphEdgeKind Kind,
    WorkStatus Status,
    string? Label,
    bool IsAnimated);

public sealed record JobGraphSnapshot(
    string JobId,
    string JobTitle,
    string JobSummary,
    WorkStatus JobStatus,
    bool IsApprovalPending,
    string? PendingApprovalNote,
    IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphEdge> Edges,
    int ActiveA2ACount);
