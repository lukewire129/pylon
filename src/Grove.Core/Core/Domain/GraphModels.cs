using System.Text.Json.Serialization;
namespace Grove.Core.Core.Domain;

public enum GraphNodeKind
{
    [JsonStringEnumMemberName("ticketHub")] WorkHub,
    Bot,
    Project,
    Worktree,
    Subtask
}

public enum GraphEdgeKind
{
    Contains,
    AssignedTo,
    DependsOn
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
    string? Purpose = null,
    string? ProjectName = null,
    WorktreeRunStatus? RunStatus = null,
    string? RunStatusText = null,
    string? RunSummary = null,
    string? RunSessionId = null,
    string? RunAgentBadge = null,
    DateTimeOffset? RunStartedAt = null,
    DateTimeOffset? RunCompletedAt = null);

public sealed record GraphEdge(
    string Id,
    string SourceId,
    string TargetId,
    GraphEdgeKind Kind,
    WorkStatus Status,
    string? Label,
    bool IsAnimated);

public sealed record WorkGraphSnapshot(
    [property: JsonPropertyName("ticketId")] string WorkId,
    [property: JsonPropertyName("ticketTitle")] string WorkTitle,
    [property: JsonPropertyName("ticketSummary")] string WorkSummary,
    [property: JsonPropertyName("ticketStatus")] WorkStatus WorkStatus,
    bool IsApprovalPending,
    string? PendingApprovalNote,
    IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphEdge> Edges,
    IReadOnlyList<WorkOpenProjectSummary>? OpenProjects = null);
