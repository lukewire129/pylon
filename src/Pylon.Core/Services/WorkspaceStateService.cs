using Pylon.Core.Domain;
using Pylon.Core.Plugins.SessionJournal;

namespace Pylon.Core.Services;

/// <summary>A workspace (project) removed from the list, with the worktrees that went with it.</summary>
public sealed record ProjectDeletedEventArgs(ProjectModel Project, IReadOnlyList<WorktreeModel> Worktrees);

/// <summary>Raised when an agent finishes a turn or session via hook, so file/git views can reload.</summary>
public sealed record AgentHookCompletedEventArgs(string TargetId, string TargetPath, string EventName);

public interface IWorkspaceStateService
{
    event EventHandler? StateChanged;

    /// <summary>Raised after <see cref="DeleteProject"/> removes a workspace, so its open terminals can be closed.</summary>
    event EventHandler<ProjectDeletedEventArgs>? ProjectDeleted;

    /// <summary>Raised after <see cref="DeleteWorktree"/> forgets a worktree, so per-worktree leftovers can be cleaned.</summary>
    event EventHandler<WorktreeModel>? WorktreeDeleted;

    /// <summary>Raised when an agent hook signals completion/failure/session end for a project or worktree.</summary>
    event EventHandler<AgentHookCompletedEventArgs>? AgentHookCompleted;

    AppUiState? InitialUiState { get; }
    bool HasLoadedPersistedState { get; }

    IReadOnlyList<BotModel> GetAllBots();
    BotModel GetChiefBot();
    IReadOnlyList<BotModel> GetSpecialistBots();
    bool IsChiefBot(string botId);
    IReadOnlyList<BotModel> GetBotsForScope(string? workId);
    IReadOnlyList<ProjectGroupModel> GetProjectGroups();
    IReadOnlyList<ProjectModel> GetAllProjects();
    IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? workId);
    IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? workId);
    IReadOnlyList<WorkOpenProjectSummary> GetOpenProjectsForWork(string workId);
    bool AttachProjectToWork(string workId, string projectId);
    IReadOnlyList<WorktreeModel> GetAllWorktrees();
    IReadOnlyList<WorktreeModel> GetWorktreesForWork(string workId);
    IReadOnlyList<WorkModel> GetWorks();
    WorkModel AddWork(WorkCreateRequest request);
    WorkModel? UpdateWork(string workId, WorkUpdateRequest request);

    BotModel? GetBot(string botId);
    ProjectModel? GetProject(string projectId);
    WorktreeModel? GetWorktree(string worktreeId);
    WorkModel? GetWork(string workId);

    WorkGraphSnapshot? BuildWorkGraph(string workId);

    ProjectGroupModel AddProjectGroup(string name);
    ProjectGroupModel? RenameProjectGroup(string groupId, string newName);
    ProjectGroupModel EnsureProjectGroup(string groupId, string name);
    ProjectModel? RenameProject(string projectId, string newName);
    bool DeleteProjectGroup(string groupId);
    ProjectModel? MoveProjectToGroup(string projectId, string targetGroupId);
    bool DeleteProject(string projectId);

    BotModel AddBot(string name, string role, AgentType agentType, string description, string? activeWorkId);
    BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeWorkId,
        string? harnessPath,
        BotRolePreset rolePreset,
        bool scaffoldHarness = true);

    BotModel? UpdateBot(string botId, BotUpdateRequest update);
    bool DeleteBot(string botId, bool preserveHarnessOnDisk = true);
    void UpdateBotLastWorkingDirectory(string botId, string workingDirectory);
    void UpdateWorktreeSessionTitle(string worktreeId, string sessionTitle);
    void SetWorktreeStatus(string worktreeId, WorkStatus status);

    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeWorkId, CancellationToken cancellationToken = default);
    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeWorkId, string? groupId, CancellationToken cancellationToken = default);
    WorktreeModel AddWorktree(WorktreeCreateRequest request);
    WorktreeModel? UpdateWorktreePurpose(string worktreeId, string purpose);
    WorktreeModel? UpdateWorktree(string worktreeId, WorktreeUpdateRequest request);
    bool DeleteWorktree(string worktreeId);
    WorktreeModel? UpdateWorktreeRunState(
        string worktreeId,
        WorktreeRunStatus runStatus,
        AgentType? runAgentType = null,
        string? runSessionId = null,
        string? runPrompt = null,
        string? runSummary = null,
        DateTimeOffset? runStartedAt = null,
        DateTimeOffset? runCompletedAt = null,
        int? runExitCode = null,
        WorkStatus? workStatus = null,
        string? assignedBotId = null,
        bool clearCompletedAt = false,
        bool persist = true,
        string? runTranscriptPath = null);
    ProjectModel? UpdateProjectRunState(
        string projectId,
        WorktreeRunStatus runStatus,
        AgentType? runAgentType = null,
        string? runSessionId = null,
        string? runTranscriptPath = null,
        bool persist = false);
    /// <summary>Applies an agent hook event to a worktree's run record (AgentRunRules) and persists it.</summary>
    WorktreeModel? ApplyAgentHook(string worktreeId, AgentHookFacts facts);
    /// <summary>Applies an agent hook event to a project's run record (AgentRunRules) and persists it.</summary>
    ProjectModel? ApplyAgentHookToProject(string projectId, AgentHookFacts facts);
    /// <summary>Clears "검토 요청" for a worktree or project run and persists it. Returns true when it was set.</summary>
    bool MarkAgentRunReviewed(string? worktreeId, string? projectId);
    ProjectModel? UpdateProjectRemoteSync(
        string projectId,
        int aheadCount,
        int behindCount);
    ProjectModel? UpdateProjectCurrentBranch(
        string projectId,
        string branchName);
    WorktreeModel? UpdateWorktreeBranch(
        string worktreeId,
        string branchName);
    IReadOnlyList<WorktreeModel> GetWorktreesForBot(string botId);
    IReadOnlyList<WorkModel> GetWorksForBot(string botId);
    Task<(WorktreeModel? Worktree, GitOperationResult GitResult)> CreateGitWorktreeAsync(
        string projectId,
        string name,
        string branchName,
        bool createNewBranch,
        string? baseBranch,
        string? targetPath,
        string? purpose,
        string? workId,
        CancellationToken cancellationToken = default);
    Task<GitOperationResult> CreateGitBranchAsync(
        string projectId,
        string branchName,
        string? baseBranch,
        bool checkoutAfterCreate,
        CancellationToken cancellationToken = default);
    bool ApproveWork(string workId);
    WorkModel? AppendWorkActivity(string workId, WorkActivityEntry entry, bool persist = true);
    IReadOnlyList<ChatMessageModel> GetChatMessages(string roomId);
    ChatMessageModel AppendChatMessage(ChatMessageModel message, bool persist = true);
    ProjectModel? UpdateProjectVerifyCommand(string projectId, string verifyCommand);
    ProjectModel? UpdateProjectSetupCommand(string projectId, string setupCommand);

    /// <summary>
    /// Remembers the SHA-256 of a <c>.pylon/setup.ps1</c> the user approved for this project.
    /// Returns null when the project is missing or the hash is not 64 hex characters.
    /// </summary>
    ProjectModel? ApproveWorktreeSetupScript(string projectId, string contentHash);
    bool CompleteWork(string workId, IReadOnlyList<string>? removedWorktreeIds = null);

    AppPersistedState CreatePersistedSnapshot(AppUiState uiState);
    void PersistState(AppUiState uiState);
}

public sealed class WorkspaceStateService : IWorkspaceStateService
{
    private readonly object _sync = new();
    private readonly IGitService _gitService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IAppStateStore? _appStateStore;
    private readonly bool _enableDiskHarnessSync;
    private readonly List<BotModel> _bots;
    private readonly List<ProjectGroupModel> _projectGroups;
    private readonly List<ProjectModel> _projects;
    private readonly List<WorktreeModel> _worktrees;
    private readonly List<SubtaskModel> _subtasks;
    private readonly List<WorkModel> _works;
    private readonly List<ChatMessageModel> _generalChatMessages = [];
    private readonly Dictionary<string, ProjectRunSnapshot> _syncedProjectRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorktreeRunSnapshot> _syncedWorktreeRuns = new(StringComparer.OrdinalIgnoreCase);
    private AppUiState _lastUiState;

    public event EventHandler? StateChanged;
    public event EventHandler<ProjectDeletedEventArgs>? ProjectDeleted;
    public event EventHandler<WorktreeModel>? WorktreeDeleted;
    public event EventHandler<AgentHookCompletedEventArgs>? AgentHookCompleted;

    public AppUiState? InitialUiState { get; }
    public bool HasLoadedPersistedState { get; }
    internal string? AppStateFilePath => _appStateStore?.StateFilePath;
    internal AppUiState CurrentUiState => _lastUiState;

    public WorkspaceStateService(
        IGitService gitService,
        SeedData? seedData = null,
        IBotHarnessService? botHarnessService = null,
        IAppStateStore? appStateStore = null)
    {
        _gitService = gitService;
        _enableDiskHarnessSync = botHarnessService is not null || appStateStore is not null;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _appStateStore = appStateStore;

        var loaded = seedData is null ? _appStateStore?.Load() : null;
        if (loaded is not null)
        {
            HasLoadedPersistedState = true;
            InitialUiState = loaded.Ui;
            _lastUiState = loaded.Ui;
            _bots = loaded.Bots ?? [];
            _projectGroups = loaded.ProjectGroups ?? [];
            // Preserve persisted RunStatus/RunLive (same as worktrees) because daemon-owned agents
            // survive GUI restarts and continue updating state.json while the UI is closed.
            _projects = (loaded.Projects ?? [])
                .Select(p => p with
                {
                    RemoteAheadCount = 0,
                    RemoteBehindCount = 0
                })
                .ToList();
            _worktrees = loaded.Worktrees ?? [];
            _subtasks = loaded.Subtasks ?? [];
            _works = loaded.Works ?? [];
            var migrated = loaded.SchemaVersion < AppPersistedState.CurrentSchemaVersion;
            var chiefInserted = EnsureChiefBotLocked();
            NormalizeAllWorktreesLocked();
            RecordSyncedRunsLocked(_projects, _worktrees);

            if (_enableDiskHarnessSync)
            {
                InitializeChiefHarness();
            }

            if ((migrated || chiefInserted) && _appStateStore is not null)
            {
                PersistState(_lastUiState);
            }

            return;
        }

        if (seedData is not null)
        {
            _bots = seedData.Bots;
            _projectGroups = seedData.ProjectGroups ?? [];
            _projects = seedData.Projects;
            _worktrees = seedData.Worktrees;
            _subtasks = seedData.Subtasks;
            _works = seedData.Works;
        }
        else
        {
            _bots = [SampleWorkspaceSeed.CreateDefaultChiefBot(_botHarnessService.GetDefaultHarnessPath("chief"))];
            _projectGroups = [];
            _projects = [];
            _worktrees = [];
            _subtasks = [];
            _works = [];
        }
        EnsureChiefBotLocked();
        NormalizeAllWorktreesLocked();

        if (_enableDiskHarnessSync)
        {
            InitializeChiefHarness();
        }

        var initialUi = new AppUiState(
            AppThemeMode.Dark,
            LastSelectedWorkId: null,
            IsAllScope: true,
            OpenTabs: [],
            ActiveTabKey: null,
            DisabledQuotaAgents: AgentTypeMetadata.AllQuotaAgentsDisabled());
        _lastUiState = initialUi;

        if (_appStateStore is not null)
        {
            PersistState(initialUi);
        }
    }

    public IReadOnlyList<BotModel> GetAllBots()
    {
        lock (_sync)
        {
            return _bots.ToList();
        }
    }

    public BotModel GetChiefBot()
    {
        lock (_sync)
        {
            var chief = _bots.FirstOrDefault(b => b.IsChief);
            if (chief is not null)
            {
                return chief;
            }

            EnsureChiefBotLocked();
            return _bots[0];
        }
    }

    public IReadOnlyList<BotModel> GetSpecialistBots()
    {
        lock (_sync)
        {
            return _bots.Where(b => !b.IsChief).ToList();
        }
    }

    public bool IsChiefBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        lock (_sync)
        {
            return _bots.Any(b => b.IsChief && string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<BotModel> GetBotsForScope(string? workId)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(workId))
            {
                return _bots.ToList();
            }

            var work = _works.FirstOrDefault(t => t.Id == workId);
            if (work is null)
            {
                return [];
            }

            var participantSet = work.ParticipantBotIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _bots.Where(b => participantSet.Contains(b.Id)).ToList();
        }
    }

    public IReadOnlyList<ProjectGroupModel> GetProjectGroups()
    {
        lock (_sync)
        {
            return _projectGroups.ToList();
        }
    }

    public ProjectGroupModel AddProjectGroup(string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("프로젝트 그룹 이름을 입력해 주세요.", nameof(name));
        }

        ProjectGroupModel group;
        lock (_sync)
        {
            var existing = _projectGroups.FirstOrDefault(
                g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            group = new ProjectGroupModel($"grp-{Guid.NewGuid().ToString("N")[..8]}", trimmed);
            _projectGroups.Add(group);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return group;
    }

    public ProjectGroupModel EnsureProjectGroup(string groupId, string name)
    {
        ProjectGroupModel group;
        var created = false;
        lock (_sync)
        {
            var existing = _projectGroups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            group = new ProjectGroupModel(groupId, name);
            _projectGroups.Add(group);
            created = true;
        }

        if (created)
        {
            PersistIfStoreConfigured();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return group;
    }

    public ProjectModel? RenameProject(string projectId, string newName)
    {
        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        ProjectModel updated;
        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            if (string.Equals(_projects[idx].Name, trimmed, StringComparison.Ordinal))
            {
                return _projects[idx];
            }

            updated = _projects[idx] with { Name = trimmed };
            _projects[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public ProjectGroupModel? RenameProjectGroup(string groupId, string newName)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return null;
        }

        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("그룹 이름을 입력해 주세요.", nameof(newName));
        }

        ProjectGroupModel? updated;
        lock (_sync)
        {
            var idx = _projectGroups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            if (_projectGroups.Any(g =>
                    !string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"같은 이름의 그룹('{trimmed}')이 이미 있습니다.", nameof(newName));
            }

            updated = _projectGroups[idx] with { Name = trimmed };
            _projectGroups[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public bool DeleteProjectGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId) ||
            string.Equals(groupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_sync)
        {
            var idx = _projectGroups.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            if (!_projectGroups.Any(g => string.Equals(g.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase)))
            {
                _projectGroups.Add(new ProjectGroupModel(DefaultProjectGroupIds.Uncategorized, "미분류", IsDefault: true));
            }

            for (var i = 0; i < _projects.Count; i++)
            {
                if (string.Equals(_projects[i].GroupId, groupId, StringComparison.OrdinalIgnoreCase))
                {
                    _projects[i] = _projects[i] with { GroupId = DefaultProjectGroupIds.Uncategorized };
                }
            }

            _projectGroups.RemoveAt(idx);
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public ProjectModel? MoveProjectToGroup(string projectId, string targetGroupId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(targetGroupId))
        {
            return null;
        }

        ProjectModel? updated;
        lock (_sync)
        {
            var projIdx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (projIdx < 0)
            {
                return null;
            }

            var groupExists = _projectGroups.Any(g => string.Equals(g.Id, targetGroupId, StringComparison.OrdinalIgnoreCase));
            if (!groupExists)
            {
                if (string.Equals(targetGroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
                {
                    _projectGroups.Add(new ProjectGroupModel(DefaultProjectGroupIds.Uncategorized, "미분류", IsDefault: true));
                }
                else
                {
                    return null;
                }
            }

            if (string.Equals(_projects[projIdx].GroupId, targetGroupId, StringComparison.OrdinalIgnoreCase))
            {
                return _projects[projIdx];
            }

            updated = _projects[projIdx] with { GroupId = targetGroupId };
            _projects[projIdx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public bool DeleteProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        ProjectModel removedProject;
        List<WorktreeModel> removedWorktrees;
        lock (_sync)
        {
            var found = _projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                return false;
            }

            removedProject = found;
            _projects.RemoveAll(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            removedWorktrees = _worktrees
                .Where(w => string.Equals(w.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var removedWtIds = removedWorktrees
                .Select(w => w.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _worktrees.RemoveAll(w => string.Equals(w.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
            _subtasks.RemoveAll(s => removedWtIds.Contains(s.WorktreeId));

            for (var i = 0; i < _works.Count; i++)
            {
                var work = _works[i];
                if (work.RelatedProjectIds.Any(pid => string.Equals(pid, projectId, StringComparison.OrdinalIgnoreCase)))
                {
                    _works[i] = work with
                    {
                        RelatedProjectIds = work.RelatedProjectIds
                            .Where(pid => !string.Equals(pid, projectId, StringComparison.OrdinalIgnoreCase))
                            .ToList()
                    };
                }
            }
        }

        PersistIfStoreConfigured();
        ProjectDeleted?.Invoke(this, new ProjectDeletedEventArgs(removedProject, removedWorktrees));
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public IReadOnlyList<ProjectModel> GetAllProjects()
    {
        lock (_sync)
        {
            return _projects.ToList();
        }
    }

    public IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? workId)
    {
        lock (_sync)
        {
            return BuildSidebarProjectItemsLocked(workId);
        }
    }

    public IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? workId)
    {
        lock (_sync)
        {
            var items = BuildSidebarProjectItemsLocked(workId);
            var isAllScope = string.IsNullOrWhiteSpace(workId);
            var categories = new List<SidebarProjectCategory>();
            var assignedProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in _projectGroups)
            {
                var groupProjects = items
                    .Where(item => string.Equals(item.Project.GroupId, group.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var item in groupProjects)
                {
                    assignedProjectIds.Add(item.Project.Id);
                }

                // In Work scope, hide empty groups; in All scope, show all groups so user sees newly added groups.
                if (isAllScope || groupProjects.Count > 0)
                {
                    categories.Add(new SidebarProjectCategory(group, groupProjects));
                }
            }

            var uncategorized = items
                .Where(item => !assignedProjectIds.Contains(item.Project.Id))
                .ToList();

            if (uncategorized.Count > 0)
            {
                var fallbackGroup = new ProjectGroupModel(DefaultProjectGroupIds.Uncategorized, "미분류", IsDefault: true);
                categories.Add(new SidebarProjectCategory(fallbackGroup, uncategorized));
            }

            return categories;
        }
    }

    private List<SidebarProjectGroup> BuildSidebarProjectItemsLocked(string? workId)
    {
        if (string.IsNullOrWhiteSpace(workId))
        {
            // All scope: show all projects with their existing worktrees so users can jump straight into any work/worktree.
            return _projects
                .Select(p =>
                {
                    var projectWorktrees = _worktrees
                        .Where(w => string.Equals(w.ProjectId, p.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    return new SidebarProjectGroup(p, projectWorktrees, ShowWorktrees: projectWorktrees.Count > 0);
                })
                .ToList();
        }

        var work = _works.FirstOrDefault(t => t.Id == workId);
        if (work is null)
        {
            return [];
        }

        var relatedIds = work.RelatedProjectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var wt in _worktrees)
        {
            if (string.Equals(wt.WorkId, workId, StringComparison.OrdinalIgnoreCase))
            {
                relatedIds.Add(wt.ProjectId);
            }
        }

        var groups = new List<SidebarProjectGroup>();

        foreach (var project in _projects)
        {
            if (!relatedIds.Contains(project.Id))
            {
                continue;
            }

            var projectWorktrees = _worktrees
                .Where(w => w.WorkId == workId && w.ProjectId == project.Id)
                .ToList();

            groups.Add(new SidebarProjectGroup(project, projectWorktrees, ShowWorktrees: true));
        }

        return groups;
    }

    public IReadOnlyList<WorkOpenProjectSummary> GetOpenProjectsForWork(string workId)
    {
        if (string.IsNullOrWhiteSpace(workId))
        {
            return [];
        }

        lock (_sync)
        {
            var work = _works.FirstOrDefault(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
            if (work is null)
            {
                return [];
            }

            return BuildOpenProjectsForWorkLocked(work);
        }
    }

    public bool AttachProjectToWork(string workId, string projectId)
    {
        if (string.IsNullOrWhiteSpace(workId) || string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        var changed = false;
        lock (_sync)
        {
            var workIndex = _works.FindIndex(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
            var project = _projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (workIndex < 0 || project is null)
            {
                return false;
            }

            var work = _works[workIndex];
            if (!work.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase))
            {
                var updated = work.RelatedProjectIds.Append(project.Id).ToList();
                _works[workIndex] = work with { RelatedProjectIds = updated };
                changed = true;
            }
        }

        if (changed)
        {
            PersistIfStoreConfigured();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public WorkModel? AppendWorkActivity(string workId, WorkActivityEntry entry, bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(workId) || entry is null)
        {
            return null;
        }

        WorkModel? updated = null;
        lock (_sync)
        {
            var idx = _works.FindIndex(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _works[idx];
            var log = current.SafeActivityLog.ToList();
            log.Add(entry);
            const int MaxActivityLogEntries = 100;
            if (log.Count > MaxActivityLogEntries)
            {
                log.RemoveRange(0, log.Count - MaxActivityLogEntries);
            }

            updated = current with { ActivityLog = log };
            _works[idx] = updated;
        }

        if (persist)
        {
            PersistIfStoreConfigured();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public IReadOnlyList<ChatMessageModel> GetChatMessages(string roomId)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(roomId) || string.Equals(roomId, "general", StringComparison.OrdinalIgnoreCase))
            {
                return _generalChatMessages.ToList();
            }

            var work = _works.FirstOrDefault(t => string.Equals(t.Id, roomId, StringComparison.OrdinalIgnoreCase));
            return work?.SafeChatMessages.ToList() ?? [];
        }
    }

    public ChatMessageModel AppendChatMessage(ChatMessageModel message, bool persist = true)
    {
        const int MaxChatMessagesPerRoom = 200;
        var normalizedRoom = string.IsNullOrWhiteSpace(message.RoomId) ? "general" : message.RoomId.Trim();
        var stored = message with { RoomId = normalizedRoom };

        lock (_sync)
        {
            if (string.Equals(normalizedRoom, "general", StringComparison.OrdinalIgnoreCase))
            {
                _generalChatMessages.Add(stored);
                if (_generalChatMessages.Count > MaxChatMessagesPerRoom)
                {
                    _generalChatMessages.RemoveRange(0, _generalChatMessages.Count - MaxChatMessagesPerRoom);
                }
            }
            else
            {
                var idx = _works.FindIndex(t => string.Equals(t.Id, normalizedRoom, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var current = _works[idx];
                    var messages = current.SafeChatMessages.ToList();
                    messages.Add(stored);
                    if (messages.Count > MaxChatMessagesPerRoom)
                    {
                        messages.RemoveRange(0, messages.Count - MaxChatMessagesPerRoom);
                    }

                    _works[idx] = current with { ChatMessages = messages };
                }
            }
        }

        if (persist && !string.Equals(normalizedRoom, "general", StringComparison.OrdinalIgnoreCase))
        {
            PersistIfStoreConfigured();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return stored;
    }

    public ProjectModel? UpdateProjectVerifyCommand(string projectId, string verifyCommand)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        ProjectModel? updated = null;
        var normalized = verifyCommand?.Trim() ?? string.Empty;

        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            if (string.Equals(_projects[idx].VerifyCommand, normalized, StringComparison.Ordinal))
            {
                return _projects[idx];
            }

            updated = _projects[idx] with { VerifyCommand = normalized };
            _projects[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public ProjectModel? UpdateProjectSetupCommand(string projectId, string setupCommand)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        ProjectModel? updated = null;
        var normalized = setupCommand?.Trim() ?? string.Empty;

        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            if (string.Equals(_projects[idx].SetupCommand, normalized, StringComparison.Ordinal))
            {
                return _projects[idx];
            }

            updated = _projects[idx] with { SetupCommand = normalized };
            _projects[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public ProjectModel? ApproveWorktreeSetupScript(string projectId, string contentHash)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !WorktreeSetupConfirmation.IsContentHash(contentHash))
        {
            return null;
        }

        ProjectModel? updated = null;
        var normalized = contentHash.Trim().ToLowerInvariant();

        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            if (string.Equals(_projects[idx].ApprovedSetupScriptHash, normalized, StringComparison.Ordinal))
            {
                return _projects[idx];
            }

            updated = _projects[idx] with { ApprovedSetupScriptHash = normalized };
            _projects[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public bool CompleteWork(string workId, IReadOnlyList<string>? removedWorktreeIds = null)
    {
        if (string.IsNullOrWhiteSpace(workId))
        {
            return false;
        }

        var removedSet = removedWorktreeIds is { Count: > 0 }
            ? new HashSet<string>(removedWorktreeIds, StringComparer.OrdinalIgnoreCase)
            : null;

        lock (_sync)
        {
            var idx = _works.FindIndex(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            var current = _works[idx];
            var log = current.SafeActivityLog.ToList();
            var removedCount = 0;

            if (removedSet is not null)
            {
                removedCount = _worktrees.RemoveAll(w =>
                    string.Equals(w.WorkId, workId, StringComparison.OrdinalIgnoreCase) &&
                    removedSet.Contains(w.Id));
            }

            for (var i = 0; i < _worktrees.Count; i++)
            {
                if (string.Equals(_worktrees[i].WorkId, workId, StringComparison.OrdinalIgnoreCase))
                {
                    _worktrees[i] = _worktrees[i] with { Status = WorkStatus.Completed };
                }
            }

            for (var i = 0; i < _subtasks.Count; i++)
            {
                if (string.Equals(_subtasks[i].WorkId, workId, StringComparison.OrdinalIgnoreCase))
                {
                    _subtasks[i] = _subtasks[i] with { Status = WorkStatus.Completed };
                }
            }

            var summaryBody = removedCount > 0
                ? $"작업이 완료 처리되었으며 연결된 워크트리 {removedCount}개를 정리했습니다."
                : "작업이 완료 처리되었습니다.";

            log.Add(new WorkActivityEntry(
                $"act-{Guid.NewGuid():N}",
                workId,
                null,
                "system",
                "작업 완료",
                summaryBody,
                DateTimeOffset.Now));

            _works[idx] = current with
            {
                Status = WorkStatus.Completed,
                IsApprovalPending = false,
                PendingApprovalNote = null,
                ActivityLog = log
            };
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private List<WorkOpenProjectSummary> BuildOpenProjectsForWorkLocked(WorkModel work)
    {
        var sidebarGroups = BuildSidebarProjectItemsLocked(work.Id);
        var summaries = new List<WorkOpenProjectSummary>(sidebarGroups.Count);

        foreach (var group in sidebarGroups)
        {
            var status = ComputeAggregateProjectStatus(group.Worktrees, work.Status);
            summaries.Add(new WorkOpenProjectSummary(
                group.Project.Id,
                group.Project.Name,
                group.Project.RootPath,
                group.Project.DefaultBranch,
                group.Worktrees.Count,
                status,
                group.Project.IsRealPath));
        }

        return summaries;
    }

    private static WorkStatus ComputeAggregateProjectStatus(
        IReadOnlyList<WorktreeModel> worktrees,
        WorkStatus fallbackStatus)
    {
        if (worktrees.Count == 0)
        {
            return fallbackStatus;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.PendingApproval))
        {
            return WorkStatus.PendingApproval;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.InProgress))
        {
            return WorkStatus.InProgress;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.Planned))
        {
            return WorkStatus.Planned;
        }

        return WorkStatus.Completed;
    }

    public IReadOnlyList<WorktreeModel> GetAllWorktrees()
    {
        lock (_sync)
        {
            return _worktrees.ToList();
        }
    }

    public IReadOnlyList<WorktreeModel> GetWorktreesForWork(string workId)
    {
        lock (_sync)
        {
            return _worktrees.Where(w => w.WorkId == workId).ToList();
        }
    }

    public IReadOnlyList<WorkModel> GetWorks()
    {
        lock (_sync)
        {
            return _works.ToList();
        }
    }

    public WorkModel AddWork(WorkCreateRequest request)
    {
        var title = request.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("작업 제목을 입력해 주세요.", nameof(request));
        }

        var (isValidFolder, resolvedFolderName, folderError) = PylonPaths.ValidateOrGenerateWorkFolderName(request.FolderName);
        if (!isValidFolder)
        {
            throw new ArgumentException(folderError ?? "작업 폴더 이름이 올바르지 않습니다.", nameof(request));
        }

        WorkModel created;
        lock (_sync)
        {
            var relatedProjects = NormalizeProjectIdsLocked(request.RelatedProjectIds);
            var participantBots = NormalizeBotIdsLocked(request.ParticipantBotIds);

            created = new WorkModel(
                $"work-{Guid.NewGuid().ToString("N")[..8]}",
                title,
                request.Summary?.Trim() ?? string.Empty,
                request.Status,
                request.IsApprovalPending,
                string.IsNullOrWhiteSpace(request.PendingApprovalNote) ? null : request.PendingApprovalNote.Trim(),
                participantBots,
                relatedProjects,
                DateTimeOffset.Now,
                FolderName: resolvedFolderName);

            _works.Insert(0, created);
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return created;
    }

    public WorkModel? UpdateWork(string workId, WorkUpdateRequest request)
    {
        if (string.IsNullOrWhiteSpace(workId))
        {
            return null;
        }

        WorkModel updated;
        lock (_sync)
        {
            var idx = _works.FindIndex(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _works[idx];
            var nextTitle = request.Title is null ? current.Title : request.Title.Trim();
            if (string.IsNullOrWhiteSpace(nextTitle))
            {
                throw new ArgumentException("작업 제목을 입력해 주세요.", nameof(request));
            }

            var nextRelatedProjects = request.RelatedProjectIds is not null
                ? NormalizeProjectIdsLocked(request.RelatedProjectIds)
                : current.RelatedProjectIds.ToList();

            if (request.AddProjectIds is { Count: > 0 })
            {
                var merged = nextRelatedProjects.ToList();
                foreach (var projectId in NormalizeProjectIdsLocked(request.AddProjectIds))
                {
                    if (!merged.Contains(projectId, StringComparer.OrdinalIgnoreCase))
                    {
                        merged.Add(projectId);
                    }
                }

                nextRelatedProjects = merged;
            }

            var nextParticipantBots = request.ParticipantBotIds is not null
                ? NormalizeBotIdsLocked(request.ParticipantBotIds)
                : current.ParticipantBotIds;

            updated = current with
            {
                Title = nextTitle,
                Summary = request.Summary is null ? current.Summary : request.Summary.Trim(),
                Status = request.Status ?? current.Status,
                IsApprovalPending = request.IsApprovalPending ?? current.IsApprovalPending,
                PendingApprovalNote = request.PendingApprovalNote is null
                    ? current.PendingApprovalNote
                    : (string.IsNullOrWhiteSpace(request.PendingApprovalNote) ? null : request.PendingApprovalNote.Trim()),
                RelatedProjectIds = nextRelatedProjects,
                ParticipantBotIds = nextParticipantBots
            };

            _works[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public BotModel? GetBot(string botId)
    {
        lock (_sync)
        {
            return _bots.FirstOrDefault(b => b.Id == botId);
        }
    }

    public ProjectModel? GetProject(string projectId)
    {
        lock (_sync)
        {
            return _projects.FirstOrDefault(p => p.Id == projectId);
        }
    }

    public WorktreeModel? GetWorktree(string worktreeId)
    {
        lock (_sync)
        {
            return _worktrees.FirstOrDefault(w => w.Id == worktreeId);
        }
    }

    public WorkModel? GetWork(string workId)
    {
        lock (_sync)
        {
            return _works.FirstOrDefault(t => t.Id == workId);
        }
    }

    public WorkGraphSnapshot? BuildWorkGraph(string workId)
    {
        lock (_sync)
        {
            var work = _works.FirstOrDefault(t => t.Id == workId);
            if (work is null)
            {
                return null;
            }

            var workBots = _bots
                .Where(b => work.ParticipantBotIds.Contains(b.Id))
                .ToList();
            var workProjects = _projects
                .Where(p => work.RelatedProjectIds.Contains(p.Id))
                .ToList();
            var workWorktrees = _worktrees
                .Where(w => w.WorkId == workId)
                .ToList();
            var workSubtasks = _subtasks
                .Where(s => s.WorkId == workId)
                .ToList();

            var botNameLookup = _bots.ToDictionary(b => b.Id, b => b.Name, StringComparer.OrdinalIgnoreCase);
            var projectNameLookup = _projects.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);
            var workBotIdSet = workBots
                .Select(b => b.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var edges = new List<GraphEdge>();
            var rawNodes = new List<GraphNode>();

            var hubId = $"hub:{work.Id}";
            var totalMinutes = workWorktrees.Sum(w => w.DurationMinutes);

            rawNodes.Add(new GraphNode(
                hubId,
                work.Title,
                work.StatusText,
                GraphNodeKind.WorkHub,
                work.Status,
                Math.Max(totalMinutes, 20),
                0,
                null,
                null,
                null,
                null,
                null,
                work.Summary,
                null));

            foreach (var bot in workBots)
            {
                var botNodeId = $"bot:{bot.Id}";
                var botDuration = workWorktrees
                    .Where(w => string.Equals(w.AssignedBotId, bot.Id, StringComparison.OrdinalIgnoreCase))
                    .Sum(w => w.DurationMinutes);
                var botWorkStatus = MapBotStatusToWorkStatus(bot.Status);

                rawNodes.Add(new GraphNode(
                    botNodeId,
                    bot.Name,
                    bot.Role,
                    GraphNodeKind.Bot,
                    botWorkStatus,
                    Math.Max(botDuration, 10),
                    0,
                    bot.Id,
                    bot.Name,
                    null,
                    null,
                    null,
                    bot.CurrentActivity,
                    bot.AgentBadge));

                edges.Add(new GraphEdge(
                    $"edge:{hubId}->{botNodeId}",
                    hubId,
                    botNodeId,
                    GraphEdgeKind.AssignedTo,
                    botWorkStatus,
                    bot.AgentBadge,
                    botWorkStatus is WorkStatus.InProgress or WorkStatus.PendingApproval));
            }

            foreach (var project in workProjects)
            {
                var projNodeId = $"proj:{project.Id}";
                var projMinutes = workWorktrees
                    .Where(w => w.ProjectId == project.Id)
                    .Sum(w => w.DurationMinutes);

                rawNodes.Add(new GraphNode(
                    projNodeId,
                    project.Name,
                    project.DefaultBranch,
                    GraphNodeKind.Project,
                    work.Status,
                    Math.Max(projMinutes, 12),
                    0,
                    null,
                    null,
                    null,
                    project.Id,
                    project.RootPath,
                    project.Description,
                    null));

                edges.Add(new GraphEdge(
                    $"edge:{hubId}->{projNodeId}",
                    hubId,
                    projNodeId,
                    GraphEdgeKind.Contains,
                    work.Status,
                    null,
                    false));
            }

            foreach (var wt in workWorktrees)
            {
                var wtNodeId = $"wt:{wt.Id}";
                var projNodeId = $"proj:{wt.ProjectId}";
                var primaryBotId = !string.IsNullOrWhiteSpace(wt.AssignedBotId) && botNameLookup.ContainsKey(wt.AssignedBotId)
                    ? wt.AssignedBotId
                    : null;
                var primaryBotName = primaryBotId is not null ? botNameLookup[primaryBotId] : null;
                projectNameLookup.TryGetValue(wt.ProjectId, out var projectName);

                rawNodes.Add(new GraphNode(
                    wtNodeId,
                    wt.Name,
                    wt.BranchName,
                    GraphNodeKind.Worktree,
                    wt.Status,
                    wt.DurationMinutes,
                    0,
                    primaryBotId,
                    primaryBotName,
                    wt.Id,
                    wt.ProjectId,
                    wt.Path,
                    wt.TaskSummary,
                    wt.RunAgentBadge,
                    wt.EffectivePurpose,
                    projectName,
                    wt.RunStatus,
                    wt.RunStatusText,
                    wt.RunSummary,
                    wt.RunSessionId,
                    wt.RunAgentBadge,
                    wt.RunStartedAt,
                    wt.RunCompletedAt));

                edges.Add(new GraphEdge(
                    $"edge:{projNodeId}->{wtNodeId}",
                    projNodeId,
                    wtNodeId,
                    GraphEdgeKind.Contains,
                    wt.Status,
                    null,
                    wt.Status is WorkStatus.InProgress or WorkStatus.PendingApproval || wt.IsRunActive));

                if (primaryBotId is not null && workBotIdSet.Contains(primaryBotId))
                {
                    var botNodeId = $"bot:{primaryBotId}";
                    edges.Add(new GraphEdge(
                        $"edge:{botNodeId}->{wtNodeId}",
                        botNodeId,
                        wtNodeId,
                        GraphEdgeKind.AssignedTo,
                        wt.Status,
                        primaryBotName,
                        wt.Status is WorkStatus.InProgress or WorkStatus.PendingApproval || wt.IsRunActive));
                }
            }

            foreach (var sub in workSubtasks)
            {
                var subNodeId = $"sub:{sub.Id}";
                var wtNodeId = $"wt:{sub.WorktreeId}";
                botNameLookup.TryGetValue(sub.AssignedBotId, out var assignedBotName);

                rawNodes.Add(new GraphNode(
                    subNodeId,
                    sub.Title,
                    $"{sub.DurationMinutes}분",
                    GraphNodeKind.Subtask,
                    sub.Status,
                    sub.DurationMinutes,
                    0,
                    sub.AssignedBotId,
                    assignedBotName,
                    sub.WorktreeId,
                    null,
                    null,
                    sub.Description,
                    null));

                edges.Add(new GraphEdge(
                    $"edge:{wtNodeId}->{subNodeId}",
                    wtNodeId,
                    subNodeId,
                    GraphEdgeKind.DependsOn,
                    sub.Status,
                    null,
                    sub.Status is WorkStatus.InProgress or WorkStatus.PendingApproval));
            }

            var degreeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var edge in edges)
            {
                degreeCounts[edge.SourceId] = degreeCounts.GetValueOrDefault(edge.SourceId) + 1;
                degreeCounts[edge.TargetId] = degreeCounts.GetValueOrDefault(edge.TargetId) + 1;
            }

            var finalNodes = rawNodes
                .Select(n => n with { ConnectionCount = degreeCounts.GetValueOrDefault(n.Id) })
                .ToList();

            var openProjects = BuildOpenProjectsForWorkLocked(work);

            return new WorkGraphSnapshot(
                work.Id,
                work.Title,
                work.Summary,
                work.Status,
                work.IsApprovalPending,
                work.PendingApprovalNote,
                finalNodes,
                edges,
                openProjects);
        }
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeWorkId)
    {
        return AddBot(
            name,
            role,
            agentType,
            description,
            activeWorkId,
            harnessPath: null,
            rolePreset: BotRolePreset.Custom,
            scaffoldHarness: false);
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeWorkId,
        string? harnessPath,
        BotRolePreset rolePreset,
        bool scaffoldHarness = true)
    {
        var trimmedName = name.Trim();
        var effectiveRole = string.IsNullOrWhiteSpace(role)
            ? BotRolePresetMetadata.GetDefaultRoleSummary(rolePreset)
            : role.Trim();
        var effectiveHarness = string.IsNullOrWhiteSpace(harnessPath)
            ? _botHarnessService.GetDefaultHarnessPath(trimmedName)
            : Path.GetFullPath(harnessPath.Trim());

        var bot = new BotModel(
            $"bot-{Guid.NewGuid().ToString("N")[..8]}",
            trimmedName,
            effectiveRole,
            agentType,
            string.IsNullOrWhiteSpace(description) ? "사용자가 추가한 에이전트 봇" : description.Trim(),
            BotStatus.Idle,
            "세션 대기 중",
            effectiveHarness,
            rolePreset);

        if (scaffoldHarness)
        {
            _botHarnessService.ScaffoldHarness(bot);
        }

        lock (_sync)
        {
            _bots.Add(bot);

            if (!string.IsNullOrWhiteSpace(activeWorkId))
            {
                var idx = _works.FindIndex(t => t.Id == activeWorkId);
                if (idx >= 0)
                {
                    var current = _works[idx];
                    var updatedParticipants = current.ParticipantBotIds.Append(bot.Id).Distinct().ToList();
                    _works[idx] = current with { ParticipantBotIds = updatedParticipants };
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return bot;
    }

    public BotModel? UpdateBot(string botId, BotUpdateRequest update)
    {
        BotModel? updated;
        lock (_sync)
        {
            var idx = _bots.FindIndex(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _bots[idx];
            updated = current with
            {
                Name = string.IsNullOrWhiteSpace(update.Name) ? current.Name : update.Name.Trim(),
                Role = string.IsNullOrWhiteSpace(update.Role) ? current.Role : update.Role.Trim(),
                RolePreset = update.RolePreset ?? current.RolePreset,
                AgentType = update.AgentType ?? current.AgentType,
                Description = update.Description is null ? current.Description : update.Description.Trim(),
                Status = update.Status ?? current.Status,
                CurrentActivity = update.CurrentActivity is null ? current.CurrentActivity : update.CurrentActivity.Trim(),
                HarnessPath = string.IsNullOrWhiteSpace(update.HarnessPath)
                    ? current.HarnessPath
                    : Path.GetFullPath(update.HarnessPath.Trim()),
                IsChief = current.IsChief
            };

            _bots[idx] = updated;
        }

        BotHarnessService.SyncBotMetadataIfExists(updated);
        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public bool DeleteBot(string botId, bool preserveHarnessOnDisk = true)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        BotModel? removedBot;
        lock (_sync)
        {
            var botIdx = _bots.FindIndex(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (botIdx < 0 || _bots[botIdx].IsChief)
            {
                return false;
            }

            removedBot = _bots[botIdx];
            _bots.RemoveAt(botIdx);

            for (var i = 0; i < _works.Count; i++)
            {
                if (_works[i].ParticipantBotIds.Contains(removedBot.Id, StringComparer.OrdinalIgnoreCase))
                {
                    var filtered = _works[i].ParticipantBotIds
                        .Where(id => !string.Equals(id, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    _works[i] = _works[i] with { ParticipantBotIds = filtered };
                }
            }

            for (var i = 0; i < _worktrees.Count; i++)
            {
                if (string.Equals(_worktrees[i].AssignedBotId, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _worktrees[i] = _worktrees[i] with { AssignedBotId = string.Empty };
                }
            }

            for (var i = 0; i < _subtasks.Count; i++)
            {
                if (string.Equals(_subtasks[i].AssignedBotId, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _subtasks[i] = _subtasks[i] with { AssignedBotId = string.Empty };
                }
            }
        }

        if (!preserveHarnessOnDisk)
        {
            _botHarnessService.DeleteHarnessDirectory(removedBot.HarnessPath);
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void UpdateBotLastWorkingDirectory(string botId, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return;
        }

        var normalized = Path.GetFullPath(workingDirectory.Trim());
        lock (_sync)
        {
            var idx = _bots.FindIndex(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && !string.Equals(_bots[idx].LastWorkingDirectory, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _bots[idx] = _bots[idx] with { LastWorkingDirectory = normalized };
            }
        }
    }

    public void UpdateWorktreeSessionTitle(string worktreeId, string sessionTitle)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) || string.IsNullOrWhiteSpace(sessionTitle))
        {
            return;
        }

        var normalized = sessionTitle.Trim();
        var changed = false;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && !string.Equals(_worktrees[idx].SessionTitle, normalized, StringComparison.Ordinal))
            {
                _worktrees[idx] = _worktrees[idx] with { SessionTitle = normalized };
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetWorktreeStatus(string worktreeId, WorkStatus status)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return;
        }

        var changed = false;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && _worktrees[idx].Status != status && _worktrees[idx].Status != WorkStatus.Completed)
            {
                _worktrees[idx] = _worktrees[idx] with { Status = status };
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public AppPersistedState CreatePersistedSnapshot(AppUiState uiState)
    {
        lock (_sync)
        {
            return new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.Now,
                _bots.ToList(),
                _projectGroups.ToList(),
                _projects.ToList(),
                _worktrees.ToList(),
                _subtasks.ToList(),
                _works.ToList(),
                uiState);
        }
    }

    public void PersistState(AppUiState uiState)
    {
        lock (_sync)
        {
            _lastUiState = uiState;
        }

        if (_appStateStore is null)
        {
            return;
        }

        if (_appStateStore is JsonAppStateStore jsonStore)
        {
            AppPersistedState? saved = null;
            var wrote = jsonStore.SaveOrUpdate(onDisk =>
            {
                lock (_sync)
                {
                    if (onDisk is not null)
                    {
                        MergeExternalRunStateLocked(onDisk);
                    }

                    saved = new AppPersistedState(
                        AppPersistedState.CurrentSchemaVersion,
                        DateTimeOffset.Now,
                        _bots.ToList(),
                        _projectGroups.ToList(),
                        _projects.ToList(),
                        _worktrees.ToList(),
                        _subtasks.ToList(),
                        _works.ToList(),
                        uiState);
                    return saved;
                }
            }, allowOverwriteUnreadable: !HasLoadedPersistedState);

            if (wrote && saved is not null)
            {
                lock (_sync)
                {
                    RecordSyncedRunsLocked(saved.Projects, saved.Worktrees);
                }
            }

            return;
        }

        var snapshot = CreatePersistedSnapshot(uiState);
        _appStateStore.Save(snapshot);
        lock (_sync)
        {
            RecordSyncedRunsLocked(snapshot.Projects, snapshot.Worktrees);
        }
    }

    /// <summary>
    /// Resets stale persisted <see cref="WorktreeRunStatus.Running"/> / <see cref="WorktreeRunStatus.Waiting"/>
    /// statuses back to <see cref="WorktreeRunStatus.Idle"/> when the daemon confirms no live agent/child
    /// session is running in that project or worktree folder.
    /// </summary>
    public bool ReconcileLiveDaemonSessions(
        IReadOnlyList<DaemonSessionInfo> liveSessions,
        IReadOnlySet<string>? activeLocalKeys = null)
    {
        ArgumentNullException.ThrowIfNull(liveSessions);

        var changed = false;
        lock (_sync)
        {
            var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var session in liveSessions)
            {
                if (!session.IsRunning || (string.IsNullOrWhiteSpace(session.ActiveAgent) && !session.HasActiveChildProcess))
                {
                    continue;
                }

                var (wt, proj) = AgentRunRules.ResolveTarget(null, null, session.WorkingDirectory, _worktrees, _projects);
                if (wt is not null)
                {
                    liveKeys.Add($"wt:{wt.Id}");
                }
                else if (proj is not null)
                {
                    liveKeys.Add($"proj:{proj.Id}");
                }
            }

            if (activeLocalKeys is not null)
            {
                foreach (var key in activeLocalKeys)
                {
                    liveKeys.Add(key);
                }
            }

            for (var i = 0; i < _projects.Count; i++)
            {
                var p = _projects[i];
                if (p.RunStatus is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting &&
                    !liveKeys.Contains($"proj:{p.Id}"))
                {
                    _projects[i] = p with { RunStatus = WorktreeRunStatus.Idle, RunLive = string.Empty };
                    changed = true;
                }
            }

            for (var i = 0; i < _worktrees.Count; i++)
            {
                var w = _worktrees[i];
                if (w.RunStatus is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting &&
                    !liveKeys.Contains($"wt:{w.Id}"))
                {
                    _worktrees[i] = w with { RunStatus = WorktreeRunStatus.Idle, RunLive = string.Empty };
                    changed = true;
                }
            }
        }

        if (changed)
        {
            PersistIfStoreConfigured();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    private void RecordSyncedRunsLocked(IEnumerable<ProjectModel> projects, IEnumerable<WorktreeModel> worktrees)
    {
        _syncedProjectRuns.Clear();
        foreach (var project in projects)
        {
            _syncedProjectRuns[project.Id] = ProjectRunSnapshot.From(project);
        }

        _syncedWorktreeRuns.Clear();
        foreach (var worktree in worktrees)
        {
            _syncedWorktreeRuns[worktree.Id] = WorktreeRunSnapshot.From(worktree);
        }
    }

    private void MergeExternalRunStateLocked(AppPersistedState onDisk)
    {
        if (onDisk.Projects is { Count: > 0 })
        {
            var diskProjects = onDisk.Projects.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < _projects.Count; i++)
            {
                var local = _projects[i];
                if (!diskProjects.TryGetValue(local.Id, out var disk))
                {
                    continue;
                }

                var localRun = ProjectRunSnapshot.From(local);
                var diskRun = ProjectRunSnapshot.From(disk);
                if (Equals(localRun, diskRun))
                {
                    continue;
                }

                // Preserve disk's run state when another process (e.g. daemon hook) updated it
                // and this process has not modified the project's run state since last sync.
                if (_syncedProjectRuns.TryGetValue(local.Id, out var synced) && Equals(localRun, synced))
                {
                    _projects[i] = diskRun.ApplyTo(local);
                }
            }
        }

        if (onDisk.Worktrees is { Count: > 0 })
        {
            var diskWorktrees = onDisk.Worktrees.ToDictionary(w => w.Id, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < _worktrees.Count; i++)
            {
                var local = _worktrees[i];
                if (!diskWorktrees.TryGetValue(local.Id, out var disk))
                {
                    continue;
                }

                var localRun = WorktreeRunSnapshot.From(local);
                var diskRun = WorktreeRunSnapshot.From(disk);
                if (Equals(localRun, diskRun))
                {
                    continue;
                }

                if (_syncedWorktreeRuns.TryGetValue(local.Id, out var synced) && Equals(localRun, synced))
                {
                    _worktrees[i] = diskRun.ApplyTo(local);
                }
            }
        }
    }

    private sealed record ProjectRunSnapshot(
        WorktreeRunStatus RunStatus,
        AgentType? RunAgentType,
        string? RunSessionId,
        string? RunTranscriptPath,
        bool RunNeedsReview,
        bool RunSessionFromPylon,
        bool RunEnded,
        string RunLive)
    {
        public static ProjectRunSnapshot From(ProjectModel p) => new(
            p.RunStatus,
            p.RunAgentType,
            p.RunSessionId,
            p.RunTranscriptPath,
            p.RunNeedsReview,
            p.RunSessionFromPylon,
            p.RunEnded,
            p.RunLive);

        public ProjectModel ApplyTo(ProjectModel p) => p with
        {
            RunStatus = RunStatus,
            RunAgentType = RunAgentType,
            RunSessionId = RunSessionId,
            RunTranscriptPath = RunTranscriptPath,
            RunNeedsReview = RunNeedsReview,
            RunSessionFromPylon = RunSessionFromPylon,
            RunEnded = RunEnded,
            RunLive = RunLive
        };
    }

    private sealed record WorktreeRunSnapshot(
        WorktreeRunStatus RunStatus,
        AgentType? RunAgentType,
        string? RunSessionId,
        string RunSummary,
        DateTimeOffset? RunStartedAt,
        DateTimeOffset? RunCompletedAt,
        int? RunExitCode,
        string? RunTranscriptPath,
        bool RunNeedsReview,
        bool RunEnded,
        string RunLive,
        int DurationMinutes,
        WorkStatus Status)
    {
        public static WorktreeRunSnapshot From(WorktreeModel w) => new(
            w.RunStatus,
            w.RunAgentType,
            w.RunSessionId,
            w.RunSummary,
            w.RunStartedAt,
            w.RunCompletedAt,
            w.RunExitCode,
            w.RunTranscriptPath,
            w.RunNeedsReview,
            w.RunEnded,
            w.RunLive,
            w.DurationMinutes,
            w.Status);

        public WorktreeModel ApplyTo(WorktreeModel w) => w with
        {
            RunStatus = RunStatus,
            RunAgentType = RunAgentType,
            RunSessionId = RunSessionId,
            RunSummary = RunSummary,
            RunStartedAt = RunStartedAt,
            RunCompletedAt = RunCompletedAt,
            RunExitCode = RunExitCode,
            RunTranscriptPath = RunTranscriptPath,
            RunNeedsReview = RunNeedsReview,
            RunEnded = RunEnded,
            RunLive = RunLive,
            DurationMinutes = DurationMinutes,
            Status = Status
        };
    }

    /// <summary>
    /// Writes the current state to disk now. For a process with no shell around the service (the TUI while the
    /// desktop app is closed): there nobody listens to <see cref="StateChanged"/> and saves on its behalf.
    /// </summary>
    public void PersistNow() => PersistIfStoreConfigured();

    private void PersistIfStoreConfigured()
    {
        if (_appStateStore is null)
        {
            return;
        }

        AppUiState uiSnapshot;
        lock (_sync)
        {
            uiSnapshot = _lastUiState;
        }

        PersistState(uiSnapshot);
    }

    public Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeWorkId,
        CancellationToken cancellationToken = default)
    {
        return RegisterLocalProjectAsync(folderPath, activeWorkId, groupId: null, cancellationToken);
    }

    public async Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeWorkId,
        string? groupId,
        CancellationToken cancellationToken = default)
    {
        var normalized = Path.GetFullPath(folderPath.Trim());
        var folderName = Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName))
        {
            folderName = normalized;
        }

        var branch = await _gitService.GetCurrentBranchAsync(normalized, cancellationToken);
        var discoveredWorktrees = await _gitService.ListWorktreesAsync(normalized, cancellationToken);

        ProjectModel registered;
        lock (_sync)
        {
            var targetGroupId = ResolveGroupIdLocked(groupId);
            var existingIdx = _projects.FindIndex(
                p => string.Equals(p.RootPath, normalized, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                var existing = _projects[existingIdx];
                if (!string.IsNullOrWhiteSpace(groupId) && !string.Equals(existing.GroupId, targetGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    existing = existing with { GroupId = targetGroupId };
                    _projects[existingIdx] = existing;
                }

                registered = existing;
            }
            else
            {
                registered = new ProjectModel(
                    $"proj-{Guid.NewGuid().ToString("N")[..8]}",
                    folderName,
                    normalized,
                    branch,
                    "로컬 디스크에서 등록한 Git 프로젝트",
                    Directory.Exists(normalized),
                    targetGroupId);
                _projects.Add(registered);
            }

            if (!string.IsNullOrWhiteSpace(activeWorkId))
            {
                var workIndex = _works.FindIndex(t => t.Id == activeWorkId);
                if (workIndex >= 0)
                {
                    var work = _works[workIndex];
                    if (!work.RelatedProjectIds.Contains(registered.Id))
                    {
                        var updatedProjects = work.RelatedProjectIds.Append(registered.Id).ToList();
                        _works[workIndex] = work with { RelatedProjectIds = updatedProjects };
                    }

                    var wtSource = discoveredWorktrees.Count > 0
                        ? discoveredWorktrees
                        : [new DiscoveredWorktree(normalized, branch)];

                    foreach (var wt in wtSource)
                    {
                        var alreadyExists = _worktrees.Any(
                            existingWt => existingWt.WorkId == activeWorkId &&
                                          string.Equals(existingWt.Path, wt.Path, StringComparison.OrdinalIgnoreCase));
                        if (alreadyExists)
                        {
                            continue;
                        }

                        var wtName = Path.GetFileName(wt.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.IsNullOrWhiteSpace(wtName))
                        {
                            wtName = registered.Name;
                        }

                        _worktrees.Add(new WorktreeModel(
                            $"wt-{Guid.NewGuid().ToString("N")[..8]}",
                            registered.Id,
                            activeWorkId,
                            wtName,
                            wt.Branch,
                            wt.Path,
                            string.Empty,
                            $"로컬 워크트리 ({wt.Branch})",
                            WorkStatus.InProgress,
                            10,
                            0,
                            Directory.Exists(wt.Path),
                            Purpose: string.Empty));
                    }
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return registered;
    }

    public WorktreeModel AddWorktree(WorktreeCreateRequest request)
    {
        return AddWorktreeCore(request, isRealPathOverride: null);
    }

    private WorktreeModel AddWorktreeCore(WorktreeCreateRequest request, bool? isRealPathOverride)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectId))
        {
            throw new ArgumentException("프로젝트를 선택해 주세요.", nameof(request));
        }

        var trimmedName = request.Name.Trim();
        var trimmedBranch = request.BranchName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            throw new ArgumentException("워크트리 이름을 입력해 주세요.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            throw new ArgumentException("브랜치 이름을 입력해 주세요.", nameof(request));
        }

        var trimmedPurpose = request.Purpose?.Trim() ?? string.Empty;

        WorktreeModel created;
        lock (_sync)
        {
            var project = _projects.FirstOrDefault(p => string.Equals(p.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"프로젝트를 찾을 수 없습니다: {request.ProjectId}");

            var targetWorkId = !string.IsNullOrWhiteSpace(request.WorkId) &&
                                 _works.Any(t => string.Equals(t.Id, request.WorkId, StringComparison.OrdinalIgnoreCase))
                ? request.WorkId.Trim()
                : string.Empty; // no work: the worktree belongs to its project only

            var assignedBotId = ResolveSingleBotIdLocked(request.AssignedBotId);

            var effectivePath = !string.IsNullOrWhiteSpace(request.Path)
                ? Path.GetFullPath(request.Path.Trim())
                : Path.Combine(project.RootPath, ".wt", trimmedName);

            var taskSummary = !string.IsNullOrWhiteSpace(request.TaskSummary)
                ? request.TaskSummary.Trim()
                : (!string.IsNullOrWhiteSpace(trimmedPurpose)
                    ? trimmedPurpose
                    : $"새 워크트리 ({trimmedBranch})");

            created = new WorktreeModel(
                $"wt-{Guid.NewGuid().ToString("N")[..8]}",
                project.Id,
                targetWorkId,
                trimmedName,
                trimmedBranch,
                effectivePath,
                assignedBotId,
                taskSummary,
                WorkStatus.InProgress,
                DurationMinutes: 1,
                ChangedFilesCount: 0,
                IsRealPath: isRealPathOverride ?? Directory.Exists(effectivePath),
                Purpose: trimmedPurpose);

            _worktrees.Add(created);

            var workIndex = _works.FindIndex(t => string.Equals(t.Id, targetWorkId, StringComparison.OrdinalIgnoreCase));
            if (workIndex >= 0)
            {
                var work = _works[workIndex];
                var relatedProjects = work.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                    ? work.RelatedProjectIds
                    : work.RelatedProjectIds.Append(project.Id).ToList();

                _works[workIndex] = work with { RelatedProjectIds = relatedProjects };
                if (!string.IsNullOrWhiteSpace(assignedBotId))
                {
                    EnsureWorkIncludesBotsLocked(targetWorkId, [assignedBotId]);
                }
            }
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return created;
    }

    public WorktreeModel? UpdateWorktreePurpose(string worktreeId, string purpose)
    {
        return UpdateWorktree(worktreeId, new WorktreeUpdateRequest(Purpose: purpose));
    }

    public WorktreeModel? UpdateWorktree(string worktreeId, WorktreeUpdateRequest request)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        WorktreeModel? updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _worktrees[idx];
            var nextPurpose = request.Purpose is null ? current.Purpose : request.Purpose.Trim();
            var nextAssignedBotId = request.AssignedBotId is null
                ? ResolveSingleBotIdLocked(current.AssignedBotId)
                : ResolveSingleBotIdLocked(request.AssignedBotId);

            updated = current with
            {
                Purpose = nextPurpose,
                TaskSummary = request.TaskSummary is null ? current.TaskSummary : request.TaskSummary.Trim(),
                Status = request.Status ?? current.Status,
                AssignedBotId = nextAssignedBotId
            };

            _worktrees[idx] = updated;
            if (!string.IsNullOrWhiteSpace(nextAssignedBotId))
            {
                EnsureWorkIncludesBotsLocked(current.WorkId, [nextAssignedBotId]);
            }
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public bool DeleteWorktree(string worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return false;
        }

        WorktreeModel removedWorktree;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            removedWorktree = _worktrees[idx];
            _worktrees.RemoveAt(idx);
            _subtasks.RemoveAll(s => string.Equals(s.WorktreeId, removedWorktree.Id, StringComparison.OrdinalIgnoreCase));
        }

        PersistIfStoreConfigured();
        WorktreeDeleted?.Invoke(this, removedWorktree);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public WorktreeModel? UpdateWorktreeRunState(
        string worktreeId,
        WorktreeRunStatus runStatus,
        AgentType? runAgentType = null,
        string? runSessionId = null,
        string? runPrompt = null,
        string? runSummary = null,
        DateTimeOffset? runStartedAt = null,
        DateTimeOffset? runCompletedAt = null,
        int? runExitCode = null,
        WorkStatus? workStatus = null,
        string? assignedBotId = null,
        bool clearCompletedAt = false,
        bool persist = true,
        string? runTranscriptPath = null)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        WorktreeModel updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _worktrees[idx];
            var nextAssigned = assignedBotId is not null
                ? ResolveSingleBotIdLocked(assignedBotId)
                : current.AssignedBotId;
            var nextStarted = runStartedAt ?? current.RunStartedAt;
            var nextCompleted = clearCompletedAt ? null : (runCompletedAt ?? current.RunCompletedAt);
            var nextDuration = current.DurationMinutes;
            if (nextStarted.HasValue && nextCompleted.HasValue && nextCompleted.Value >= nextStarted.Value)
            {
                nextDuration = Math.Max(1, (int)Math.Ceiling((nextCompleted.Value - nextStarted.Value).TotalMinutes));
            }

            updated = current with
            {
                RunStatus = runStatus,
                RunLive = string.Empty, // set from outside the hooks: whatever the terminals reported no longer holds
                RunNeedsReview = AgentReviewRules.Next(current.RunNeedsReview, current.RunStatus, runStatus),
                RunAgentType = runAgentType ?? current.RunAgentType,
                RunSessionId = !string.IsNullOrWhiteSpace(runSessionId) ? runSessionId.Trim() : current.RunSessionId,
                RunTranscriptPath = !string.IsNullOrWhiteSpace(runTranscriptPath) ? runTranscriptPath.Trim() : current.RunTranscriptPath,
                RunPrompt = runPrompt is not null ? runPrompt.Trim() : current.RunPrompt,
                RunSummary = runSummary is not null ? runSummary.Trim() : current.RunSummary,
                RunStartedAt = nextStarted,
                RunCompletedAt = nextCompleted,
                RunExitCode = clearCompletedAt ? null : (runExitCode ?? current.RunExitCode),
                Status = workStatus ?? current.Status,
                AssignedBotId = nextAssigned,
                DurationMinutes = nextDuration
            };

            _worktrees[idx] = updated;
            if (!string.IsNullOrWhiteSpace(nextAssigned))
            {
                EnsureWorkIncludesBotsLocked(current.WorkId, [nextAssigned]);
            }
        }

        if (persist)
        {
            PersistIfStoreConfigured();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }


    public ProjectModel? UpdateProjectRunState(
        string projectId,
        WorktreeRunStatus runStatus,
        AgentType? runAgentType = null,
        string? runSessionId = null,
        string? runTranscriptPath = null,
        bool persist = false)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        ProjectModel updated;
        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _projects[idx];
            var hasNewSession = !string.IsNullOrWhiteSpace(runSessionId);
            updated = current with
            {
                RunStatus = runStatus,
                RunLive = string.Empty, // set from outside the hooks: whatever the terminals reported no longer holds
                RunNeedsReview = AgentReviewRules.Next(current.RunNeedsReview, current.RunStatus, runStatus),
                RunAgentType = runAgentType ?? current.RunAgentType,
                RunSessionId = hasNewSession ? runSessionId!.Trim() : current.RunSessionId,
                // Hook events reach here only from Pylon-launched agents (the hook script filters the rest).
                RunSessionFromPylon = hasNewSession || current.RunSessionFromPylon,
                RunTranscriptPath = !string.IsNullOrWhiteSpace(runTranscriptPath) ? runTranscriptPath.Trim() : current.RunTranscriptPath
            };
            _projects[idx] = updated;
        }

        if (persist)
        {
            PersistIfStoreConfigured();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public WorktreeModel? ApplyAgentHook(string worktreeId, AgentHookFacts facts)
    {
        WorktreeModel current;
        WorktreeModel updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            current = _worktrees[idx];
            updated = AgentRunRules.Apply(current, facts);
            _worktrees[idx] = updated;
        }

        if (!Equals(updated, current))
        {
            // Always persist: the `pylon` TUI reads run status from state.json, not from this process.
            PersistIfStoreConfigured();
            NoteThenAnnounce(() => TryNoteWorktree(updated, facts));
        }

        if (IsHookCompletionEvent(facts.Event))
        {
            AgentHookCompleted?.Invoke(this, new AgentHookCompletedEventArgs(updated.Id, updated.Path, facts.Event));
        }

        return updated;
    }

    /// <summary>Reloads projects from disk so the background core sees newly pinned scratch pads without writing state.json.</summary>
    public void ReloadProjectsFromStore()
    {
        if (_appStateStore?.Load() is not { } loaded)
        {
            return;
        }

        lock (_sync)
        {
            _projects.Clear();
            _projects.AddRange(loaded.Projects ?? []);
            _projectGroups.Clear();
            _projectGroups.AddRange(loaded.ProjectGroups ?? []);
            if (loaded.Ui is not null)
            {
                _lastUiState = loaded.Ui;
            }
        }
    }

    public ProjectModel? ApplyAgentHookToProject(string projectId, AgentHookFacts facts)
    {
        ProjectModel current;
        ProjectModel updated;
        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            current = _projects[idx];
            updated = AgentRunRules.Apply(current, facts);
            _projects[idx] = updated;
        }

        if (!Equals(updated, current))
        {
            PersistIfStoreConfigured();
            NoteThenAnnounce(() => TryNoteProject(updated, facts));
        }

        if (IsHookCompletionEvent(facts.Event))
        {
            AgentHookCompleted?.Invoke(this, new AgentHookCompletedEventArgs(updated.Id, updated.RootPath, facts.Event));
        }

        return updated;
    }

    /// <summary>
    /// Writes the hook to the hook log, then tells listeners the state changed. In that order: the attention
    /// queue is rebuilt on the change and reads the state and the log together. With the log written second,
    /// that pass could see a wait whose hook was not in the log yet, and show a permission request as a plain
    /// wait until the next change. Listeners hear about the change even when the note fails.
    /// </summary>
    private void NoteThenAnnounce(Action note)
    {
        try
        {
            note();
        }
        finally
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool IsHookCompletionEvent(string? eventName) =>
        eventName is "stop" or "turn_complete" or "completed" or "failed" or "error" or "session_end";

    // Best-effort. A disk error here must not fail the hook that already updated the run.
    private void TryNoteWorktree(WorktreeModel worktree, AgentHookFacts facts)
    {
        if (SessionJournalRecording.IsSuppressed || _appStateStore is null)
        {
            return;
        }

        try
        {
            var projectName = GetProject(worktree.ProjectId)?.Name;
            var record = HookTracking.FromWorktree(worktree, projectName, facts);
            if (record is not null)
            {
                SessionJournalStore.TryAppend(_appStateStore.StateFilePath, record);
            }
        }
        catch (IOException)
        {
            // Briefing notes are optional.
        }
        catch (UnauthorizedAccessException)
        {
            // Briefing notes are optional.
        }
    }

    private void TryNoteProject(ProjectModel project, AgentHookFacts facts)
    {
        if (SessionJournalRecording.IsSuppressed || _appStateStore is null)
        {
            return;
        }

        try
        {
            var record = HookTracking.FromProject(project, facts);
            if (record is not null)
            {
                SessionJournalStore.TryAppend(_appStateStore.StateFilePath, record);
            }
        }
        catch (IOException)
        {
            // Briefing notes are optional.
        }
        catch (UnauthorizedAccessException)
        {
            // Briefing notes are optional.
        }
    }

    public bool MarkAgentRunReviewed(string? worktreeId, string? projectId)
    {
        var changed = false;
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(worktreeId))
            {
                var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && _worktrees[idx].RunNeedsReview)
                {
                    _worktrees[idx] = _worktrees[idx] with { RunNeedsReview = false };
                    changed = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(projectId))
            {
                var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && _projects[idx].RunNeedsReview)
                {
                    _projects[idx] = _projects[idx] with { RunNeedsReview = false };
                    changed = true;
                }
            }
        }

        if (changed)
        {
            PersistIfStoreConfigured();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }


    public IReadOnlyList<WorktreeModel> GetWorktreesForBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return [];
        }

        lock (_sync)
        {
            return _worktrees
                .Where(w => string.Equals(w.AssignedBotId, botId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public IReadOnlyList<WorkModel> GetWorksForBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return [];
        }

        lock (_sync)
        {
            return _works
                .Where(t => t.ParticipantBotIds.Contains(botId, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public async Task<(WorktreeModel? Worktree, GitOperationResult GitResult)> CreateGitWorktreeAsync(
        string projectId,
        string name,
        string branchName,
        bool createNewBranch,
        string? baseBranch,
        string? targetPath,
        string? purpose,
        string? workId,
        CancellationToken cancellationToken = default)
    {
        var project = GetProject(projectId);
        if (project is null)
        {
            return (null, new GitOperationResult(false, $"프로젝트를 찾을 수 없습니다: {projectId}"));
        }

        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return (null, new GitOperationResult(false, "워크트리 이름을 입력해 주세요."));
        }

        var trimmedBranch = branchName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            return (null, new GitOperationResult(false, "브랜치 이름을 입력해 주세요."));
        }

        // A work groups the same branch across several repositories. A worktree cut from a project joins
        // the work in scope only while that work is still open; otherwise it simply belongs to its project.
        var work = !string.IsNullOrWhiteSpace(workId) ? GetWork(workId) : null;
        if (work?.Status == WorkStatus.Completed)
        {
            work = null;
        }

        var resolvedTargetPath = ResolveNewWorktreeTargetPath(project.Name, work?.EffectiveFolderName, trimmedName, targetPath);
        var gitResult = await _gitService.AddWorktreeAsync(
            project.RootPath,
            resolvedTargetPath,
            trimmedBranch,
            createNewBranch,
            baseBranch,
            cancellationToken);

        if (!gitResult.Succeeded)
        {
            return (null, gitResult);
        }

        var createdPath = gitResult.CreatedPath ?? resolvedTargetPath;
        // Local config is copied. .pylon/setup.ps1 is not executed here: that file is the new
        // checkout's script, and only the desktop shell runs it after WorktreeSetupConfirmation.
        // CLI, TUI, hooks, the local API, and agent start stop at this method, so they never
        // launch the script. With no confirmation UI, skipping it is the safe default.
        var bootstrapCopy = await Task.Run(
            () => WorktreeBootstrapService.CopyIncludedFiles(project.RootPath, createdPath),
            cancellationToken);

        var created = AddWorktreeCore(
            new WorktreeCreateRequest(
                project.Id,
                trimmedName,
                gitResult.BranchName ?? trimmedBranch,
                Purpose: purpose,
                WorkId: work?.Id,
                AssignedBotId: null,
                Path: createdPath,
                TaskSummary: null),
            isRealPathOverride: true);

        var resultMessage = string.IsNullOrWhiteSpace(bootstrapCopy.Summary)
            ? gitResult.Message
            : $"{gitResult.Message} · {bootstrapCopy.Summary}";

        return (created, gitResult with { Message = resultMessage });
    }

    public async Task<GitOperationResult> CreateGitBranchAsync(
        string projectId,
        string branchName,
        string? baseBranch,
        bool checkoutAfterCreate,
        CancellationToken cancellationToken = default)
    {
        var project = GetProject(projectId);
        if (project is null)
        {
            return new GitOperationResult(false, $"프로젝트를 찾을 수 없습니다: {projectId}");
        }

        var gitResult = await _gitService.CreateBranchAsync(
            project.RootPath,
            branchName,
            baseBranch,
            checkoutAfterCreate,
            cancellationToken);

        if (!gitResult.Succeeded)
        {
            return gitResult;
        }

        if (checkoutAfterCreate)
        {
            var nextBranch = gitResult.BranchName ?? branchName.Trim();
            var updatedAny = false;
            lock (_sync)
            {
                for (var i = 0; i < _projects.Count; i++)
                {
                    if (string.Equals(_projects[i].Id, project.Id, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(_projects[i].DefaultBranch, nextBranch, StringComparison.Ordinal))
                    {
                        _projects[i] = _projects[i] with { DefaultBranch = nextBranch };
                        updatedAny = true;
                    }
                }

                for (var i = 0; i < _worktrees.Count; i++)
                {
                    var wt = _worktrees[i];
                    if (string.Equals(wt.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                        PathsEqual(wt.Path, project.RootPath))
                    {
                        _worktrees[i] = wt with { BranchName = nextBranch };
                        updatedAny = true;
                    }
                }
            }

            if (updatedAny)
            {
                PersistIfStoreConfigured();
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        return gitResult;
    }

    public bool ApproveWork(string workId)
    {
        var changed = false;

        lock (_sync)
        {
            var workIndex = _works.FindIndex(t => t.Id == workId);
            if (workIndex < 0)
            {
                return false;
            }

            var work = _works[workIndex];
            if (!work.IsApprovalPending)
            {
                return false;
            }

            _works[workIndex] = work with
            {
                IsApprovalPending = false,
                PendingApprovalNote = null,
                Status = WorkStatus.InProgress
            };

            for (var i = 0; i < _worktrees.Count; i++)
            {
                if (_worktrees[i].WorkId == workId && _worktrees[i].Status == WorkStatus.PendingApproval)
                {
                    _worktrees[i] = _worktrees[i] with { Status = WorkStatus.InProgress };
                }
            }

            for (var i = 0; i < _subtasks.Count; i++)
            {
                if (_subtasks[i].WorkId == workId && _subtasks[i].Status == WorkStatus.PendingApproval)
                {
                    _subtasks[i] = _subtasks[i] with { Status = WorkStatus.Completed };
                }
            }

            for (var i = 0; i < _bots.Count; i++)
            {
                if (work.ParticipantBotIds.Contains(_bots[i].Id) && _bots[i].Status == BotStatus.WaitingApproval)
                {
                    _bots[i] = _bots[i] with
                    {
                        Status = BotStatus.Working,
                        CurrentActivity = "승인 완료 — 후속 작업 진행 중"
                    };
                }
            }

            changed = true;
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public ProjectModel? UpdateProjectRemoteSync(string projectId, int aheadCount, int behindCount)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        var safeAhead = Math.Max(0, aheadCount);
        var safeBehind = Math.Max(0, behindCount);
        ProjectModel updated;
        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _projects[idx];
            if (current.RemoteAheadCount == safeAhead && current.RemoteBehindCount == safeBehind)
            {
                return current;
            }

            updated = current with
            {
                RemoteAheadCount = safeAhead,
                RemoteBehindCount = safeBehind
            };
            _projects[idx] = updated;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public ProjectModel? UpdateProjectCurrentBranch(string projectId, string branchName)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(branchName))
        {
            return null;
        }

        var normalizedBranch = branchName.Trim();
        ProjectModel updated;
        lock (_sync)
        {
            var idx = _projects.FindIndex(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _projects[idx];
            var branchChanged = !string.Equals(current.DefaultBranch, normalizedBranch, StringComparison.Ordinal);
            var rootWorktreeChanged = false;
            for (var i = 0; i < _worktrees.Count; i++)
            {
                var wt = _worktrees[i];
                if (string.Equals(wt.ProjectId, current.Id, StringComparison.OrdinalIgnoreCase) &&
                    PathsEqual(wt.Path, current.RootPath) &&
                    !string.Equals(wt.BranchName, normalizedBranch, StringComparison.Ordinal))
                {
                    _worktrees[i] = wt with { BranchName = normalizedBranch };
                    rootWorktreeChanged = true;
                }
            }

            if (!branchChanged && !rootWorktreeChanged)
            {
                return current;
            }

            updated = branchChanged ? current with { DefaultBranch = normalizedBranch } : current;
            _projects[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public WorktreeModel? UpdateWorktreeBranch(string worktreeId, string branchName)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) || string.IsNullOrWhiteSpace(branchName))
        {
            return null;
        }

        var normalizedBranch = branchName.Trim();
        WorktreeModel updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _worktrees[idx];
            if (string.Equals(current.BranchName, normalizedBranch, StringComparison.Ordinal))
            {
                return current;
            }

            updated = current with { BranchName = normalizedBranch };
            _worktrees[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    private bool EnsureChiefBotLocked()
    {
        var chiefIdx = _bots.FindIndex(b => b.IsChief);
        if (chiefIdx < 0)
        {
            chiefIdx = _bots.FindIndex(b => string.Equals(b.Id, DefaultBotIds.Chief, StringComparison.OrdinalIgnoreCase));
        }

        var inserted = false;
        BotModel chief;
        if (chiefIdx >= 0)
        {
            var existing = _bots[chiefIdx];
            var harnessPath = string.IsNullOrWhiteSpace(existing.HarnessPath)
                ? _botHarnessService.GetDefaultHarnessPath("chief")
                : existing.HarnessPath;
            chief = existing with
            {
                IsChief = true,
                HarnessPath = harnessPath
            };
            _bots.RemoveAt(chiefIdx);
        }
        else
        {
            chief = SampleWorkspaceSeed.CreateDefaultChiefBot(_botHarnessService.GetDefaultHarnessPath("chief"));
            inserted = true;
        }

        // Enforce single Chief invariant and pin Chief at index 0.
        for (var i = 0; i < _bots.Count; i++)
        {
            if (_bots[i].IsChief)
            {
                _bots[i] = _bots[i] with { IsChief = false };
            }
        }

        _bots.Insert(0, chief);
        return inserted;
    }

    private void InitializeChiefHarness()
    {
        try
        {
            BotModel chief;
            List<BotModel> specialists;
            lock (_sync)
            {
                chief = _bots.First(b => b.IsChief);
                specialists = _bots.Where(b => !b.IsChief).ToList();
            }

            _botHarnessService.ScaffoldHarness(chief);
            foreach (var specialist in specialists)
            {
                try
                {
                    _botHarnessService.MigrateLegacyGuidance(specialist);
                }
                catch
                {
                    // Keep initialization resilient per bot harness.
                }
            }
        }
        catch
        {
            // Keep initialization resilient if harness path is temporarily inaccessible.
        }
    }

    private void NormalizeAllWorktreesLocked()
    {
        for (var i = 0; i < _worktrees.Count; i++)
        {
            var wt = _worktrees[i];
            var normalizedAssigned = ResolveSingleBotIdLocked(wt.AssignedBotId);

            if (!string.Equals(wt.AssignedBotId, normalizedAssigned, StringComparison.Ordinal))
            {
                _worktrees[i] = wt with { AssignedBotId = normalizedAssigned };
            }
        }
    }

    private string ResolveSingleBotIdLocked(string? candidateId)
    {
        if (string.IsNullOrWhiteSpace(candidateId))
        {
            return string.Empty;
        }

        var trimmed = candidateId.Trim();
        var matchedBot = _bots.FirstOrDefault(b => string.Equals(b.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        return matchedBot?.Id ?? string.Empty;
    }

    private IReadOnlyList<string> NormalizeProjectIdsLocked(IEnumerable<string>? candidateIds)
    {
        if (candidateIds is null)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawId in candidateIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                continue;
            }

            var trimmed = rawId.Trim();
            var matchedProject = _projects.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (matchedProject is null || !seen.Add(matchedProject.Id))
            {
                continue;
            }

            result.Add(matchedProject.Id);
        }

        return result.Count == 0 ? Array.Empty<string>() : result;
    }

    private IReadOnlyList<string> NormalizeBotIdsLocked(IEnumerable<string>? candidateIds)
    {
        if (candidateIds is null)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawId in candidateIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                continue;
            }

            var trimmed = rawId.Trim();
            var matchedBot = _bots.FirstOrDefault(b => string.Equals(b.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (matchedBot is null || !seen.Add(matchedBot.Id))
            {
                continue;
            }

            result.Add(matchedBot.Id);
        }

        return result.Count == 0 ? Array.Empty<string>() : result;
    }

    private void EnsureWorkIncludesBotsLocked(string? workId, IReadOnlyList<string> botIds)
    {
        if (string.IsNullOrWhiteSpace(workId) || botIds.Count == 0)
        {
            return;
        }

        var workIndex = _works.FindIndex(t => string.Equals(t.Id, workId, StringComparison.OrdinalIgnoreCase));
        if (workIndex < 0)
        {
            return;
        }

        var work = _works[workIndex];
        var updatedParticipants = work.ParticipantBotIds.ToList();
        var changed = false;

        foreach (var botId in botIds)
        {
            if (!updatedParticipants.Contains(botId, StringComparer.OrdinalIgnoreCase))
            {
                updatedParticipants.Add(botId);
                changed = true;
            }
        }

        if (changed)
        {
            _works[workIndex] = work with { ParticipantBotIds = updatedParticipants };
        }
    }

    private static string ResolveNewWorktreeTargetPath(
        string projectName,
        string? workFolderName,
        string worktreeName,
        string? requestedTargetPath)
    {
        if (!string.IsNullOrWhiteSpace(requestedTargetPath))
        {
            return requestedTargetPath.Trim();
        }

        return PylonPaths.BuildDefaultWorktreePath(workFolderName, projectName, worktreeName);
    }

    private static bool PathsEqual(string leftPath, string rightPath)
    {
        if (string.IsNullOrWhiteSpace(leftPath) || string.IsNullOrWhiteSpace(rightPath))
        {
            return false;
        }

        try
        {
            var normalizedLeft = Path.GetFullPath(leftPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedRight = Path.GetFullPath(rightPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(leftPath.Trim(), rightPath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private string ResolveGroupIdLocked(string? requestedGroupId)
    {
        if (!string.IsNullOrWhiteSpace(requestedGroupId) &&
            !string.Equals(requestedGroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase) &&
            _projectGroups.Any(g => string.Equals(g.Id, requestedGroupId, StringComparison.OrdinalIgnoreCase)))
        {
            return requestedGroupId;
        }

        return DefaultProjectGroupIds.Uncategorized;
    }

    private static WorkStatus MapBotStatusToWorkStatus(BotStatus status)
    {
        return status switch
        {
            BotStatus.Working => WorkStatus.InProgress,
            BotStatus.WaitingApproval => WorkStatus.PendingApproval,
            BotStatus.Idle => WorkStatus.Completed,
            BotStatus.Offline => WorkStatus.Planned,
            _ => WorkStatus.Planned
        };
    }
}
