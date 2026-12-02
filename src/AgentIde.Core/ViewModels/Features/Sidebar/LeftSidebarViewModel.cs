using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Sidebar;

public sealed partial class LeftSidebarViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly IFolderPickerService _folderPicker;
    private string? _activeJobId;

    public ObservableCollection<BotModel> Bots { get; } = [];
    public ObservableCollection<SidebarProjectGroup> ProjectGroups { get; } = [];

    public IReadOnlyList<AgentType> AvailableAgentTypes { get; } =
    [
        AgentType.Claude,
        AgentType.Codex,
        AgentType.Agy,
        AgentType.Copilot,
        AgentType.ScriptOnly
    ];

    [ObservableProperty]
    private bool _isAllScope = true;

    [ObservableProperty]
    private string _botsSectionSubtitle = "등록된 전체 봇";

    [ObservableProperty]
    private string _projectsSectionSubtitle = "원본 프로젝트";

    [ObservableProperty]
    private bool _isAddBotDialogOpen;

    [ObservableProperty]
    private string _newBotName = string.Empty;

    [ObservableProperty]
    private string _newBotRole = string.Empty;

    [ObservableProperty]
    private AgentType _newBotAgentType = AgentType.Claude;

    [ObservableProperty]
    private string _newBotDescription = string.Empty;

    [ObservableProperty]
    private string? _addBotValidationError;

    [ObservableProperty]
    private string? _selectedWorktreeId;

    public event EventHandler<BotModel>? BotClicked;
    public event EventHandler<ProjectModel>? ProjectClicked;
    public event EventHandler<WorktreeModel>? WorktreeClicked;
    public event EventHandler<string>? StatusNotice;

    public LeftSidebarViewModel(
        IWorkspaceStateService workspaceState,
        IFolderPickerService folderPicker)
    {
        _workspaceState = workspaceState;
        _folderPicker = folderPicker;
    }

    public void RefreshForScope(string? jobId)
    {
        _activeJobId = jobId;
        IsAllScope = string.IsNullOrWhiteSpace(jobId);
        BotsSectionSubtitle = IsAllScope ? "전체 봇" : "참여 봇";
        ProjectsSectionSubtitle = IsAllScope ? "원본 프로젝트" : "연관 프로젝트 · 워크트리";

        Bots.Clear();
        foreach (var bot in _workspaceState.GetBotsForScope(jobId))
        {
            Bots.Add(bot);
        }

        ProjectGroups.Clear();
        foreach (var group in _workspaceState.GetSidebarProjects(jobId))
        {
            ProjectGroups.Add(group);
        }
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
        NewBotName = string.Empty;
        NewBotRole = string.Empty;
        NewBotAgentType = AgentType.Claude;
        NewBotDescription = string.Empty;
        AddBotValidationError = null;
        IsAddBotDialogOpen = true;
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

        var created = _workspaceState.AddBot(
            NewBotName,
            NewBotRole,
            NewBotAgentType,
            NewBotDescription,
            _activeJobId);

        IsAddBotDialogOpen = false;
        AddBotValidationError = null;
        RefreshForScope(_activeJobId);
        StatusNotice?.Invoke(this, $"봇 '{created.Name}' ({created.AgentBadge})을(를) 추가했습니다.");
    }

    [RelayCommand]
    private async Task AddLocalProjectAsync()
    {
        var pickedFolder = _folderPicker.PickFolder("등록할 로컬 Git 프로젝트 폴더 선택");
        if (string.IsNullOrWhiteSpace(pickedFolder))
        {
            return;
        }

        var project = await _workspaceState.RegisterLocalProjectAsync(pickedFolder, _activeJobId);
        RefreshForScope(_activeJobId);
        StatusNotice?.Invoke(this, $"프로젝트 '{project.Name}' ({project.DefaultBranch})을(를) 등록했습니다.");
        ProjectClicked?.Invoke(this, project);
    }
}
