namespace AgentIde.Core.Core.Domain;

public enum AgentType
{
    Claude,
    Codex,
    Agy,
    Copilot,
    ScriptOnly
}

public static class AgentTypeMetadata
{
    public static string ToBadgeText(AgentType agentType)
    {
        return agentType switch
        {
            AgentType.Claude => "claude",
            AgentType.Codex => "codex",
            AgentType.Agy => "agy",
            AgentType.Copilot => "copilot",
            AgentType.ScriptOnly => "script-only",
            _ => "script-only"
        };
    }

    public static string GetDefaultLaunchCommand(AgentType agentType, string botName)
    {
        return agentType switch
        {
            AgentType.Claude => "claude",
            AgentType.Codex => "codex",
            AgentType.Agy => "agy",
            AgentType.Copilot => "gh copilot",
            AgentType.ScriptOnly => $"Write-Host '[{botName}] script-only 세션 준비 완료 (AGENTIDE_API='$env:AGENTIDE_API')'",
            _ => "Write-Host 'Agent session ready'"
        };
    }
}

public enum BotStatus
{
    Idle,
    Working,
    WaitingApproval,
    Offline
}

public enum WorkStatus
{
    Planned,
    InProgress,
    PendingApproval,
    Completed
}

public static class WorkStatusMetadata
{
    public static string ToDisplayText(WorkStatus status)
    {
        return status switch
        {
            WorkStatus.Planned => "예정",
            WorkStatus.InProgress => "진행 중",
            WorkStatus.PendingApproval => "승인 대기",
            WorkStatus.Completed => "완료",
            _ => "예정"
        };
    }

    public static string ToBotStatusText(BotStatus status)
    {
        return status switch
        {
            BotStatus.Idle => "대기",
            BotStatus.Working => "작업 중",
            BotStatus.WaitingApproval => "승인 대기",
            BotStatus.Offline => "오프라인",
            _ => "대기"
        };
    }
}

public sealed record BotModel(
    string Id,
    string Name,
    string Role,
    AgentType AgentType,
    string Description,
    BotStatus Status,
    string CurrentActivity)
{
    public string AgentBadge => AgentTypeMetadata.ToBadgeText(AgentType);
    public string StatusText => WorkStatusMetadata.ToBotStatusText(Status);
}

public sealed record ProjectModel(
    string Id,
    string Name,
    string RootPath,
    string DefaultBranch,
    string Description,
    bool IsRealPath);

public sealed record WorktreeModel(
    string Id,
    string ProjectId,
    string JobId,
    string Name,
    string BranchName,
    string Path,
    string AssignedBotId,
    string TaskSummary,
    WorkStatus Status,
    int DurationMinutes,
    int ChangedFilesCount,
    bool IsRealPath)
{
    public string StatusText => WorkStatusMetadata.ToDisplayText(Status);
}

public sealed record SubtaskModel(
    string Id,
    string JobId,
    string WorktreeId,
    string AssignedBotId,
    string Title,
    string Description,
    WorkStatus Status,
    int DurationMinutes);

public sealed record JobModel(
    string Id,
    string Title,
    string Summary,
    WorkStatus Status,
    bool IsApprovalPending,
    string? PendingApprovalNote,
    IReadOnlyList<string> ParticipantBotIds,
    IReadOnlyList<string> RelatedProjectIds,
    DateTimeOffset CreatedAt)
{
    public string StatusText => WorkStatusMetadata.ToDisplayText(Status);
}

public sealed record A2AEvent(
    string Id,
    string JobId,
    string FromBotId,
    string ToBotId,
    string Message,
    DateTimeOffset Timestamp,
    bool IsActive);

public sealed record JobScopeOption(
    string Id,
    string DisplayName,
    bool IsAll,
    string? JobId)
{
    public static JobScopeOption All { get; } = new("all", "전체 (All)", true, null);
}

public sealed record SidebarProjectGroup(
    ProjectModel Project,
    IReadOnlyList<WorktreeModel> Worktrees,
    bool ShowWorktrees);
