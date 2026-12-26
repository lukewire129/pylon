using System.Collections.ObjectModel;
using System.Globalization;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Sidebar;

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

/// <summary>One automation shown in the sidebar's standalone 자동화 section.</summary>
public sealed record SidebarAutomationItem(AutomationInfo Info)
{
    public string Name => Info.Definition.Name;
    public string Key => Info.Definition.Key;

    public string ScheduleText => !Info.Definition.IsValid ? "오류"
        : Info.IsRunning ? "실행 중"
        : !Info.IsApproved ? "꺼짐"
        : Info.IsDeferred && Info.NextRunAt is { } next
            ? next.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)
        : Info.Definition.Schedule.Describe();

    public string StatusDotKey => !Info.Definition.IsValid ? "failed"
        : Info.IsRunning ? "running"
        : !Info.IsApproved ? "off"
        : Info.LastResult is { } r &&
          (r.Contains("실패", StringComparison.Ordinal) ||
           r.Contains("시작하지 못함", StringComparison.Ordinal) ||
           r.Contains("시간 초과", StringComparison.Ordinal))
            ? "failed"
            : "on";

    public string TooltipText => $"{Info.Definition.Name} · {Info.Definition.PlaceText}\n{Info.StatusText}\n클릭: 실행 이력 보기 · 우클릭: 메뉴";
}

/// <summary>One row of the sidebar's 낙서장 section.</summary>
public sealed record ScratchPadItem(ProjectModel Project, bool IsPinned, int PendingCleanupNotesCount = 0)
{
    public bool HasPendingCleanupNotes => IsPinned && PendingCleanupNotesCount > 0;
    public string PendingCleanupNotesBadgeText => PendingCleanupNotesCount > 9 ? "9+" : PendingCleanupNotesCount.ToString(CultureInfo.InvariantCulture);
    public string PendingCleanupNotesTooltip => $"확인할 기억 메모 {PendingCleanupNotesCount}건";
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
    private readonly BotAutomationService? _automationService;
    private readonly Dictionary<string, bool> _groupExpandedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _refreshSync = new();

    private string? _activeWorkId;
    private bool _hasManualHarnessPath;
    private bool _isUpdatingHarnessProgrammatically;
    private bool _hasManualWorktreeBranch;
    private bool _isUpdatingWorktreeBranchProgrammatically;
    private bool _hasManualWorktreePath;
    private bool _isUpdatingWorktreePathProgrammatically;
    private CancellationTokenSource? _branchLoadCts;

    public ObservableCollection<BotModel> Bots { get; } = [];
    public ObservableCollection<SidebarProjectGroup> ProjectGroups { get; } = [];
    public ObservableCollection<ScratchPadItem> ScratchPads { get; } = [];
    public ObservableCollection<SidebarAutomationItem> Automations { get; } = [];
    public ObservableCollection<ProjectGroupNodeViewModel> GroupedProjects { get; } = [];
    public ObservableCollection<ProjectGroupModel> AvailableProjectGroups { get; } = [];
    public ObservableCollection<WorkOpenProjectSummary> OpenWorkProjects { get; } = [];
    public ObservableCollection<ProjectModel> UnattachedProjectsForWork { get; } = [];
    public ObservableCollection<GitBranchInfo> AvailableBaseBranches { get; } = [];
    public ObservableCollection<string> AvailableLocalBranches { get; } = [];
    public ObservableCollection<SidebarAgentActivityGroup> AgentActivityGroups { get; } = [];
    public bool HasAgentActivities => AgentActivityGroups.Count > 0;

    private readonly Dictionary<string, AgentType> _liveTerminalAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AgentType> _daemonAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (AgentType AgentType, string SessionKey)> _detachedDaemonAgents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _recentlyKilledAgentTicks = new(StringComparer.OrdinalIgnoreCase);
    private const long KilledAgentSuppressionMs = 4000;

    [ObservableProperty]
    private BotModel? _chiefBot;

    [ObservableProperty]
    private int _openWorkProjectCount;

    [ObservableProperty]
    private int _openWorkWorktreeCount;

    [ObservableProperty]
    private bool _hasNoOpenWorkProjects;

    [ObservableProperty]
    private bool _hasUnattachedProjectsForWork;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AttachSelectedProjectToWorkCommand))]
    private ProjectModel? _selectedProjectToAttachToWork;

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

    [ObservableProperty]
    private bool _isScratchVisible = true;

    [ObservableProperty]
    private bool _isScratchExpanded = true;

    [ObservableProperty]
    private bool _isAutomationsExpanded = true;

    [ObservableProperty]
    private bool _isWorkspaceExpanded = true;

    [ObservableProperty]
    private bool _isAgentActivityExpanded = true;

    [ObservableProperty]
    private bool _hasNoScratchPads = true;

    [ObservableProperty]
    private bool _hasNoAutomations = true;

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
    private static readonly ProjectGroupModel NoGroupOption = new(DefaultProjectGroupIds.Uncategorized, "그룹 없음", IsDefault: true);

    [ObservableProperty]
    private bool _isAddProjectDialogOpen;

    [ObservableProperty]
    private bool _hasCustomProjectGroups;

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

    // Ctrl+B w / a: the row the arrow keys are on. Only a mark: nothing is selected or opened until Enter.
    [ObservableProperty]
    private string? _navCursorProjectId;

    [ObservableProperty]
    private string? _navCursorWorktreeId;

    [ObservableProperty]
    private string? _navCursorAgentKey;

    public void SetNavCursor(string? projectId = null, string? worktreeId = null, string? agentKey = null)
    {
        NavCursorProjectId = projectId;
        NavCursorWorktreeId = worktreeId;
        NavCursorAgentKey = agentKey;
    }

    [ObservableProperty]
    private string? _selectedWorktreeId;

    [ObservableProperty]
    private string? _selectedAutomationKey;

    public bool IsNewWorktreeMode => WorktreeDialogMode == WorktreeCreationMode.NewWorktree;
    public bool IsNewBranchOnlyMode => WorktreeDialogMode == WorktreeCreationMode.NewBranchOnly;
    public string WorktreeDialogConfirmButtonText => IsNewWorktreeMode ? "워크트리 생성" : "브랜치 생성";

    public event EventHandler<BotModel>? BotClicked;
    public event EventHandler<ProjectModel>? ProjectClicked;
    public event EventHandler<WorktreeModel>? WorktreeClicked;
    public event EventHandler<WorktreeModel>? WorktreeCreated;
    public event EventHandler<SidebarAutomationItem>? AutomationClicked;
    public event EventHandler? NewAutomationRequested;

    /// <summary>"워크트리 정리..." from the worktree's context menu.</summary>
    public event EventHandler<WorktreeModel>? WorktreeCleanupRequested;

    public void RequestWorktreeCleanup(WorktreeModel? worktree)
    {
        if (worktree is not null)
        {
            WorktreeCleanupRequested?.Invoke(this, worktree);
        }
    }

    public event EventHandler? ScratchCreateRequested;
    public event EventHandler<(ProjectModel Project, string? Name, bool DailyMemoryCleanup, string? DailyMemoryCleanupAt)>? ScratchPinChangeRequested;
    public event EventHandler<(ProjectModel Project, bool Enabled, string At)>? ScratchDailyMemoryCleanupRequested;
    public event EventHandler<(ProjectModel Project, string Name)>? ScratchRenameRequested;
    public event EventHandler<ProjectModel>? ScratchDeleteRequested;
    public event EventHandler<string>? ScratchImportZipRequested;
    public event EventHandler<string>? ScratchImportFolderRequested;
    public event EventHandler<string>? ScratchExportAllRequested;
    public event EventHandler<(ProjectModel Project, string ZipPath)>? ScratchExportPadRequested;
    public event EventHandler? ScratchRefreshRequested;
    public event EventHandler? ScratchOpenRootFolderRequested;

    [RelayCommand]
    private void NewScratch() => ScratchCreateRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ToggleScratchExpanded() => IsScratchExpanded = !IsScratchExpanded;

    [RelayCommand]
    private void ToggleAutomationsExpanded() => IsAutomationsExpanded = !IsAutomationsExpanded;

    [RelayCommand]
    private void NewAutomation() => NewAutomationRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ToggleWorkspaceExpanded() => IsWorkspaceExpanded = !IsWorkspaceExpanded;

    [RelayCommand]
    private void ToggleAgentActivityExpanded() => IsAgentActivityExpanded = !IsAgentActivityExpanded;

    /// <summary>"고정하고 이름 붙이기" (name given) or "고정 해제" (name null) from a scratch item's context menu.</summary>
    public void RequestScratchPinChange(
        ProjectModel project,
        string? name,
        bool dailyMemoryCleanup = false,
        string? dailyMemoryCleanupAt = null)
        => ScratchPinChangeRequested?.Invoke(this, (project, name, dailyMemoryCleanup, dailyMemoryCleanupAt));

    /// <summary>Turns daily memory cleanup on or off for an already-pinned scratch pad.</summary>
    public void RequestScratchDailyMemoryCleanup(ProjectModel project, bool enabled, string at)
        => ScratchDailyMemoryCleanupRequested?.Invoke(this, (project, enabled, at));

    /// <summary>"이름 변경…" from a pinned scratch item's context menu.</summary>
    public void RequestScratchRename(ProjectModel project, string name)
        => ScratchRenameRequested?.Invoke(this, (project, name));

    /// <summary>"낙서 삭제..." from an unpinned scratch item's context menu.</summary>
    public void RequestScratchDelete(ProjectModel project)
        => ScratchDeleteRequested?.Invoke(this, project);

    public void RequestScratchImportZip(string zipPath)
        => ScratchImportZipRequested?.Invoke(this, zipPath);

    public void RequestScratchImportFolder(string folderPath)
        => ScratchImportFolderRequested?.Invoke(this, folderPath);

    public void RequestScratchExportAll(string zipPath)
        => ScratchExportAllRequested?.Invoke(this, zipPath);

    public void RequestScratchExportPad(ProjectModel project, string zipPath)
        => ScratchExportPadRequested?.Invoke(this, (project, zipPath));

    public void RequestScratchRefresh()
        => ScratchRefreshRequested?.Invoke(this, EventArgs.Empty);

    public void RequestScratchOpenRootFolder()
        => ScratchOpenRootFolderRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler<(ProjectModel Project, string BranchName, bool CheckedOut)>? BranchCreated;
    public event EventHandler<string>? StatusNotice;
    public event EventHandler<(SidebarAgentActivityItem Item, string? DetachedSessionKey)>? AgentActivityKillRequested;

    public LeftSidebarViewModel(
        IWorkspaceStateService workspaceState,
        IFolderPickerService folderPicker,
        IBotHarnessService? botHarnessService = null,
        IGitService? gitService = null,
        BotAutomationService? automationService = null)
    {
        _workspaceState = workspaceState;
        _folderPicker = folderPicker;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _gitService = gitService ?? new GitService();
        _automationService = automationService;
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

    public void RefreshForScope(string? workId)
    {
        lock (_refreshSync)
        {
            RefreshForScopeCore(workId);
        }
    }

    private void RefreshForScopeCore(string? workId)
    {
        _activeWorkId = workId;
        IsAllScope = string.IsNullOrWhiteSpace(workId);
        BotsSectionSubtitle = IsAllScope ? "전체" : "작업 참여";
        ProjectsSectionSubtitle = IsAllScope ? "전체 작업공간" : "열린 작업공간";

        foreach (var existing in GroupedProjects)
        {
            _groupExpandedStates[existing.Group.Id] = existing.IsExpanded;
        }

        ChiefBot = _workspaceState.GetChiefBot();

        Bots.Clear();
        foreach (var bot in _workspaceState.GetBotsForScope(workId))
        {
            if (!bot.IsChief)
            {
                Bots.Add(bot);
            }
        }

        HasNoBots = Bots.Count == 0;

        var groups = _workspaceState.GetProjectGroups();
        HasCustomProjectGroups = groups.Count > 0;
        AvailableProjectGroups.Clear();
        AvailableProjectGroups.Add(NoGroupOption);
        foreach (var group in groups)
        {
            AvailableProjectGroups.Add(group);
        }

        ProjectGroups.Clear();
        foreach (var item in _workspaceState.GetSidebarProjects(workId))
        {
            ProjectGroups.Add(item);
        }

        // Scratch pads and standalone automations each have their own sidebar section.
        RebuildScratchPadsCore();
        RebuildAutomationsCore();

        GroupedProjects.Clear();
        var hierarchy = _workspaceState.GetSidebarProjectHierarchy(workId)
            .Where(c => !string.Equals(c.Group.Id, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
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

        OpenWorkProjects.Clear();
        UnattachedProjectsForWork.Clear();
        if (!IsAllScope && !string.IsNullOrWhiteSpace(workId))
        {
            var openProjects = _workspaceState.GetOpenProjectsForWork(workId);
            foreach (var openProject in openProjects)
            {
                OpenWorkProjects.Add(openProject);
            }

            OpenWorkProjectCount = OpenWorkProjects.Count;
            OpenWorkWorktreeCount = OpenWorkProjects.Sum(p => p.OpenWorktreeCount);
            HasNoOpenWorkProjects = OpenWorkProjects.Count == 0;

            var attachedIds = openProjects
                .Select(p => p.ProjectId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var project in _workspaceState.GetAllProjects())
            {
                if (!attachedIds.Contains(project.Id))
                {
                    UnattachedProjectsForWork.Add(project);
                }
            }

            HasUnattachedProjectsForWork = UnattachedProjectsForWork.Count > 0;
            SelectedProjectToAttachToWork = UnattachedProjectsForWork.FirstOrDefault();
        }
        else
        {
            OpenWorkProjectCount = 0;
            OpenWorkWorktreeCount = 0;
            HasNoOpenWorkProjects = false;
            HasUnattachedProjectsForWork = false;
            SelectedProjectToAttachToWork = null;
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
            _daemonAgents.Remove(item.Key);
            _recentlyKilledAgentTicks[item.Key] = Environment.TickCount64;
            var (wtId, projId) = AgentActivityBoard.ParseKey(item.Key);
            _workspaceState.MarkAgentRunReviewed(wtId, projId);
            RefreshAgentActivitiesCore();
        }

        AgentActivityKillRequested?.Invoke(this, (item, detachedSessionKey));
    }

    /// <summary>Agents running in any daemon session (e.g. started from the `pylon` TUI).</summary>
    public void SyncDaemonAgents(IReadOnlyDictionary<string, AgentType> daemonAgents)
    {
        lock (_refreshSync)
        {
            var now = Environment.TickCount64;
            Dictionary<string, AgentType> filtered = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, agent) in daemonAgents)
            {
                if (_recentlyKilledAgentTicks.TryGetValue(key, out var killedAt))
                {
                    if (now - killedAt < KilledAgentSuppressionMs)
                    {
                        continue;
                    }

                    _recentlyKilledAgentTicks.Remove(key);
                }

                filtered[key] = agent;
            }

            // Once the daemon reports the killed session gone, drop its suppression immediately.
            foreach (var killedKey in _recentlyKilledAgentTicks.Keys.ToList())
            {
                if (!daemonAgents.ContainsKey(killedKey) || now - _recentlyKilledAgentTicks[killedKey] >= KilledAgentSuppressionMs)
                {
                    _recentlyKilledAgentTicks.Remove(killedKey);
                }
            }

            if (_daemonAgents.Count == filtered.Count &&
                filtered.All(kv => _daemonAgents.TryGetValue(kv.Key, out var a) && a == kv.Value))
            {
                return;
            }

            _daemonAgents.Clear();
            foreach (var (key, agent) in filtered)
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
        if (!string.IsNullOrWhiteSpace(_activeWorkId))
        {
            scopedWorktreeIds = _workspaceState.GetWorktreesForWork(_activeWorkId)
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

    [RelayCommand(CanExecute = nameof(CanAttachSelectedProjectToWork))]
    private Task AttachSelectedProjectToWorkAsync()
    {
        return AttachProjectToWorkAsync(SelectedProjectToAttachToWork);
    }

    public async Task AttachProjectToWorkAsync(ProjectModel? targetProject)
    {
        if (string.IsNullOrWhiteSpace(_activeWorkId) || targetProject is null)
        {
            return;
        }

        var workId = _activeWorkId;
        if (!_workspaceState.AttachProjectToWork(workId, targetProject.Id))
        {
            return;
        }

        var work = _workspaceState.GetWork(workId);
        var hasWorktreeForProject = _workspaceState.GetWorktreesForWork(workId)
            .Any(w => string.Equals(w.ProjectId, targetProject.Id, StringComparison.OrdinalIgnoreCase));

        if (!hasWorktreeForProject)
        {
            var titleBase = work?.Title ?? workId;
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
                    workId: workId);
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
                        WorkId: workId,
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
                    WorkId: workId,
                    TaskSummary: titleBase));
            }
        }

        RefreshForScope(workId);
        StatusNotice?.Invoke(this, $"작업에 작업공간 '{targetProject.Name}' 연결 및 워크트리 준비 완료");
    }

    private bool CanAttachSelectedProjectToWork()
    {
        return !IsAllScope &&
               !string.IsNullOrWhiteSpace(_activeWorkId) &&
               SelectedProjectToAttachToWork is not null;
    }

    public void RefreshAutomations()
    {
        lock (_refreshSync)
        {
            RebuildAutomationsCore();
        }
    }

    public void RefreshScratchAutomations()
    {
        lock (_refreshSync)
        {
            RebuildScratchPadsCore();
            RebuildAutomationsCore();
        }
    }

    private readonly Dictionary<string, int> _lastKnownPendingCleanupCounts = new(StringComparer.OrdinalIgnoreCase);

    private void RebuildScratchPadsCore()
    {
        ScratchPads.Clear();
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in _workspaceState.GetAllProjects()
                     .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
                     .Select(p =>
                     {
                         var key = WorkspacePath.Normalize(p.RootPath);
                         activeKeys.Add(key);
                         var pinned = ScratchFolder.IsPinned(p.RootPath);
                         int pendingNotes;
                         if (!pinned)
                         {
                             _lastKnownPendingCleanupCounts.Remove(key);
                             pendingNotes = 0;
                         }
                         else if (DailyMemoryCleanupNotes.TryCountPending(p.RootPath, out var freshCount))
                         {
                             _lastKnownPendingCleanupCounts[key] = freshCount;
                             pendingNotes = freshCount;
                         }
                         else
                         {
                             pendingNotes = _lastKnownPendingCleanupCounts.TryGetValue(key, out var cached) ? cached : 0;
                         }

                         return new ScratchPadItem(p, pinned, pendingNotes);
                     })
                     .OrderByDescending(i => i.IsPinned)
                     .ThenByDescending(i => Path.GetFileName(i.Project.RootPath), StringComparer.Ordinal))
        {
            ScratchPads.Add(pad);
        }

        foreach (var staleKey in _lastKnownPendingCleanupCounts.Keys.Where(k => !activeKeys.Contains(k)).ToList())
        {
            _lastKnownPendingCleanupCounts.Remove(staleKey);
        }

        HasNoScratchPads = ScratchPads.Count == 0;
    }

    private void RebuildAutomationsCore()
    {
        Automations.Clear();
        if (_automationService is not null)
        {
            try
            {
                foreach (var info in _automationService.ListAll())
                {
                    Automations.Add(new SidebarAutomationItem(info));
                }
            }
            catch
            {
                // Sidebar must stay usable even if the automations folder cannot be scanned.
            }
        }

        HasNoAutomations = Automations.Count == 0;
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
        SelectedAutomationKey = null;
        BotClicked?.Invoke(this, bot);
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
        SelectedAutomationKey = null;
        ProjectClicked?.Invoke(this, project);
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
        SelectedAutomationKey = null;
        WorktreeClicked?.Invoke(this, worktree);
    }

    [RelayCommand]
    private void SelectAutomation(SidebarAutomationItem? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedBotId = null;
        SelectedProjectId = null;
        SelectedWorktreeId = null;
        SelectedAutomationKey = item.Key;
        AutomationClicked?.Invoke(this, item);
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
                RefreshForScope(_activeWorkId);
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
            RefreshForScope(_activeWorkId);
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
            RefreshForScope(_activeWorkId);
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
            RefreshForScope(_activeWorkId);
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
            RefreshForScope(_activeWorkId);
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
                _activeWorkId,
                targetHarness,
                NewBotRolePreset,
                scaffoldHarness: true);

            IsAddBotDialogOpen = false;
            AddBotValidationError = null;
            RefreshForScope(_activeWorkId);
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
        RefreshForScope(_activeWorkId);
        StatusNotice?.Invoke(this, $"작업공간 그룹 '{group.Name}'을(를) 추가했습니다.");
    }

    [RelayCommand]
    private void OpenAddProjectDialog()
    {
        var groups = _workspaceState.GetProjectGroups();
        HasCustomProjectGroups = groups.Count > 0;
        AvailableProjectGroups.Clear();
        AvailableProjectGroups.Add(NoGroupOption);
        foreach (var group in groups)
        {
            AvailableProjectGroups.Add(group);
        }

        SelectedProjectGroupForAdd = NoGroupOption;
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

        var project = await _workspaceState.RegisterLocalProjectAsync(NewProjectFolderPath, _activeWorkId, groupId);
        IsAddProjectDialogOpen = false;
        AddProjectValidationError = null;
        RefreshForScope(_activeWorkId);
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
        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeWorkId, group.Id);
        RefreshForScope(_activeWorkId);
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
                workId: _activeWorkId);

            if (!gitResult.Succeeded || created is null)
            {
                AddWorktreeValidationError = string.IsNullOrWhiteSpace(gitResult.Message)
                    ? "Git 워크트리를 생성하지 못했습니다."
                    : gitResult.Message;
                return;
            }

            IsAddWorktreeDialogOpen = false;
            AddWorktreeValidationError = null;
            RefreshForScope(_activeWorkId);
            SelectedBotId = null;
            SelectedWorktreeId = created.Id;
            StatusNotice?.Invoke(this, $"워크트리 '{created.Name}' ({created.BranchName}) 생성 완료");
            // Open the terminal first. WorktreeCreated may ask about .pylon/setup.ps1 and set the
            // status line; a click after that would replace that result with the terminal message.
            WorktreeClicked?.Invoke(this, created);
            WorktreeCreated?.Invoke(this, created);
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
            RefreshForScope(_activeWorkId);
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

    private void SetHarnessPathProgrammatically(string path)
    {
        _isUpdatingHarnessProgrammatically = true;
        try
        {
            NewBotHarnessPath = path;
        }
        finally
        {
            _isUpdatingHarnessProgrammatically = false;
        }
    }

    private void SetWorktreeBranchProgrammatically(string branch)
    {
        _isUpdatingWorktreeBranchProgrammatically = true;
        try
        {
            NewWorktreeBranch = branch;
        }
        finally
        {
            _isUpdatingWorktreeBranchProgrammatically = false;
        }
    }

    private void SetWorktreePathProgrammatically(string path)
    {
        _isUpdatingWorktreePathProgrammatically = true;
        try
        {
            NewWorktreePath = path;
        }
        finally
        {
            _isUpdatingWorktreePathProgrammatically = false;
        }
    }

    private string BuildSuggestedWorktreePath(ProjectModel? project, string worktreeName)
    {
        if (project is null || string.IsNullOrWhiteSpace(project.RootPath))
        {
            return string.Empty;
        }

        var activeWork = !string.IsNullOrWhiteSpace(_activeWorkId)
            ? _workspaceState.GetWork(_activeWorkId)
            : null;

        return PylonPaths.BuildDefaultWorktreePath(
            activeWork?.EffectiveFolderName,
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
