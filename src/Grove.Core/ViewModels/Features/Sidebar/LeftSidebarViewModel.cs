using System.Collections.ObjectModel;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Grove.Core.ViewModels.Features.Sidebar;

public enum WorktreeCreationMode
{
    NewWorktree,
    NewBranchOnly
}

public enum AgentActivityBucket
{
    WaitingForUser = 0,
    NeedsReview = 1,
    Running = 2,
    IdleOrReviewed = 3
}

public sealed record SidebarAgentActivityItem(
    string Key,
    string ProjectId,
    string ProjectName,
    string? WorktreeId,
    string? WorktreeName,
    AgentType? AgentType,
    AgentActivityBucket Bucket,
    string StatusColorKey)
{
    public bool HasAgentLogo => AgentType is Core.Domain.AgentType.Claude
        or Core.Domain.AgentType.Codex
        or Core.Domain.AgentType.Agy;

    public string DisplayText => string.IsNullOrWhiteSpace(WorktreeName)
        ? ProjectName
        : $"{ProjectName} - {WorktreeName}";
}

public sealed class SidebarAgentActivityGroup
{
    public AgentActivityBucket Bucket { get; }
    public string Title { get; }
    public string AccentKey { get; }
    public ObservableCollection<SidebarAgentActivityItem> Items { get; } = [];
    public int Count => Items.Count;

    public SidebarAgentActivityGroup(
        AgentActivityBucket bucket,
        string title,
        string accentKey,
        IEnumerable<SidebarAgentActivityItem> items)
    {
        Bucket = bucket;
        Title = title;
        AccentKey = accentKey;
        foreach (var item in items)
        {
            Items.Add(item);
        }
    }
}

public sealed partial class ProjectGroupNodeViewModel : ObservableObject
{
    public ProjectGroupModel Group { get; }
    public ObservableCollection<SidebarProjectGroup> Projects { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _renameDraft = string.Empty;

    public bool IsUncategorized => string.Equals(Group.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase);
    public bool ShowHeader { get; }
    public bool CanDelete => !IsUncategorized;

    public int ProjectCount => Projects.Count;
    public bool IsEmpty => Projects.Count == 0;

    public ProjectGroupNodeViewModel(
        ProjectGroupModel group,
        IReadOnlyList<SidebarProjectGroup> projects,
        bool isExpanded = true,
        bool showHeader = true)
    {
        Group = group;
        ShowHeader = showHeader && !IsUncategorized;
        foreach (var item in projects)
        {
            Projects.Add(item);
        }

        _isExpanded = Projects.Count > 0 && (IsUncategorized || isExpanded);
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (IsEmpty)
        {
            IsExpanded = false;
            return;
        }

        IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    private void BeginRename()
    {
        RenameDraft = Group.Name;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CancelRename()
    {
        IsRenaming = false;
        RenameDraft = Group.Name;
    }

    public override string ToString() => Group.Name;
}

public sealed partial class LeftSidebarViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly IFolderPickerService _folderPicker;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IGitService _gitService;
    private readonly Dictionary<string, bool> _groupExpandedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _refreshSync = new();

    private string? _activeTicketId;
    private bool _hasManualHarnessPath;
    private bool _isUpdatingHarnessProgrammatically;
    private bool _hasManualWorktreeBranch;
    private bool _isUpdatingWorktreeBranchProgrammatically;
    private bool _hasManualWorktreePath;
    private bool _isUpdatingWorktreePathProgrammatically;
    private CancellationTokenSource? _branchLoadCts;

    public ObservableCollection<BotModel> Bots { get; } = [];
    public ObservableCollection<SidebarProjectGroup> ProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupNodeViewModel> GroupedProjects { get; } = [];
    public ObservableCollection<ProjectGroupModel> AvailableProjectGroups { get; } = [];
    public ObservableCollection<TicketOpenProjectSummary> OpenTicketProjects { get; } = [];
    public ObservableCollection<ProjectModel> UnattachedProjectsForTicket { get; } = [];
    public ObservableCollection<GitBranchInfo> AvailableBaseBranches { get; } = [];
    public ObservableCollection<string> AvailableLocalBranches { get; } = [];
    public ObservableCollection<SidebarAgentActivityGroup> AgentActivityGroups { get; } = [];
    public bool HasAgentActivities => AgentActivityGroups.Count > 0;

    private readonly Dictionary<string, AgentType> _liveTerminalAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentType> _daemonAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (AgentType AgentType, string SessionKey)> _detachedDaemonAgents = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private BotModel? _chiefBot;

    [ObservableProperty]
    private int _openTicketProjectCount;

    [ObservableProperty]
    private int _openTicketWorktreeCount;

    [ObservableProperty]
    private bool _hasNoOpenTicketProjects;

    [ObservableProperty]
    private bool _hasUnattachedProjectsForTicket;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AttachSelectedProjectToTicketCommand))]
    private ProjectModel? _selectedProjectToAttachToTicket;

    public IReadOnlyList<AgentType> AvailableAgentTypes { get; } =
    [
        AgentType.Claude,
        AgentType.Codex,
        AgentType.Agy,
        AgentType.Copilot,
        AgentType.ScriptOnly
    ];

    public IReadOnlyList<BotRolePreset> AvailableRolePresets { get; } =
    [
        BotRolePreset.Orchestrator,
        BotRolePreset.Backend,
        BotRolePreset.Frontend,
        BotRolePreset.QA,
        BotRolePreset.Custom
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeEmptyProjectsHint))]
    private bool _isAllScope = true;

    [ObservableProperty]
    private string _botsSectionSubtitle = "전체";

    [ObservableProperty]
    private string _projectsSectionSubtitle = "원본 작업공간";

    [ObservableProperty]
    private bool _hasNoBots;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeEmptyProjectsHint))]
    private bool _hasNoProjectGroups;

    public bool ShowAllScopeEmptyProjectsHint => IsAllScope && HasNoProjectGroups;

    // Add Bot Dialog state
    [ObservableProperty]
    private bool _isAddBotDialogOpen;

    [ObservableProperty]
    private string _newBotName = string.Empty;

    [ObservableProperty]
    private BotRolePreset _newBotRolePreset = BotRolePreset.Custom;

    [ObservableProperty]
    private string _newBotRole = string.Empty;

    [ObservableProperty]
    private AgentType _newBotAgentType = AgentType.Claude;

    [ObservableProperty]
    private string _newBotHarnessPath = string.Empty;

    [ObservableProperty]
    private string _newBotDescription = string.Empty;

    [ObservableProperty]
    private string? _addBotValidationError;

    // Add Project Group Dialog state
    [ObservableProperty]
    private bool _isAddGroupDialogOpen;

    [ObservableProperty]
    private string _newGroupName = string.Empty;

    [ObservableProperty]
    private string? _addGroupValidationError;

    // Add Project Dialog state
    [ObservableProperty]
    private bool _isAddProjectDialogOpen;

    [ObservableProperty]
    private ProjectGroupModel? _selectedProjectGroupForAdd;

    [ObservableProperty]
    private string _newProjectFolderPath = string.Empty;

    [ObservableProperty]
    private string? _addProjectValidationError;

    // Add Worktree / Branch Dialog state
    [ObservableProperty]
    private bool _isAddWorktreeDialogOpen;

    [ObservableProperty]
    private ProjectModel? _targetProjectForNewWorktree;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewWorktreeMode))]
    [NotifyPropertyChangedFor(nameof(IsNewBranchOnlyMode))]
    [NotifyPropertyChangedFor(nameof(WorktreeDialogConfirmButtonText))]
    private WorktreeCreationMode _worktreeDialogMode = WorktreeCreationMode.NewWorktree;

    [ObservableProperty]
    private bool _isTargetProjectGitRepository = true;

    [ObservableProperty]
    private bool _isLoadingGitBranches;

    [ObservableProperty]
    private bool _useExistingBranchForWorktree;

    [ObservableProperty]
    private string _newWorktreeName = string.Empty;

    [ObservableProperty]
    private string _newWorktreeBranch = string.Empty;

    [ObservableProperty]
    private string? _selectedBaseBranch;

    [ObservableProperty]
    private string? _selectedExistingBranch;

    [ObservableProperty]
    private string _newWorktreePath = string.Empty;

    [ObservableProperty]
    private string _newWorktreePurpose = string.Empty;

    [ObservableProperty]
    private bool _checkoutNewBranchImmediately = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddWorktreeCommand))]
    private bool _isCreatingWorktreeOrBranch;

    [ObservableProperty]
    private string? _addWorktreeValidationError;

    [ObservableProperty]
    private string? _selectedBotId;

    [ObservableProperty]
    private string? _selectedProjectId;

    [ObservableProperty]
    private string? _selectedWorktreeId;

    public bool IsNewWorktreeMode => WorktreeDialogMode == WorktreeCreationMode.NewWorktree;
    public bool IsNewBranchOnlyMode => WorktreeDialogMode == WorktreeCreationMode.NewBranchOnly;
    public string WorktreeDialogConfirmButtonText => IsNewWorktreeMode ? "워크트리 생성" : "브랜치 생성";

    public event EventHandler<BotModel>? BotClicked;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessFileRequested;
    public event EventHandler? WorkflowProcessRequested;
    public event EventHandler<ProjectModel>? ProjectClicked;
    public event EventHandler<ProjectModel>? ProjectTerminalOpenRequested;
    public event EventHandler<WorktreeModel>? WorktreeClicked;
    public event EventHandler<WorktreeModel>? WorktreeCreated;

    /// <summary>"워크트리 정리..." from the worktree's context menu.</summary>
    public event EventHandler<WorktreeModel>? WorktreeCleanupRequested;

    public void RequestWorktreeCleanup(WorktreeModel? worktree)
    {
        if (worktree is not null)
        {
            WorktreeCleanupRequested?.Invoke(this, worktree);
        }
    }
    public event EventHandler<(ProjectModel Project, string BranchName, bool CheckedOut)>? BranchCreated;
    public event EventHandler<string>? StatusNotice;
    public event EventHandler<(SidebarAgentActivityItem Item, string? DetachedSessionKey)>? AgentActivityKillRequested;

    public LeftSidebarViewModel(
        IWorkspaceStateService workspaceState,
        IFolderPickerService folderPicker,
        IBotHarnessService? botHarnessService = null,
        IGitService? gitService = null)
    {
        _workspaceState = workspaceState;
        _folderPicker = folderPicker;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _gitService = gitService ?? new GitService();
    }

    partial void OnNewBotNameChanged(string value)
    {
        if (_hasManualHarnessPath)
        {
            return;
        }

        SetHarnessPathProgrammatically(_botHarnessService.GetDefaultHarnessPath(value));
    }

    partial void OnNewBotHarnessPathChanged(string value)
    {
        if (_isUpdatingHarnessProgrammatically)
        {
            return;
        }

        var suggested = _botHarnessService.GetDefaultHarnessPath(NewBotName);
        _hasManualHarnessPath = !string.IsNullOrWhiteSpace(value) &&
            !string.Equals(value.Trim(), suggested, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnNewBotRolePresetChanged(BotRolePreset value)
    {
        if (string.IsNullOrWhiteSpace(NewBotRole) || IsPresetDefaultRole(NewBotRole))
        {
            NewBotRole = BotRolePresetMetadata.GetDefaultRoleSummary(value);
        }
    }

    partial void OnNewWorktreeNameChanged(string value)
    {
        if (!_hasManualWorktreeBranch && !UseExistingBranchForWorktree)
        {
            var slug = _botHarnessService.BuildSlug(value);
            SetWorktreeBranchProgrammatically(string.IsNullOrWhiteSpace(value) ? string.Empty : $"feat/{slug}");
        }

        if (!_hasManualWorktreePath)
        {
            SetWorktreePathProgrammatically(BuildSuggestedWorktreePath(TargetProjectForNewWorktree, value));
        }
    }

    partial void OnNewWorktreeBranchChanged(string value)
    {
        if (_isUpdatingWorktreeBranchProgrammatically)
        {
            return;
        }

        var suggested = string.IsNullOrWhiteSpace(NewWorktreeName)
            ? string.Empty
            : $"feat/{_botHarnessService.BuildSlug(NewWorktreeName)}";
        _hasManualWorktreeBranch = !string.IsNullOrWhiteSpace(value) &&
            !string.Equals(value.Trim(), suggested, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnNewWorktreePathChanged(string value)
    {
        if (_isUpdatingWorktreePathProgrammatically)
        {
            return;
        }

        var suggested = BuildSuggestedWorktreePath(TargetProjectForNewWorktree, NewWorktreeName);
        _hasManualWorktreePath = !string.IsNullOrWhiteSpace(value) &&
            !string.Equals(value.Trim(), suggested, StringComparison.OrdinalIgnoreCase);
    }

    public void RefreshForScope(string? ticketId)
    {
        lock (_refreshSync)
        {
            RefreshForScopeCore(ticketId);
        }
    }

    private void RefreshForScopeCore(string? ticketId)
    {
        _activeTicketId = ticketId;
        IsAllScope = string.IsNullOrWhiteSpace(ticketId);
        BotsSectionSubtitle = IsAllScope ? "전체" : "티켓 참여";
        ProjectsSectionSubtitle = IsAllScope ? "전체 작업공간" : "열린 작업공간";

        foreach (var existing in GroupedProjects)
        {
            _groupExpandedStates[existing.Group.Id] = existing.IsExpanded;
        }

        ChiefBot = _workspaceState.GetChiefBot();

        Bots.Clear();
        foreach (var bot in _workspaceState.GetBotsForScope(ticketId))
        {
            if (!bot.IsChief)
            {
                Bots.Add(bot);
            }
        }

        HasNoBots = Bots.Count == 0;

        AvailableProjectGroups.Clear();
        foreach (var group in _workspaceState.GetProjectGroups())
        {
            AvailableProjectGroups.Add(group);
        }

        ProjectGroups.Clear();
        foreach (var item in _workspaceState.GetSidebarProjects(ticketId))
        {
            ProjectGroups.Add(item);
        }

        GroupedProjects.Clear();
        var hierarchy = _workspaceState.GetSidebarProjectHierarchy(ticketId)
            .Where(c => !string.Equals(c.Group.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase) || c.Projects.Count > 0)
            .OrderByDescending(c => string.Equals(c.Group.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase));

        foreach (var category in hierarchy)
        {
            var isUncategorized = string.Equals(category.Group.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase);
            var isExpanded = category.Projects.Count > 0 &&
                (isUncategorized ||
                 !IsAllScope ||
                 (_groupExpandedStates.TryGetValue(category.Group.Id, out var saved) ? saved : true));
            GroupedProjects.Add(new ProjectGroupNodeViewModel(
                category.Group,
                category.Projects,
                isExpanded,
                showHeader: IsAllScope && !isUncategorized));
        }

        HasNoProjectGroups = GroupedProjects.Count == 0;

        OpenTicketProjects.Clear();
        UnattachedProjectsForTicket.Clear();
        if (!IsAllScope && !string.IsNullOrWhiteSpace(ticketId))
        {
            var openProjects = _workspaceState.GetOpenProjectsForTicket(ticketId);
            foreach (var openProject in openProjects)
            {
                OpenTicketProjects.Add(openProject);
            }

            OpenTicketProjectCount = OpenTicketProjects.Count;
            OpenTicketWorktreeCount = OpenTicketProjects.Sum(p => p.OpenWorktreeCount);
            HasNoOpenTicketProjects = OpenTicketProjects.Count == 0;

            var attachedIds = openProjects
                .Select(p => p.ProjectId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var project in _workspaceState.GetAllProjects())
            {
                if (!attachedIds.Contains(project.Id))
                {
                    UnattachedProjectsForTicket.Add(project);
                }
            }

            HasUnattachedProjectsForTicket = UnattachedProjectsForTicket.Count > 0;
            SelectedProjectToAttachToTicket = UnattachedProjectsForTicket.FirstOrDefault();
        }
        else
        {
            OpenTicketProjectCount = 0;
            OpenTicketWorktreeCount = 0;
            HasNoOpenTicketProjects = false;
            HasUnattachedProjectsForTicket = false;
            SelectedProjectToAttachToTicket = null;
        }

        RefreshAgentActivitiesCore();
    }

    public void RegisterDetachedAgent(string key, AgentType agentType, string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_refreshSync)
        {
            _detachedDaemonAgents[key] = (agentType, sessionKey);
            RefreshAgentActivitiesCore();
        }
    }

    public void ClearDetachedAgent(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_refreshSync)
        {
            if (_detachedDaemonAgents.Remove(key))
            {
                RefreshAgentActivitiesCore();
            }
        }
    }

    [RelayCommand]
    public void KillAgentActivity(SidebarAgentActivityItem? item)
    {
        if (item is null)
        {
            return;
        }

        string? detachedSessionKey = null;
        lock (_refreshSync)
        {
            if (_detachedDaemonAgents.TryGetValue(item.Key, out var detached))
            {
                detachedSessionKey = detached.SessionKey;
                _detachedDaemonAgents.Remove(item.Key);
            }

            _liveTerminalAgents.Remove(item.Key);
            var (wtId, projId) = AgentActivityBoard.ParseKey(item.Key);
            _workspaceState.MarkAgentRunReviewed(wtId, projId);
            RefreshAgentActivitiesCore();
        }

        AgentActivityKillRequested?.Invoke(this, (item, detachedSessionKey));
    }

    /// <summary>Agents running in any daemon session (e.g. started from the `grove` TUI).</summary>
    public void SyncDaemonAgents(IReadOnlyDictionary<string, AgentType> daemonAgents)
    {
        lock (_refreshSync)
        {
            if (_daemonAgents.Count == daemonAgents.Count &&
                daemonAgents.All(kv => _daemonAgents.TryGetValue(kv.Key, out var a) && a == kv.Value))
            {
                return;
            }

            _daemonAgents.Clear();
            foreach (var (key, agent) in daemonAgents)
            {
                _daemonAgents[key] = agent;
            }

            RefreshAgentActivitiesCore();
        }
    }

    public void SyncLiveTerminalAgents(IEnumerable<(string Key, AgentType AgentType)> liveAgents)
    {
        lock (_refreshSync)
        {
            _liveTerminalAgents.Clear();
            foreach (var (key, agentType) in liveAgents)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    _liveTerminalAgents[key] = agentType;
                }
            }

            RefreshAgentActivitiesCore();
        }
    }

    public void MarkAgentActivityReviewed(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_refreshSync)
        {
            var (wtId, projId) = AgentActivityBoard.ParseKey(key);
            if (_workspaceState.MarkAgentRunReviewed(wtId, projId))
            {
                RefreshAgentActivitiesCore();
            }
        }
    }

    [RelayCommand]
    public void SelectAgentActivity(SidebarAgentActivityItem? item)
    {
        if (item is null)
        {
            return;
        }

        MarkAgentActivityReviewed(item.Key);

        if (!string.IsNullOrWhiteSpace(item.WorktreeId) &&
            _workspaceState.GetWorktree(item.WorktreeId) is { } wt)
        {
            WorktreeClicked?.Invoke(this, wt);
            return;
        }

        if (_workspaceState.GetProject(item.ProjectId) is { } project)
        {
            ProjectClicked?.Invoke(this, project);
        }
    }

    public void RefreshAgentActivities()
    {
        lock (_refreshSync)
        {
            RefreshAgentActivitiesCore();
        }
    }

    private void RefreshAgentActivitiesCore()
    {
        // Live terminal agents win over detached daemon ones (same precedence as before).
        var liveAgents = new Dictionary<string, AgentType>(_daemonAgents, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, detached) in _detachedDaemonAgents)
        {
            liveAgents[key] = detached.AgentType;
        }

        foreach (var (key, agentType) in _liveTerminalAgents)
        {
            liveAgents[key] = agentType;
        }

        var currentlyViewedKey = !string.IsNullOrWhiteSpace(SelectedWorktreeId)
            ? AgentActivityBoard.WorktreeKey(SelectedWorktreeId)
            : (!string.IsNullOrWhiteSpace(SelectedProjectId) ? AgentActivityBoard.ProjectKey(SelectedProjectId) : null);

        var groups = AgentActivityBoard.Build(
            _workspaceState.GetAllProjects(),
            _workspaceState.GetAllWorktrees(),
            liveAgents);

        // A run that finishes while you're looking at it needs no review (persisted, so the TUI agrees).
        if (currentlyViewedKey is not null &&
            groups.Any(g => g.Bucket == AgentActivityBucket.NeedsReview && g.Items.Any(i => string.Equals(i.Key, currentlyViewedKey, StringComparison.OrdinalIgnoreCase))))
        {
            var (viewedWt, viewedProj) = AgentActivityBoard.ParseKey(currentlyViewedKey);
            _ = Task.Run(() => _workspaceState.MarkAgentRunReviewed(viewedWt, viewedProj));
        }

        // Inside a work, list only the agents of that work's workspaces (its worktrees); the all-scope
        // view keeps every agent.
        HashSet<string>? scopedWorktreeIds = null;
        if (!string.IsNullOrWhiteSpace(_activeTicketId))
        {
            scopedWorktreeIds = _workspaceState.GetWorktreesForTicket(_activeTicketId)
                .Select(w => w.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        AgentActivityGroups.Clear();
        foreach (var g in groups)
        {
            var items = scopedWorktreeIds is null
                ? g.Items
                : g.Items.Where(i => i.WorktreeId is not null && scopedWorktreeIds.Contains(i.WorktreeId)).ToList();
            if (items.Count > 0)
            {
                AgentActivityGroups.Add(new SidebarAgentActivityGroup(g.Bucket, g.Title, g.AccentKey, items));
            }
        }

        OnPropertyChanged(nameof(HasAgentActivities));
    }

    [RelayCommand]
    private void SelectChiefBot()
    {
        if (ChiefBot is null)
        {
            ChiefBot = _workspaceState.GetChiefBot();
        }

        SelectBot(ChiefBot);
    }

    [RelayCommand]
    private void OpenWorkflowProcess()
    {
        WorkflowProcessRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenBotWorkflow(BotModel? bot)
    {
        RequestBotHarnessFile(bot ?? ChiefBot, BotHarnessService.WorkflowFileName);
    }

    [RelayCommand(CanExecute = nameof(CanAttachSelectedProjectToTicket))]
    private Task AttachSelectedProjectToTicketAsync()
    {
        return AttachProjectToTicketAsync(SelectedProjectToAttachToTicket);
    }

    public async Task AttachProjectToTicketAsync(ProjectModel? targetProject)
    {
        if (string.IsNullOrWhiteSpace(_activeTicketId) || targetProject is null)
        {
            return;
        }

        var ticketId = _activeTicketId;
        if (!_workspaceState.AttachProjectToTicket(ticketId, targetProject.Id))
        {
            return;
        }

        var ticket = _workspaceState.GetTicket(ticketId);
        var hasWorktreeForProject = _workspaceState.GetWorktreesForTicket(ticketId)
            .Any(w => string.Equals(w.ProjectId, targetProject.Id, StringComparison.OrdinalIgnoreCase));

        if (!hasWorktreeForProject)
        {
            var titleBase = ticket?.Title ?? ticketId;
            var slugBase = string.Join('-', titleBase.ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-')
                .Aggregate(string.Empty, (a, b) => a + b)
                .Split('-', StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrWhiteSpace(slugBase))
            {
                slugBase = DateTimeOffset.Now.ToString("MMddHHmm");
            }

            var projSlug = string.Join('-', targetProject.Name.ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-')
                .Aggregate(string.Empty, (a, b) => a + b)
                .Split('-', StringSplitOptions.RemoveEmptyEntries));
            var wtName = $"{projSlug}-{slugBase}";
            var branchName = $"work/{slugBase}";

            if (targetProject.IsRealPath && Directory.Exists(targetProject.RootPath))
            {
                var (gitWt, _) = await _workspaceState.CreateGitWorktreeAsync(
                    targetProject.Id,
                    wtName,
                    branchName,
                    createNewBranch: true,
                    baseBranch: null,
                    targetPath: null,
                    purpose: titleBase,
                    ticketId: ticketId);
                if (gitWt is not null)
                {
                    WorktreeCreated?.Invoke(this, gitWt);
                }
                else
                {
                    _workspaceState.AddWorktree(new WorktreeCreateRequest(
                        targetProject.Id,
                        wtName,
                        branchName,
                        Purpose: titleBase,
                        TicketId: ticketId,
                        Path: targetProject.RootPath,
                        TaskSummary: titleBase));
                }
            }
            else
            {
                _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    targetProject.Id,
                    wtName,
                    branchName,
                    Purpose: titleBase,
                    TicketId: ticketId,
                    TaskSummary: titleBase));
            }
        }

        RefreshForScope(ticketId);
        StatusNotice?.Invoke(this, $"티켓에 작업공간 '{targetProject.Name}' 연결 및 워크트리 준비 완료");
    }

    private bool CanAttachSelectedProjectToTicket()
    {
        return !IsAllScope &&
               !string.IsNullOrWhiteSpace(_activeTicketId) &&
               SelectedProjectToAttachToTicket is not null;
    }

    [RelayCommand]
    private void SelectBot(BotModel? bot)
    {
        if (bot is null)
        {
            return;
        }

        SelectedBotId = bot.Id;
        SelectedProjectId = null;
        SelectedWorktreeId = null;
        BotClicked?.Invoke(this, bot);
    }

    [RelayCommand]
    private void OpenBotSoul(BotModel? bot)
    {
        RequestBotHarnessFile(bot, BotHarnessService.SoulFileName);
    }

    [RelayCommand]
    private void OpenBotMemory(BotModel? bot)
    {
        RequestBotHarnessFile(bot, BotHarnessService.MemoryFileName);
    }

    [RelayCommand]
    private void OpenBotAgents(BotModel? bot)
    {
        RequestBotHarnessFile(bot, BotHarnessService.AgentsFileName);
    }

    [RelayCommand]
    private void OpenBotConfig(BotModel? bot)
    {
        RequestBotHarnessFile(bot, BotHarnessService.BotConfigFileName);
    }

    [RelayCommand]
    private void SelectProject(ProjectModel? project)
    {
        if (project is null)
        {
            return;
        }

        SelectedBotId = null;
        SelectedProjectId = project.Id;
        SelectedWorktreeId = null;
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private void OpenProjectTerminal(ProjectModel? project)
    {
        if (project is null)
        {
            return;
        }

        SelectedBotId = null;
        SelectedProjectId = project.Id;
        SelectedWorktreeId = null;
        ProjectTerminalOpenRequested?.Invoke(this, project);
    }

    [RelayCommand]
    private void SelectWorktree(WorktreeModel? worktree)
    {
        if (worktree is null)
        {
            return;
        }

        SelectedBotId = null;
        SelectedProjectId = null;
        SelectedWorktreeId = worktree.Id;
        WorktreeClicked?.Invoke(this, worktree);
    }

    [RelayCommand]
    public void CommitRenameGroup(ProjectGroupNodeViewModel? groupNode)
    {
        if (groupNode is null)
        {
            return;
        }

        var draft = groupNode.RenameDraft?.Trim() ?? string.Empty;
        groupNode.IsRenaming = false;
        if (string.IsNullOrWhiteSpace(draft) ||
            string.Equals(draft, groupNode.Group.Name, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var updated = _workspaceState.RenameProjectGroup(groupNode.Group.Id, draft);
            if (updated is not null)
            {
                RefreshForScope(_activeTicketId);
                StatusNotice?.Invoke(this, $"그룹 이름을 '{updated.Name}'(으)로 변경했습니다.");
            }
        }
        catch (ArgumentException ex)
        {
            StatusNotice?.Invoke(this, ex.Message);
        }
    }

    [RelayCommand]
    public void DeleteGroup(ProjectGroupNodeViewModel? groupNode)
    {
        if (groupNode is null)
        {
            return;
        }

        if (_workspaceState.DeleteProjectGroup(groupNode.Group.Id))
        {
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(this, $"그룹 '{groupNode.Group.Name}' 삭제 완료 (소속 작업공간은 미분류로 이동)");
        }
        else
        {
            StatusNotice?.Invoke(this, "미분류 그룹은 삭제할 수 없습니다.");
        }
    }

    public void MoveProjectToGroup(ProjectModel? project, string targetGroupId)
    {
        if (project is null || string.IsNullOrWhiteSpace(targetGroupId))
        {
            return;
        }

        var updated = _workspaceState.MoveProjectToGroup(project.Id, targetGroupId);
        if (updated is not null)
        {
            var isUncategorized = string.Equals(targetGroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase);
            _groupExpandedStates[targetGroupId] = true;
            var groupName = _workspaceState.GetProjectGroups()
                .FirstOrDefault(g => string.Equals(g.Id, targetGroupId, StringComparison.OrdinalIgnoreCase))?.Name ?? "미분류";
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(
                this,
                isUncategorized
                    ? $"'{project.Name}'을(를) 그룹에서 뺐습니다."
                    : $"'{project.Name}' → '{groupName}' 그룹으로 이동했습니다.");
        }
    }

    public void SetProjectSetupCommand(ProjectModel? project, string setupCommand)
    {
        if (project is null)
        {
            return;
        }

        var updated = _workspaceState.UpdateProjectSetupCommand(project.Id, setupCommand);
        if (updated is not null)
        {
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(
                this,
                string.IsNullOrWhiteSpace(updated.SetupCommand)
                    ? $"'{project.Name}' 워크트리 셋업 명령을 해제했습니다 (로컬 설정 파일만 자동 복사)."
                    : $"'{project.Name}' 워크트리 셋업 명령 저장: {updated.SetupCommand}");
        }
    }

    [RelayCommand]
    public void DeleteProject(ProjectModel? project)
    {
        if (project is null)
        {
            return;
        }

        if (_workspaceState.DeleteProject(project.Id))
        {
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(this, $"작업공간 '{project.Name}'을(를) 목록에서 제거했습니다.");
        }
    }

    [RelayCommand]
    private void OpenAddBotDialog()
    {
        _hasManualHarnessPath = false;
        NewBotName = string.Empty;
        NewBotRolePreset = BotRolePreset.Custom;
        NewBotRole = string.Empty;
        NewBotAgentType = AgentType.Claude;
        SetHarnessPathProgrammatically(_botHarnessService.GetDefaultHarnessPath("new-bot"));
        NewBotDescription = string.Empty;
        AddBotValidationError = null;
        IsAddBotDialogOpen = true;
    }

    [RelayCommand]
    private void BrowseBotHarnessFolder()
    {
        var picked = _folderPicker.PickFolder("봇 하네스 폴더 선택");
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        _hasManualHarnessPath = true;
        SetHarnessPathProgrammatically(picked);
    }

    [RelayCommand]
    private void CancelAddBot()
    {
        IsAddBotDialogOpen = false;
        AddBotValidationError = null;
    }

    [RelayCommand]
    private void ConfirmAddBot()
    {
        if (string.IsNullOrWhiteSpace(NewBotName))
        {
            AddBotValidationError = "봇 이름을 입력해 주세요.";
            return;
        }

        var targetHarness = string.IsNullOrWhiteSpace(NewBotHarnessPath)
            ? _botHarnessService.GetDefaultHarnessPath(NewBotName)
            : NewBotHarnessPath.Trim();

        try
        {
            var created = _workspaceState.AddBot(
                NewBotName,
                NewBotRole,
                NewBotAgentType,
                NewBotDescription,
                _activeTicketId,
                targetHarness,
                NewBotRolePreset,
                scaffoldHarness: true);

            IsAddBotDialogOpen = false;
            AddBotValidationError = null;
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(this, $"봇 '{created.Name}' 추가 및 하네스 스캐폴딩 완료: {created.HarnessPath}");
        }
        catch (Exception ex)
        {
            AddBotValidationError = $"하네스 폴더를 생성하지 못했습니다: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenAddGroupDialog()
    {
        NewGroupName = string.Empty;
        AddGroupValidationError = null;
        IsAddGroupDialogOpen = true;
    }

    [RelayCommand]
    private void CancelAddGroup()
    {
        IsAddGroupDialogOpen = false;
        AddGroupValidationError = null;
    }

    [RelayCommand]
    private void ConfirmAddGroup()
    {
        if (string.IsNullOrWhiteSpace(NewGroupName))
        {
            AddGroupValidationError = "작업공간 그룹 이름을 입력해 주세요.";
            return;
        }

        var group = _workspaceState.AddProjectGroup(NewGroupName);
        _groupExpandedStates[group.Id] = true;
        IsAddGroupDialogOpen = false;
        AddGroupValidationError = null;
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"작업공간 그룹 '{group.Name}'을(를) 추가했습니다.");
    }

    [RelayCommand]
    private void OpenAddProjectDialog()
    {
        AvailableProjectGroups.Clear();
        foreach (var group in _workspaceState.GetProjectGroups())
        {
            AvailableProjectGroups.Add(group);
        }

        SelectedProjectGroupForAdd = AvailableProjectGroups.FirstOrDefault();
        NewProjectFolderPath = string.Empty;
        AddProjectValidationError = null;
        IsAddProjectDialogOpen = true;
    }

    [RelayCommand]
    private void BrowseProjectFolder()
    {
        var picked = _folderPicker.PickFolder("등록할 로컬 작업공간 폴더 선택");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            NewProjectFolderPath = picked;
            AddProjectValidationError = null;
        }
    }

    [RelayCommand]
    private void CancelAddProject()
    {
        IsAddProjectDialogOpen = false;
        AddProjectValidationError = null;
    }

    [RelayCommand]
    private async Task ConfirmAddProjectAsync()
    {
        if (string.IsNullOrWhiteSpace(NewProjectFolderPath))
        {
            AddProjectValidationError = "작업공간 폴더 경로를 선택하거나 입력해 주세요.";
            return;
        }

        var groupId = SelectedProjectGroupForAdd?.Id;
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            _groupExpandedStates[groupId] = true;
        }

        var project = await _workspaceState.RegisterLocalProjectAsync(NewProjectFolderPath, _activeTicketId, groupId);
        IsAddProjectDialogOpen = false;
        AddProjectValidationError = null;
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"작업공간 '{project.Name}' ({project.DefaultBranch})을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private async Task AddLocalProjectAsync()
    {
        var pickedFolder = _folderPicker.PickFolder("등록할 로컬 Git 작업공간 폴더 선택");
        if (string.IsNullOrWhiteSpace(pickedFolder))
        {
            return;
        }

        var defaultGroupId = _workspaceState.GetProjectGroups().FirstOrDefault()?.Id;
        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeTicketId, defaultGroupId);
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"작업공간 '{project.Name}' ({project.DefaultBranch})을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private async Task AddLocalProjectToGroupAsync(ProjectGroupModel? group)
    {
        if (group is null)
        {
            return;
        }

        var pickedFolder = _folderPicker.PickFolder($"'{group.Name}' 그룹에 추가할 로컬 작업공간 폴더 선택");
        if (string.IsNullOrWhiteSpace(pickedFolder))
        {
            return;
        }

        _groupExpandedStates[group.Id] = true;
        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeTicketId, group.Id);
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"'{group.Name}' 그룹에 작업공간 '{project.Name}'을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private void OpenAddWorktreeDialog(ProjectModel? project)
    {
        if (project is null || IsAddWorktreeDialogOpen)
        {
            return;
        }

        _hasManualWorktreeBranch = false;
        _hasManualWorktreePath = false;
        TargetProjectForNewWorktree = project;
        WorktreeDialogMode = WorktreeCreationMode.NewWorktree;
        UseExistingBranchForWorktree = false;
        CheckoutNewBranchImmediately = true;
        NewWorktreeName = string.Empty;
        SetWorktreeBranchProgrammatically(string.Empty);
        SetWorktreePathProgrammatically(BuildSuggestedWorktreePath(project, string.Empty));
        NewWorktreePurpose = string.Empty;
        AvailableBaseBranches.Clear();
        AvailableLocalBranches.Clear();
        SelectedBaseBranch = project.DefaultBranch;
        SelectedExistingBranch = null;
        IsTargetProjectGitRepository = true;
        IsCreatingWorktreeOrBranch = false;
        AddWorktreeValidationError = null;
        IsAddWorktreeDialogOpen = true;

        _ = LoadGitBranchesForTargetProjectAsync(project);
    }

    public async Task LoadGitBranchesForTargetProjectAsync(
        ProjectModel project,
        CancellationToken cancellationToken = default)
    {
        _branchLoadCts?.Cancel();
        _branchLoadCts?.Dispose();
        _branchLoadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _branchLoadCts.Token;

        IsLoadingGitBranches = true;
        try
        {
            var isGitRepo = await _gitService.IsGitRepositoryAsync(project.RootPath, ct);
            if (ct.IsCancellationRequested ||
                TargetProjectForNewWorktree is null ||
                !string.Equals(TargetProjectForNewWorktree.Id, project.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            IsTargetProjectGitRepository = isGitRepo;
            AvailableBaseBranches.Clear();
            AvailableLocalBranches.Clear();

            if (!isGitRepo)
            {
                SelectedBaseBranch = null;
                SelectedExistingBranch = null;
                return;
            }

            var branches = await _gitService.ListBranchesAsync(project.RootPath, ct);
            if (ct.IsCancellationRequested ||
                TargetProjectForNewWorktree is null ||
                !string.Equals(TargetProjectForNewWorktree.Id, project.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var branch in branches)
            {
                AvailableBaseBranches.Add(branch);
                if (!branch.IsRemote)
                {
                    AvailableLocalBranches.Add(branch.Name);
                }
            }

            if (AvailableLocalBranches.Count == 0)
            {
                foreach (var branch in branches)
                {
                    AvailableLocalBranches.Add(branch.Name);
                }
            }

            var currentBranch = branches.FirstOrDefault(b => b.IsCurrent)?.Name
                ?? branches.FirstOrDefault()?.Name
                ?? project.DefaultBranch;
            SelectedBaseBranch = currentBranch;

            SelectedExistingBranch = AvailableLocalBranches
                .FirstOrDefault(name => !string.Equals(name, currentBranch, StringComparison.OrdinalIgnoreCase))
                ?? AvailableLocalBranches.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded branch load requests.
        }
        finally
        {
            IsLoadingGitBranches = false;
        }
    }

    [RelayCommand]
    private void SetWorktreeDialogMode(object? mode)
    {
        if (mode is WorktreeCreationMode typedMode)
        {
            WorktreeDialogMode = typedMode;
            AddWorktreeValidationError = null;
            return;
        }

        if (mode is string text && Enum.TryParse<WorktreeCreationMode>(text, ignoreCase: true, out var parsedMode))
        {
            WorktreeDialogMode = parsedMode;
            AddWorktreeValidationError = null;
        }
    }

    [RelayCommand]
    private void BrowseNewWorktreePath()
    {
        var picked = _folderPicker.PickFolder("새 워크트리 생성 경로 선택");
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        _hasManualWorktreePath = true;
        SetWorktreePathProgrammatically(picked);
        AddWorktreeValidationError = null;
    }

    [RelayCommand]
    private void CancelAddWorktree()
    {
        _branchLoadCts?.Cancel();
        IsAddWorktreeDialogOpen = false;
        AddWorktreeValidationError = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmAddWorktree))]
    private async Task ConfirmAddWorktreeAsync()
    {
        if (TargetProjectForNewWorktree is null)
        {
            AddWorktreeValidationError = "대상 작업공간이 선택되지 않았습니다.";
            return;
        }

        var targetProject = TargetProjectForNewWorktree;
        IsCreatingWorktreeOrBranch = true;
        AddWorktreeValidationError = null;
        try
        {
            var isGitRepo = await Task.Run(() => _gitService.IsGitRepositoryAsync(targetProject.RootPath));
            IsTargetProjectGitRepository = isGitRepo;
            if (!isGitRepo)
            {
                AddWorktreeValidationError = "선택한 작업공간 폴더가 Git 저장소가 아닙니다. 로컬 Git 저장소 작업공간에서 생성해 주세요.";
                return;
            }
        }
        finally
        {
            IsCreatingWorktreeOrBranch = false;
        }

        if (WorktreeDialogMode == WorktreeCreationMode.NewBranchOnly)
        {
            await ConfirmCreateBranchOnlyAsync(targetProject);
            return;
        }

        await ConfirmCreateNewWorktreeAsync(targetProject);
    }

    private bool CanConfirmAddWorktree()
    {
        return !IsCreatingWorktreeOrBranch;
    }

    private async Task ConfirmCreateNewWorktreeAsync(ProjectModel targetProject)
    {
        if (string.IsNullOrWhiteSpace(NewWorktreeName))
        {
            AddWorktreeValidationError = "워크트리 이름을 입력해 주세요.";
            return;
        }

        var effectiveBranch = UseExistingBranchForWorktree
            ? SelectedExistingBranch?.Trim() ?? string.Empty
            : NewWorktreeBranch.Trim();

        if (string.IsNullOrWhiteSpace(effectiveBranch))
        {
            AddWorktreeValidationError = UseExistingBranchForWorktree
                ? "체크아웃할 기존 브랜치를 선택해 주세요."
                : "브랜치 이름을 입력해 주세요.";
            return;
        }

        var targetPath = string.IsNullOrWhiteSpace(NewWorktreePath)
            ? BuildSuggestedWorktreePath(targetProject, NewWorktreeName)
            : NewWorktreePath.Trim();

        IsCreatingWorktreeOrBranch = true;
        AddWorktreeValidationError = null;

        try
        {
            var (created, gitResult) = await _workspaceState.CreateGitWorktreeAsync(
                targetProject.Id,
                NewWorktreeName.Trim(),
                effectiveBranch,
                createNewBranch: !UseExistingBranchForWorktree,
                baseBranch: UseExistingBranchForWorktree ? null : SelectedBaseBranch,
                targetPath: targetPath,
                purpose: NewWorktreePurpose,
                ticketId: _activeTicketId);

            if (!gitResult.Succeeded || created is null)
            {
                AddWorktreeValidationError = string.IsNullOrWhiteSpace(gitResult.Message)
                    ? "Git 워크트리를 생성하지 못했습니다."
                    : gitResult.Message;
                return;
            }

            IsAddWorktreeDialogOpen = false;
            AddWorktreeValidationError = null;
            RefreshForScope(_activeTicketId);
            SelectedBotId = null;
            SelectedWorktreeId = created.Id;
            StatusNotice?.Invoke(this, $"워크트리 '{created.Name}' ({created.BranchName}) 생성 완료");
            WorktreeCreated?.Invoke(this, created);
            WorktreeClicked?.Invoke(this, created);
        }
        catch (Exception ex)
        {
            AddWorktreeValidationError = $"워크트리를 생성하지 못했습니다: {ex.Message}";
        }
        finally
        {
            IsCreatingWorktreeOrBranch = false;
        }
    }

    private async Task ConfirmCreateBranchOnlyAsync(ProjectModel targetProject)
    {
        var branchName = NewWorktreeBranch.Trim();
        if (string.IsNullOrWhiteSpace(branchName))
        {
            AddWorktreeValidationError = "새 브랜치 이름을 입력해 주세요.";
            return;
        }

        IsCreatingWorktreeOrBranch = true;
        AddWorktreeValidationError = null;

        try
        {
            var gitResult = await _workspaceState.CreateGitBranchAsync(
                targetProject.Id,
                branchName,
                SelectedBaseBranch,
                CheckoutNewBranchImmediately);

            if (!gitResult.Succeeded)
            {
                AddWorktreeValidationError = string.IsNullOrWhiteSpace(gitResult.Message)
                    ? "Git 브랜치를 생성하지 못했습니다."
                    : gitResult.Message;
                return;
            }

            var createdBranch = gitResult.BranchName ?? branchName;
            IsAddWorktreeDialogOpen = false;
            AddWorktreeValidationError = null;
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(this, gitResult.Message);
            BranchCreated?.Invoke(this, (targetProject, createdBranch, CheckoutNewBranchImmediately));
        }
        catch (Exception ex)
        {
            AddWorktreeValidationError = $"브랜치를 생성하지 못했습니다: {ex.Message}";
        }
        finally
        {
            IsCreatingWorktreeOrBranch = false;
        }
    }

    private void RequestBotHarnessFile(BotModel? bot, string fileName)
    {
        if (bot is null)
        {
            return;
        }

        BotHarnessFileRequested?.Invoke(this, (bot, fileName));
    }

    private void SetHarnessPathProgrammatically(string path)
    {
        _isUpdatingHarnessProgrammatically = true;
        NewBotHarnessPath = path;
        _isUpdatingHarnessProgrammatically = false;
    }

    private void SetWorktreeBranchProgrammatically(string branch)
    {
        _isUpdatingWorktreeBranchProgrammatically = true;
        NewWorktreeBranch = branch;
        _isUpdatingWorktreeBranchProgrammatically = false;
    }

    private void SetWorktreePathProgrammatically(string path)
    {
        _isUpdatingWorktreePathProgrammatically = true;
        NewWorktreePath = path;
        _isUpdatingWorktreePathProgrammatically = false;
    }

    private string BuildSuggestedWorktreePath(ProjectModel? project, string worktreeName)
    {
        if (project is null || string.IsNullOrWhiteSpace(project.RootPath))
        {
            return string.Empty;
        }

        var activeTicket = !string.IsNullOrWhiteSpace(_activeTicketId)
            ? _workspaceState.GetTicket(_activeTicketId)
            : null;

        return GrovePaths.BuildDefaultWorktreePath(
            activeTicket?.EffectiveFolderName,
            project.Name,
            string.IsNullOrWhiteSpace(worktreeName) ? "new-worktree" : worktreeName);
    }

    private static bool IsPresetDefaultRole(string role)
    {
        foreach (var preset in Enum.GetValues<BotRolePreset>())
        {
            if (string.Equals(role.Trim(), BotRolePresetMetadata.GetDefaultRoleSummary(preset), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
