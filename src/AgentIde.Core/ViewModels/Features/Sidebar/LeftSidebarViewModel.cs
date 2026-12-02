using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Sidebar;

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
    private readonly Dictionary<string, bool> _groupExpandedStates = new(StringComparer.OrdinalIgnoreCase);

    private string? _activeTicketId;
    private bool _hasManualHarnessPath;
    private bool _isUpdatingHarnessProgrammatically;
    private bool _hasManualWorktreeBranch;
    private bool _isUpdatingWorktreeBranchProgrammatically;

    public ObservableCollection<BotModel> Bots { get; } = [];
    public ObservableCollection<BotModel> AvailableBotsForWorktree { get; } = [];
    public ObservableCollection<SidebarProjectGroup> ProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupNodeViewModel> GroupedProjects { get; } = [];
    public ObservableCollection<ProjectGroupModel> AvailableProjectGroups { get; } = [];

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
    private bool _isAllScope = true;

    [ObservableProperty]
    private string _botsSectionSubtitle = "등록된 전체 봇";

    [ObservableProperty]
    private string _projectsSectionSubtitle = "원본 프로젝트";

    [ObservableProperty]
    private bool _hasNoBots;

    [ObservableProperty]
    private bool _hasNoProjectGroups;

    // Add Bot Dialog state
    [ObservableProperty]
    private bool _isAddBotDialogOpen;

    [ObservableProperty]
    private string _newBotName = string.Empty;

    [ObservableProperty]
    private BotRolePreset _newBotRolePreset = BotRolePreset.Backend;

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

    // Add Worktree Dialog state
    [ObservableProperty]
    private bool _isAddWorktreeDialogOpen;

    [ObservableProperty]
    private ProjectModel? _targetProjectForNewWorktree;

    [ObservableProperty]
    private string _newWorktreeName = string.Empty;

    [ObservableProperty]
    private string _newWorktreeBranch = string.Empty;

    [ObservableProperty]
    private BotModel? _newWorktreeAssignedBot;

    [ObservableProperty]
    private string _newWorktreePurpose = string.Empty;

    [ObservableProperty]
    private string? _addWorktreeValidationError;

    [ObservableProperty]
    private string? _selectedWorktreeId;

    public event EventHandler<BotModel>? BotClicked;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessFileRequested;
    public event EventHandler<ProjectModel>? ProjectClicked;
    public event EventHandler<WorktreeModel>? WorktreeClicked;
    public event EventHandler<string>? StatusNotice;

    public LeftSidebarViewModel(
        IWorkspaceStateService workspaceState,
        IFolderPickerService folderPicker,
        IBotHarnessService? botHarnessService = null)
    {
        _workspaceState = workspaceState;
        _folderPicker = folderPicker;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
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
        if (_hasManualWorktreeBranch)
        {
            return;
        }

        var slug = _botHarnessService.BuildSlug(value);
        SetWorktreeBranchProgrammatically(string.IsNullOrWhiteSpace(value) ? string.Empty : $"feat/{slug}");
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

    public void RefreshForScope(string? ticketId)
    {
        _activeTicketId = ticketId;
        IsAllScope = string.IsNullOrWhiteSpace(ticketId);
        BotsSectionSubtitle = IsAllScope ? "전체" : "참여";
        ProjectsSectionSubtitle = IsAllScope ? "원본" : "워크트리";

        foreach (var existing in GroupedProjects)
        {
            _groupExpandedStates[existing.Group.Id] = existing.IsExpanded;
        }

        Bots.Clear();
        foreach (var bot in _workspaceState.GetBotsForScope(ticketId))
        {
            Bots.Add(bot);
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
            var isExpanded = _groupExpandedStates.TryGetValue(category.Group.Id, out var saved)
                ? saved
                : true;
            GroupedProjects.Add(new ProjectGroupNodeViewModel(category.Group, category.Projects, isExpanded));
        }

        HasNoProjectGroups = GroupedProjects.Count == 0;
    }

    [RelayCommand]
    private void SelectBot(BotModel? bot)
    {
        if (bot is null)
        {
            return;
        }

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

        ProjectClicked?.Invoke(this, project);
    }

    [RelayCommand]
    private void SelectWorktree(WorktreeModel? worktree)
    {
        if (worktree is null)
        {
            return;
        }

        SelectedWorktreeId = worktree.Id;
        WorktreeClicked?.Invoke(this, worktree);
    }

    [RelayCommand]
    private void OpenAddBotDialog()
    {
        _hasManualHarnessPath = false;
        NewBotName = string.Empty;
        NewBotRolePreset = BotRolePreset.Backend;
        NewBotRole = BotRolePresetMetadata.GetDefaultRoleSummary(BotRolePreset.Backend);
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

        AvailableBotsForWorktree.Clear();
        foreach (var bot in _workspaceState.GetAllBots())
        {
            AvailableBotsForWorktree.Add(bot);
        }

        _hasManualWorktreeBranch = false;
        TargetProjectForNewWorktree = project;
        NewWorktreeName = string.Empty;
        SetWorktreeBranchProgrammatically(string.Empty);
        NewWorktreeAssignedBot = AvailableBotsForWorktree.FirstOrDefault();
        NewWorktreePurpose = string.Empty;
        AddWorktreeValidationError = null;
        IsAddWorktreeDialogOpen = true;
    }

    [RelayCommand]
    private void CancelAddWorktree()
    {
        IsAddWorktreeDialogOpen = false;
        AddWorktreeValidationError = null;
    }

    [RelayCommand]
    private void ConfirmAddWorktree()
    {
        if (TargetProjectForNewWorktree is null)
        {
            AddWorktreeValidationError = "대상 프로젝트가 선택되지 않았습니다.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewWorktreeName))
        {
            AddWorktreeValidationError = "워크트리 이름을 입력해 주세요.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewWorktreeBranch))
        {
            AddWorktreeValidationError = "브랜치 이름을 입력해 주세요.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewWorktreePurpose))
        {
            AddWorktreeValidationError = "워크트리 생성 목적(작업·디버깅 메모)을 입력해 주세요.";
            return;
        }

        try
        {
            var created = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                TargetProjectForNewWorktree.Id,
                NewWorktreeName,
                NewWorktreeBranch,
                Purpose: NewWorktreePurpose,
                TicketId: _activeTicketId,
                AssignedBotId: NewWorktreeAssignedBot?.Id));

            IsAddWorktreeDialogOpen = false;
            AddWorktreeValidationError = null;
            RefreshForScope(_activeTicketId);
            SelectedWorktreeId = created.Id;
            StatusNotice?.Invoke(this, $"워크트리 '{created.Name}' ({created.BranchName}) 생성 완료");
            WorktreeClicked?.Invoke(this, created);
        }
        catch (Exception ex)
        {
            AddWorktreeValidationError = $"워크트리를 생성하지 못했습니다: {ex.Message}";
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
