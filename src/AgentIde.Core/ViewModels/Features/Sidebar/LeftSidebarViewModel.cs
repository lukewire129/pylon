using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Sidebar;

public enum WorktreeCreationMode
{
    NewWorktree,
    NewBranchOnly
}

public sealed record WorktreeBotLaunchRequest(
    WorktreeModel Worktree,
    BotModel Bot);

public sealed partial class ProjectGroupNodeViewModel : ObservableObject
{
    public ProjectGroupModel Group { get; }
    public ObservableCollection<SidebarProjectGroup> Projects { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;

    public int ProjectCount => Projects.Count;
    public bool IsEmpty => Projects.Count == 0;

    public ProjectGroupNodeViewModel(ProjectGroupModel group, IReadOnlyList<SidebarProjectGroup> projects, bool isExpanded = true)
    {
        Group = group;
        _isExpanded = isExpanded;
        foreach (var item in projects)
        {
            Projects.Add(item);
        }
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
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

    private string? _activeTicketId;
    private bool _hasManualHarnessPath;
    private bool _isUpdatingHarnessProgrammatically;
    private bool _hasManualWorktreeBranch;
    private bool _isUpdatingWorktreeBranchProgrammatically;
    private bool _hasManualWorktreePath;
    private bool _isUpdatingWorktreePathProgrammatically;
    private CancellationTokenSource? _branchLoadCts;

    public ObservableCollection<BotModel> Bots { get; } = [];
    public ObservableCollection<BotModel> AllBots { get; } = [];
    public ObservableCollection<SidebarProjectGroup> ProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupNodeViewModel> GroupedProjects { get; } = [];
    public ObservableCollection<ProjectGroupModel> AvailableProjectGroups { get; } = [];
    public ObservableCollection<TicketOpenProjectSummary> OpenTicketProjects { get; } = [];
    public ObservableCollection<ProjectModel> UnattachedProjectsForTicket { get; } = [];
    public ObservableCollection<GitBranchInfo> AvailableBaseBranches { get; } = [];
    public ObservableCollection<string> AvailableLocalBranches { get; } = [];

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
    private string _projectsSectionSubtitle = "원본 프로젝트";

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
    private string? _selectedWorktreeId;

    public bool IsNewWorktreeMode => WorktreeDialogMode == WorktreeCreationMode.NewWorktree;
    public bool IsNewBranchOnlyMode => WorktreeDialogMode == WorktreeCreationMode.NewBranchOnly;
    public string WorktreeDialogConfirmButtonText => IsNewWorktreeMode ? "워크트리 생성" : "브랜치 생성";

    public event EventHandler<BotModel>? BotClicked;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessFileRequested;
    public event EventHandler? WorkflowProcessRequested;
    public event EventHandler<ProjectModel>? ProjectClicked;
    public event EventHandler<WorktreeModel>? WorktreeClicked;
    public event EventHandler<WorktreeModel>? WorktreeCreated;
    public event EventHandler<(ProjectModel Project, string BranchName, bool CheckedOut)>? BranchCreated;
    public event EventHandler<(WorktreeModel Worktree, BotModel Bot)>? WorktreeBotLaunchRequested;
    public event EventHandler<string>? StatusNotice;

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
        _activeTicketId = ticketId;
        IsAllScope = string.IsNullOrWhiteSpace(ticketId);
        BotsSectionSubtitle = IsAllScope ? "전체" : "티켓 참여";
        ProjectsSectionSubtitle = IsAllScope ? "전체 프로젝트" : "열린 프로젝트";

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

        AllBots.Clear();
        foreach (var bot in _workspaceState.GetAllBots())
        {
            AllBots.Add(bot);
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
        foreach (var category in _workspaceState.GetSidebarProjectHierarchy(ticketId))
        {
            // In Ticket scope, auto-expand every group so opened projects and worktrees are immediately visible.
            var isExpanded = !IsAllScope ||
                (_groupExpandedStates.TryGetValue(category.Group.Id, out var saved) ? saved : true);
            GroupedProjects.Add(new ProjectGroupNodeViewModel(category.Group, category.Projects, isExpanded));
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
    private void AttachSelectedProjectToTicket()
    {
        if (string.IsNullOrWhiteSpace(_activeTicketId) || SelectedProjectToAttachToTicket is null)
        {
            return;
        }

        var targetProject = SelectedProjectToAttachToTicket;
        if (_workspaceState.AttachProjectToTicket(_activeTicketId, targetProject.Id))
        {
            RefreshForScope(_activeTicketId);
            StatusNotice?.Invoke(this, $"티켓에 프로젝트 '{targetProject.Name}'을(를) 연결했습니다.");
        }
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
        SelectedWorktreeId = null;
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
        SelectedWorktreeId = worktree.Id;
        WorktreeClicked?.Invoke(this, worktree);
    }

    [RelayCommand]
    private void LaunchBotInWorktree(object? parameter)
    {
        if (parameter is WorktreeBotLaunchRequest request)
        {
            RequestLaunchBotInWorktree(request.Worktree, request.Bot);
            return;
        }

        if (parameter is ValueTuple<WorktreeModel, BotModel> tuple)
        {
            RequestLaunchBotInWorktree(tuple.Item1, tuple.Item2);
            return;
        }

        if (parameter is object?[] { Length: >= 2 } items &&
            items[0] is WorktreeModel worktree &&
            items[1] is BotModel bot)
        {
            RequestLaunchBotInWorktree(worktree, bot);
        }
    }

    public void RequestLaunchBotInWorktree(WorktreeModel worktree, BotModel bot)
    {
        if (worktree is null || bot is null)
        {
            return;
        }

        WorktreeBotLaunchRequested?.Invoke(this, (worktree, bot));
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
            AddGroupValidationError = "프로젝트 그룹 이름을 입력해 주세요.";
            return;
        }

        var group = _workspaceState.AddProjectGroup(NewGroupName);
        _groupExpandedStates[group.Id] = true;
        IsAddGroupDialogOpen = false;
        AddGroupValidationError = null;
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"프로젝트 그룹 '{group.Name}'을(를) 추가했습니다.");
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
        var picked = _folderPicker.PickFolder("등록할 로컬 프로젝트 폴더 선택");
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
            AddProjectValidationError = "프로젝트 폴더 경로를 선택하거나 입력해 주세요.";
            return;
        }

        var groupId = SelectedProjectGroupForAdd?.Id;
        var project = await _workspaceState.RegisterLocalProjectAsync(NewProjectFolderPath, _activeTicketId, groupId);
        IsAddProjectDialogOpen = false;
        AddProjectValidationError = null;
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"프로젝트 '{project.Name}' ({project.DefaultBranch})을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private async Task AddLocalProjectAsync()
    {
        var pickedFolder = _folderPicker.PickFolder("등록할 로컬 Git 프로젝트 폴더 선택");
        if (string.IsNullOrWhiteSpace(pickedFolder))
        {
            return;
        }

        var defaultGroupId = _workspaceState.GetProjectGroups().FirstOrDefault()?.Id;
        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeTicketId, defaultGroupId);
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"프로젝트 '{project.Name}' ({project.DefaultBranch})을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private async Task AddLocalProjectToGroupAsync(ProjectGroupModel? group)
    {
        if (group is null)
        {
            return;
        }

        var pickedFolder = _folderPicker.PickFolder($"'{group.Name}' 그룹에 추가할 로컬 프로젝트 폴더 선택");
        if (string.IsNullOrWhiteSpace(pickedFolder))
        {
            return;
        }

        _groupExpandedStates[group.Id] = true;
        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeTicketId, group.Id);
        RefreshForScope(_activeTicketId);
        StatusNotice?.Invoke(this, $"'{group.Name}' 그룹에 프로젝트 '{project.Name}'을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private void OpenAddWorktreeDialog(ProjectModel? project)
    {
        if (project is null)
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
            AddWorktreeValidationError = "대상 프로젝트가 선택되지 않았습니다.";
            return;
        }

        var targetProject = TargetProjectForNewWorktree;
        var isGitRepo = await _gitService.IsGitRepositoryAsync(targetProject.RootPath);
        IsTargetProjectGitRepository = isGitRepo;
        if (!isGitRepo)
        {
            AddWorktreeValidationError = "선택한 프로젝트 폴더가 Git 저장소가 아닙니다. 로컬 Git 저장소 프로젝트에서 생성해 주세요.";
            return;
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

        var slug = string.IsNullOrWhiteSpace(worktreeName)
            ? "new-worktree"
            : _botHarnessService.BuildSlug(worktreeName);

        try
        {
            var fullRoot = Path.GetFullPath(project.RootPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentDir = Path.GetDirectoryName(fullRoot);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                return Path.Combine(parentDir, ".worktrees", slug);
            }

            return Path.Combine(fullRoot, ".wt", slug);
        }
        catch
        {
            return Path.Combine(project.RootPath.Trim(), ".wt", slug);
        }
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
