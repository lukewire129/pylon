namespace Pylon.Core.Domain;

public enum PersistedTabKind
{
    AgentTerminal,
    PowerShellTerminal,
    WorkGraph,
    AgentChat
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
    string? WorkId = null,
    bool IsInSplitPane = false,
    bool HasTerminalSplit = false,
    string? TerminalSplitOrientation = null,
    string? TerminalSplitWorkingDirectory = null,
    // The whole pane layout of a terminal tab (any number of splits); HasTerminalSplit and the two fields above
    // describe only its first split, for versions that read nothing else.
    Pylon.Core.Services.LayoutNode? TerminalLayout = null,
    // Chat tabs: which agent the conversation runs on (claude / agy / grok). Missing means claude.
    string? Agent = null);

public sealed record AppUiState(
    AppThemeMode ThemeMode,
    string? LastSelectedWorkId,
    bool IsAllScope,
    List<PersistedTabEntry> OpenTabs,
    string? ActiveTabKey,
    string? SplitTabKey = null,
    string? SplitOrientation = null,
    string? ScratchRootPath = null,
    string? DefaultAgent = null,
    List<string>? DisabledQuotaAgents = null,
    int? DaemonOrphanIdleMinutes = null,
    string? AgentOpenMode = null,
    string? WebLinkOpenMode = null,
    int? TerminalScrollSpeed = null);

public sealed record AppPersistedState(
    int SchemaVersion,
    DateTimeOffset SavedAt,
    List<BotModel> Bots,
    List<ProjectGroupModel> ProjectGroups,
    List<ProjectModel> Projects,
    List<WorktreeModel> Worktrees,
    List<SubtaskModel> Subtasks,
    List<WorkModel> Works,
    AppUiState Ui)
{
    /// <summary>
    /// 6: "tickets"/"ticketId" were renamed to "works"/"workId" (2026-12). Version 5 files written
    /// before that rename use the old names, which this build no longer reads.
    /// </summary>
    public const int CurrentSchemaVersion = 6;
}
