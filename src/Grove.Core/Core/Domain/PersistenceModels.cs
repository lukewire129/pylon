namespace Grove.Core.Core.Domain;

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
    string? TicketId = null,
    bool IsInSplitPane = false,
    bool HasTerminalSplit = false,
    string? TerminalSplitOrientation = null,
    string? TerminalSplitWorkingDirectory = null);

public sealed record AppUiState(
    AppThemeMode ThemeMode,
    string? LastSelectedTicketId,
    bool IsAllScope,
    List<PersistedTabEntry> OpenTabs,
    string? ActiveTabKey,
    string? SplitTabKey = null,
    string? SplitOrientation = null);

public sealed record AppPersistedState(
    int SchemaVersion,
    DateTimeOffset SavedAt,
    List<BotModel> Bots,
    List<ProjectGroupModel> ProjectGroups,
    List<ProjectModel> Projects,
    List<WorktreeModel> Worktrees,
    List<SubtaskModel> Subtasks,
    List<TicketModel> Tickets,
    AppUiState Ui,
    List<WorkflowRuleModel>? WorkflowRules = null)
{
    public const int CurrentSchemaVersion = 5;
}
