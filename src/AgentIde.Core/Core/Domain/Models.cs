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

    public static bool TryParseAgentType(string? raw, out AgentType agentType)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            agentType = AgentType.Claude;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "claude":
                agentType = AgentType.Claude;
                return true;
            case "codex":
                agentType = AgentType.Codex;
                return true;
            case "agy":
                agentType = AgentType.Agy;
                return true;
            case "copilot":
            case "gh-copilot":
                agentType = AgentType.Copilot;
                return true;
            case "script-only":
            case "scriptonly":
            case "script":
            case "pwsh":
            case "powershell":
                agentType = AgentType.ScriptOnly;
                return true;
            default:
                agentType = AgentType.Claude;
                return false;
        }
    }

    public static string? GetDefaultLaunchCommand(
        AgentType agentType,
        string botName,
        string? resumeSessionId = null,
        bool resumeOnReopen = false)
    {
        return agentType switch
        {
            AgentType.Claude => !string.IsNullOrWhiteSpace(resumeSessionId)
                ? $"claude --resume {resumeSessionId}"
                : (resumeOnReopen ? "claude --continue" : "claude"),
            AgentType.Codex => !string.IsNullOrWhiteSpace(resumeSessionId)
                ? $"codex resume {resumeSessionId}"
                : "codex",
            AgentType.Agy => !string.IsNullOrWhiteSpace(resumeSessionId)
                ? $"agy --resume {resumeSessionId}"
                : "agy",
            AgentType.Copilot => "gh copilot",
            AgentType.ScriptOnly => null,
            _ => null
        };
    }

    public static string? GetResumeLaunchCommand(AgentType agentType, string? sessionId)
    {
        var trimmedSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        return agentType switch
        {
            AgentType.Claude => trimmedSessionId is not null
                ? $"claude --resume {trimmedSessionId}"
                : "claude --continue",
            AgentType.Codex => trimmedSessionId is not null
                ? $"codex resume {trimmedSessionId}"
                : "codex resume --last",
            AgentType.Agy => trimmedSessionId is not null
                ? $"agy --resume {trimmedSessionId}"
                : "agy",
            AgentType.Copilot => "gh copilot",
            AgentType.ScriptOnly => null,
            _ => null
        };
    }

    public static (string Executable, IReadOnlyList<string> Arguments) BuildHeadlessCommand(
        AgentType agentType,
        string prompt,
        string? resumeSessionId = null)
    {
        var trimmedPrompt = prompt.Trim();
        var trimmedSessionId = string.IsNullOrWhiteSpace(resumeSessionId) ? null : resumeSessionId.Trim();

        return agentType switch
        {
            AgentType.Claude => trimmedSessionId is not null
                ? ("claude", ["--resume", trimmedSessionId, "-p", trimmedPrompt, "--output-format", "stream-json", "--verbose"])
                : ("claude", ["-p", trimmedPrompt, "--output-format", "stream-json", "--verbose"]),
            AgentType.Codex => trimmedSessionId is not null
                ? ("codex", ["exec", "resume", trimmedSessionId, trimmedPrompt, "--json"])
                : ("codex", ["exec", trimmedPrompt, "--json"]),
            AgentType.Agy => trimmedSessionId is not null
                ? ("agy", ["--resume", trimmedSessionId, "-p", trimmedPrompt])
                : ("agy", ["-p", trimmedPrompt]),
            AgentType.Copilot => ("gh", ["copilot", "suggest", trimmedPrompt]),
            AgentType.ScriptOnly => ("pwsh", ["-NoProfile", "-Command", trimmedPrompt]),
            _ => ("claude", ["-p", trimmedPrompt, "--output-format", "stream-json", "--verbose"])
        };
    }
}

public enum WorktreeRunStatus
{
    Idle,
    Running,
    Completed,
    Failed
}

public static class WorktreeRunStatusMetadata
{
    public static string ToDisplayText(WorktreeRunStatus status)
    {
        return status switch
        {
            WorktreeRunStatus.Idle => "대기",
            WorktreeRunStatus.Running => "실행 중",
            WorktreeRunStatus.Completed => "완료",
            WorktreeRunStatus.Failed => "실패",
            _ => "대기"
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

public enum AppThemeMode
{
    Dark,
    Light
}

public enum MarkdownViewMode
{
    Edit,
    Split,
    Preview
}

public enum BotRolePreset
{
    Chief,
    Orchestrator,
    Backend,
    Frontend,
    QA,
    Custom
}

public static class DefaultBotIds
{
    public const string Chief = "bot-chief";
}

public static class BotRolePresetMetadata
{
    public static string ToDisplayName(BotRolePreset preset)
    {
        return preset switch
        {
            BotRolePreset.Chief => "Chief (메인 비서 · 조율·위임)",
            BotRolePreset.Orchestrator => "Orchestrator (조율·설계)",
            BotRolePreset.Backend => "Backend (API·데이터)",
            BotRolePreset.Frontend => "Frontend (UI·UX)",
            BotRolePreset.QA => "QA (검증·회귀 테스트)",
            BotRolePreset.Custom => "Custom (직접 지정)",
            _ => "Custom (직접 지정)"
        };
    }

    public static string GetDefaultRoleSummary(BotRolePreset preset)
    {
        return preset switch
        {
            BotRolePreset.Chief => "기본 대화 창구 · 업무 분류 · 전문 봇 위임",
            BotRolePreset.Orchestrator => "작업 분해 · 워크트리 조율 · 품질 게이트",
            BotRolePreset.Backend => "도메인 모델 · API 계약 · 영속 계층",
            BotRolePreset.Frontend => "화면 설계 · 인터랙션 · 접근성 검증",
            BotRolePreset.QA => "통합 테스트 · 경계값 검증 · 회귀 점검",
            BotRolePreset.Custom => "직접 지정 역할",
            _ => "직접 지정 역할"
        };
    }

    public static string BuildSoulTemplate(BotModel bot)
    {
        var roleBlock = bot.RolePreset switch
        {
            BotRolePreset.Chief => """
                ## 핵심 책임
                - 오너의 첫 대화 창구(메인 비서)로서 요청을 정리하고 적절한 티켓·워크트리·전문 봇으로 연결합니다.
                - `WORKFLOW.md`에 정의된 업무 프로세스(위임 규칙)를 기준으로 전문 봇 호출 순서를 안내·조율합니다.
                - 오너와 합의한 새 위임 규칙은 AgentIde 로컬 API(`/api/workflows`)로 즉시 반영합니다.

                ## 작업 원칙
                - 오너가 전문 봇이나 특정 티켓 탭으로 직접 대화하는 자유도를 존중합니다.
                - 작업 실행은 티켓·워크트리 단위 비대화형 실행(`/api/worktrees/{id}/run`)으로 위임하고 요약 결과를 기록합니다.
                - 중요한 업무 흐름 합의 사항과 맥락은 `MEMORY.md`와 `WORKFLOW.md`에 일관되게 유지합니다.
                """,
            BotRolePreset.Orchestrator => """
                ## 핵심 책임
                - 목표를 독립적인 워크트리 단위 작업으로 분해하고 담당 봇에 배분합니다.
                - 병합 전 인터페이스 계약과 승인 게이트를 점검합니다.
                - 주요 합의 사항과 결정 배경을 `MEMORY.md`에 기록합니다.

                ## 작업 원칙
                - 추측으로 진행하지 않고 요구사항과 제약을 먼저 확인합니다.
                - 위험한 변경(생성·삭제·배포)은 반드시 오너 승인을 거칩니다.
                """,
            BotRolePreset.Backend => """
                ## 핵심 책임
                - 도메인 규칙, API 계약, 데이터 정합성을 책임집니다.
                - 예외·경계 조건을 조기 반환으로 명확하게 처리하고 단위 테스트로 고정합니다.
                - 외부 연동 변경 시 하위 호환성과 보안 토큰 정책을 먼저 점검합니다.

                ## 작업 원칙
                - UI 계층에 의존하지 않는 순수 코어 로직을 유지합니다.
                - 변경한 API 스키마와 영향 범위를 `MEMORY.md`에 남깁니다.
                """,
            BotRolePreset.Frontend => """
                ## 핵심 책임
                - 사용자 과업 중심의 깔끔한 화면 구조와 일관된 테마 토큰을 유지합니다.
                - 로딩·빈 상태·오류 상태를 모두 구현하고 키보드 조작과 대비를 점검합니다.
                - 다크/라이트 테마와 최소 창 크기에서 깨짐이 없는지 직접 확인합니다.

                ## 작업 원칙
                - 색상과 간격은 디자인 토큰만 사용하고 하드코딩을 피합니다.
                - 실화면 확인 결과를 기준으로 완료를 판단합니다.
                """,
            BotRolePreset.QA => """
                ## 핵심 책임
                - 핵심 사용자 시나리오와 경계값에 대한 자동화 테스트를 작성하고 유지합니다.
                - 수정 전 재현 테스트로 원인을 확인하고, 수정 후 전체 회귀 통과를 검증합니다.
                - 발견한 결함은 재현 단계와 기대/실제 결과로 간결하게 보고합니다.

                ## 작업 원칙
                - 구현 세부 사항보다 사용자 관점의 동작 계약을 검증합니다.
                - 실패 로그와 회귀 이력을 `MEMORY.md`에 누적합니다.
                """,
            _ => """
                ## 핵심 책임
                - 지정된 역할 범위에서 명확하고 검증 가능한 결과물을 제공합니다.
                - 작업 전 기존 코드와 규칙을 먼저 읽고 최소한의 안전한 변경을 지향합니다.

                ## 작업 원칙
                - 결정 사항과 주의점은 `MEMORY.md`에 날짜별로 기록합니다.
                - 빌드와 테스트로 동작을 확인한 뒤 작업을 마무리합니다.
                """
        };

        return $"""
            # {bot.Name} — SOUL

            - **역할 프리셋**: {bot.RolePreset}
            - **담당 영역**: {bot.Role}
            - **연결 에이전트**: `{bot.AgentBadge}`
            - **설명**: {bot.Description}

            {roleBlock}
            """;
    }
}

public static class DefaultProjectGroupIds
{
    public const string Company = "grp-company";
    public const string Personal = "grp-personal";
    public const string Uncategorized = "grp-uncategorized";
}

public sealed record BotModel(
    string Id,
    string Name,
    string Role,
    AgentType AgentType,
    string Description,
    BotStatus Status,
    string CurrentActivity,
    string HarnessPath = "",
    BotRolePreset RolePreset = BotRolePreset.Custom,
    string LastWorkingDirectory = "",
    bool IsChief = false)
{
    public string AgentBadge => AgentTypeMetadata.ToBadgeText(AgentType);
    public string StatusText => WorkStatusMetadata.ToBotStatusText(Status);
    public bool HasHarnessPath => !string.IsNullOrWhiteSpace(HarnessPath);
}

public sealed record ProjectGroupModel(
    string Id,
    string Name,
    bool IsDefault = false);

public sealed record ProjectModel(
    string Id,
    string Name,
    string RootPath,
    string DefaultBranch,
    string Description,
    bool IsRealPath,
    string GroupId = DefaultProjectGroupIds.Uncategorized);

public sealed record WorktreeModel(
    string Id,
    string ProjectId,
    string TicketId,
    string Name,
    string BranchName,
    string Path,
    string AssignedBotId,
    string TaskSummary,
    WorkStatus Status,
    int DurationMinutes,
    int ChangedFilesCount,
    bool IsRealPath,
    string Purpose = "",
    WorktreeRunStatus RunStatus = WorktreeRunStatus.Idle,
    AgentType? RunAgentType = null,
    string? RunSessionId = null,
    string RunPrompt = "",
    string RunSummary = "",
    DateTimeOffset? RunStartedAt = null,
    DateTimeOffset? RunCompletedAt = null,
    int? RunExitCode = null)
{
    public string StatusText => WorkStatusMetadata.ToDisplayText(Status);
    public string RunStatusText => WorktreeRunStatusMetadata.ToDisplayText(RunStatus);
    public string EffectivePurpose => string.IsNullOrWhiteSpace(Purpose) ? TaskSummary : Purpose;
    public string RunAgentBadge => RunAgentType.HasValue ? AgentTypeMetadata.ToBadgeText(RunAgentType.Value) : string.Empty;
    public bool HasRunSessionId => !string.IsNullOrWhiteSpace(RunSessionId);
    public bool HasRunSummary => !string.IsNullOrWhiteSpace(RunSummary);
    public bool HasRunActivity => RunStatus != WorktreeRunStatus.Idle || HasRunSummary || HasRunSessionId;
    public bool IsRunActive => RunStatus == WorktreeRunStatus.Running;
    public string EffectiveSummaryText => !string.IsNullOrWhiteSpace(RunSummary) ? RunSummary : EffectivePurpose;
}

public sealed record WorktreeCreateRequest(
    string ProjectId,
    string Name,
    string BranchName,
    string? Purpose = null,
    string? TicketId = null,
    string? AssignedBotId = null,
    string? Path = null,
    string? TaskSummary = null);

public sealed record WorktreeUpdateRequest(
    string? Purpose = null,
    string? TaskSummary = null,
    WorkStatus? Status = null,
    string? AssignedBotId = null);

public sealed record WorktreeRunRequest(
    string? Agent = null,
    string Prompt = "",
    string? BotId = null,
    string? ResumeSessionId = null);

public sealed record WorktreeRunStartResult(
    bool Succeeded,
    string Message,
    WorktreeModel? Worktree = null,
    bool IsConflict = false,
    bool IsNotFound = false);

public sealed record TicketCreateRequest(
    string Title,
    string? Summary = null,
    WorkStatus Status = WorkStatus.InProgress,
    IReadOnlyList<string>? RelatedProjectIds = null,
    IReadOnlyList<string>? ParticipantBotIds = null,
    bool IsApprovalPending = false,
    string? PendingApprovalNote = null);

public sealed record TicketUpdateRequest(
    string? Title = null,
    string? Summary = null,
    WorkStatus? Status = null,
    IReadOnlyList<string>? RelatedProjectIds = null,
    IReadOnlyList<string>? AddProjectIds = null,
    IReadOnlyList<string>? ParticipantBotIds = null,
    bool? IsApprovalPending = null,
    string? PendingApprovalNote = null);

public sealed record BotPolicySnapshot(
    bool RequireApprovalForCreate,
    bool RequireApprovalForDelete,
    bool SilentUpdate,
    bool AutoReadSoulAndMemory);

public sealed record BotHarnessDocumentStatus(
    string FileName,
    string FullPath,
    bool Exists);

public sealed record BotHarnessInfo(
    string HarnessPath,
    bool FolderExists,
    IReadOnlyList<BotHarnessDocumentStatus> Documents,
    BotPolicySnapshot? Policy,
    string? PolicyErrorMessage);

public sealed record GitBranchInfo(
    string Name,
    bool IsCurrent,
    bool IsRemote);

public sealed record GitOperationResult(
    bool Succeeded,
    string Message,
    string? CreatedPath = null,
    string? BranchName = null);

public sealed record SubtaskModel(
    string Id,
    string TicketId,
    string WorktreeId,
    string AssignedBotId,
    string Title,
    string Description,
    WorkStatus Status,
    int DurationMinutes);

public sealed record TicketModel(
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

public sealed record TicketScopeOption(
    string Id,
    string DisplayName,
    bool IsAll,
    string? TicketId)
{
    public static TicketScopeOption All { get; } = new("all", "전체", true, null);
}

public sealed record SidebarProjectGroup(
    ProjectModel Project,
    IReadOnlyList<WorktreeModel> Worktrees,
    bool ShowWorktrees)
{
    public int WorktreeCount => Worktrees.Count;
    public bool HasWorktrees => Worktrees.Count > 0;
    public bool ShowEmptyWorktreesHint => ShowWorktrees && Worktrees.Count == 0;
    public string WorktreeCountBadgeText => Worktrees.Count == 0 ? "워크트리 없음" : $"워크트리 {Worktrees.Count}";
}

public sealed record SidebarProjectCategory(
    ProjectGroupModel Group,
    IReadOnlyList<SidebarProjectGroup> Projects);

public sealed record TicketOpenProjectSummary(
    string ProjectId,
    string ProjectName,
    string RootPath,
    string DefaultBranch,
    int OpenWorktreeCount,
    WorkStatus Status,
    bool IsRealPath)
{
    public string StatusText => WorkStatusMetadata.ToDisplayText(Status);
    public string WorktreeCountLabel => OpenWorktreeCount == 0
        ? "워크트리 없음"
        : $"워크트리 {OpenWorktreeCount}";
}

public sealed record WorkflowStepModel(
    string BotId,
    string ActionNote = "");

public sealed record WorkflowRuleModel(
    string Id,
    string Condition,
    IReadOnlyList<WorkflowStepModel> Steps,
    string Guidance = "",
    bool IsEnabled = true,
    int Order = 0);

public sealed record WorkflowRuleCreateRequest(
    string Condition,
    IReadOnlyList<WorkflowStepModel>? Steps = null,
    string? Guidance = null,
    bool IsEnabled = true,
    IReadOnlyList<string>? TargetBotIds = null);

public sealed record WorkflowRuleUpdateRequest(
    string? Condition = null,
    IReadOnlyList<WorkflowStepModel>? Steps = null,
    string? Guidance = null,
    bool? IsEnabled = null,
    int? Order = null,
    IReadOnlyList<string>? TargetBotIds = null);

public sealed record BotUpdateRequest(
    string? Name = null,
    string? Role = null,
    BotRolePreset? RolePreset = null,
    AgentType? AgentType = null,
    string? Description = null,
    BotStatus? Status = null,
    string? CurrentActivity = null,
    string? HarnessPath = null);
