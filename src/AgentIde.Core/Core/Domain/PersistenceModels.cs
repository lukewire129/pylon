namespace AgentIde.Core.Core.Domain;

public enum PersistedTabKind
{
    AgentTerminal,
    PowerShellTerminal,
    TicketGraph,
    WorkflowProcess
}

public sealed record BotSessionState(
    string BotId,
    string LastWorkingDirectory,
    string LastTranscript,
    string? LastAgentSessionId,
    bool ResumeOnReopen,
    DateTimeOffset LastActiveAt);

public sealed record PersistedTabEntry(
    string TabKey,
    PersistedTabKind Kind,
    string Title,
    string? BotId = null,
    string? WorkingDirectory = null,
    string? Label = null,
    string? TicketId = null);

public sealed record AppUiState(
    AppThemeMode ThemeMode,
    string? LastSelectedTicketId,
    bool IsAllScope,
    List<PersistedTabEntry> OpenTabs,
    string? ActiveTabKey);

public sealed record AppPersistedState(
    int SchemaVersion,
    DateTimeOffset SavedAt,
    List<BotModel> Bots,
    List<ProjectGroupModel> ProjectGroups,
    List<ProjectModel> Projects,
    List<WorktreeModel> Worktrees,
    List<SubtaskModel> Subtasks,
    List<TicketModel> Tickets,
    List<A2AEvent> A2AEvents,
    List<BotProposalModel> BotProposals,
    AppUiState Ui,
    List<WorkflowRuleModel>? WorkflowRules = null)
{
    public const int CurrentSchemaVersion = 4;
}
