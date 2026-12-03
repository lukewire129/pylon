using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Inspector;

public enum AllScopeInspectorTab
{
    TicketStatus,
    FilesAndGit
}

public enum InspectorTargetKind
{
    None,
    Project,
    Worktree,
    Bot
}

public sealed partial class RightInspectorViewModel : ObservableObject
{
    private const int DefaultCancelWaitTimeoutMs = 1500;

    private readonly IWorkspaceStateService _workspaceState;
    private readonly IGitService _gitService;
    private readonly IFileSystemService _fileSystem;
    private readonly IDiffService _diffService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IBotSessionStore? _botSessionStore;
    private readonly IFolderPickerService? _folderPicker;
    private readonly IShellLauncherService _shellLauncher;
    private readonly object _targetLoadSync = new();
    private readonly HashSet<Task> _inFlightLoadTasks = [];

    private CancellationTokenSource? _targetLoadCts;
    private Task? _activeLoadTask;
    private string? _activeTargetId;
    private bool _activeTargetIsRealPath;

    public ObservableCollection<TicketModel> Tickets { get; } = [];
    public ObservableCollection<GitFileChange> ChangedFiles { get; } = [];
    public ObservableCollection<FileTreeNode> FileTree { get; } = [];
    public ObservableCollection<TicketModel> ActiveBotTickets { get; } = [];
    public ObservableCollection<WorktreeModel> ActiveBotWorktrees { get; } = [];
    public ObservableCollection<BotModel> ActiveWorktreeParticipants { get; } = [];
    public ObservableCollection<BotModel> AvailableBotsToJoinWorktree { get; } = [];

    public IReadOnlyList<BotRolePreset> AvailableBotRolePresets { get; } =
    [
        BotRolePreset.Orchestrator,
        BotRolePreset.Backend,
        BotRolePreset.Frontend,
        BotRolePreset.QA,
        BotRolePreset.Custom
    ];

    public IReadOnlyList<AgentType> AvailableBotAgentTypes { get; } =
    [
        AgentType.Claude,
        AgentType.Codex,
        AgentType.Agy,
        AgentType.Copilot,
        AgentType.ScriptOnly
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeTicketStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    private bool _isAllScope = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeTicketStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    [NotifyPropertyChangedFor(nameof(IsTicketStatusTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsFilesTabSelected))]
    private AllScopeInspectorTab _allScopeTab = AllScopeInspectorTab.TicketStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBotTarget))]
    [NotifyPropertyChangedFor(nameof(IsProjectTarget))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(AllScopeDetailTabLabel))]
    private InspectorTargetKind _targetKind = InspectorTargetKind.None;

    [ObservableProperty]
    private string _activeTargetName = "선택된 워크트리 없음";

    [ObservableProperty]
    private string _activeTargetBranch = string.Empty;

    [ObservableProperty]
    private string _activeTargetPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeCard))]
    [NotifyCanExecuteChangedFor(nameof(AddBotToActiveWorktreeCommand))]
    private bool _isWorktreeTarget;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddBotToActiveWorktreeCommand))]
    private string? _activeWorktreeId;

    [ObservableProperty]
    private string _activeWorktreeAssignedBotName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorktreePurpose))]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeEmptyHint))]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeBody))]
    private string _activeWorktreePurpose = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeBody))]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeEmptyHint))]
    private bool _isWorktreePurposeExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeBody))]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeEmptyHint))]
    private bool _isEditingWorktreePurpose;

    [ObservableProperty]
    private string _worktreePurposeDraft = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddBotToActiveWorktreeCommand))]
    private BotModel? _selectedBotToJoinWorktree;

    [ObservableProperty]
    private bool _hasActiveWorktreeParticipants;

    [ObservableProperty]
    private bool _hasAvailableBotsToJoinWorktree;

    // Bot Inspector state
    [ObservableProperty]
    private string? _activeBotId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveBot))]
    [NotifyPropertyChangedFor(nameof(HasActiveBotDescription))]
    [NotifyPropertyChangedFor(nameof(HasActiveBotActivity))]
    [NotifyPropertyChangedFor(nameof(ActiveBotRolePresetDisplayName))]
    private BotModel? _activeBot;

    [ObservableProperty]
    private string _activeBotLaunchCommand = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotHarnessFolder))]
    [NotifyPropertyChangedFor(nameof(HasBotPolicy))]
    [NotifyPropertyChangedFor(nameof(HasBotPolicyError))]
    [NotifyPropertyChangedFor(nameof(BotPolicyErrorMessage))]
    private BotHarnessInfo? _activeBotHarnessInfo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveBotSession))]
    [NotifyPropertyChangedFor(nameof(ActiveBotLastActiveAtText))]
    private BotSessionState? _activeBotSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotInspectorError))]
    private string? _botInspectorErrorMessage;

    [ObservableProperty]
    private bool _hasActiveBotTickets;

    [ObservableProperty]
    private bool _hasActiveBotWorktrees;

    [ObservableProperty]
    private bool _isEditingBotSettings;

    [ObservableProperty]
    private string _editBotName = string.Empty;

    [ObservableProperty]
    private BotRolePreset _editBotRolePreset = BotRolePreset.Custom;

    [ObservableProperty]
    private string _editBotRole = string.Empty;

    [ObservableProperty]
    private AgentType _editBotAgentType = AgentType.Claude;

    [ObservableProperty]
    private string _editBotDescription = string.Empty;

    [ObservableProperty]
    private string _editBotHarnessPath = string.Empty;

    [ObservableProperty]
    private string? _botEditValidationError;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _hasNoChanges;

    [ObservableProperty]
    private bool _hasNoFiles;

    public bool IsBotTarget => TargetKind == InspectorTargetKind.Bot;
    public bool IsProjectTarget => TargetKind == InspectorTargetKind.Project;
    public bool ShowAllScopeTicketStatus => IsAllScope && AllScopeTab == AllScopeInspectorTab.TicketStatus;
    public bool ShowBotInspector => IsBotTarget && (!IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit);
    public bool ShowFilesAndGit => !IsBotTarget && (!IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit);
    public string AllScopeDetailTabLabel => IsBotTarget ? "봇 설정" : "파일 · Git";
    public bool IsTicketStatusTabSelected => AllScopeTab == AllScopeInspectorTab.TicketStatus;
    public bool IsFilesTabSelected => AllScopeTab == AllScopeInspectorTab.FilesAndGit;
    public bool ShowWorktreePurposeCard => IsWorktreeTarget;
    public bool HasWorktreePurpose => !string.IsNullOrWhiteSpace(ActiveWorktreePurpose);
    public bool ShowWorktreePurposeBody => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && HasWorktreePurpose;
    public bool ShowWorktreePurposeEmptyHint => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && !HasWorktreePurpose;

    public bool HasActiveBot => ActiveBot is not null;
    public bool HasActiveBotDescription => !string.IsNullOrWhiteSpace(ActiveBot?.Description);
    public bool HasActiveBotActivity => !string.IsNullOrWhiteSpace(ActiveBot?.CurrentActivity);
    public string ActiveBotRolePresetDisplayName => ActiveBot is null
        ? string.Empty
        : BotRolePresetMetadata.ToDisplayName(ActiveBot.RolePreset);
    public bool HasBotHarnessFolder => ActiveBotHarnessInfo?.FolderExists == true;
    public bool HasBotPolicy => ActiveBotHarnessInfo?.Policy is not null;
    public bool HasBotPolicyError => !string.IsNullOrWhiteSpace(ActiveBotHarnessInfo?.PolicyErrorMessage);
    public string? BotPolicyErrorMessage => ActiveBotHarnessInfo?.PolicyErrorMessage;
    public bool HasActiveBotSession => ActiveBotSession is not null;
    public string ActiveBotLastActiveAtText => ActiveBotSession is null
        ? string.Empty
        : ActiveBotSession.LastActiveAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public bool HasBotInspectorError => !string.IsNullOrWhiteSpace(BotInspectorErrorMessage);

    public event EventHandler<string>? TicketScopeRequested;
    public event EventHandler<(FileTreeNode Node, string Content)>? FileOpenRequested;
    public event EventHandler<(GitFileChange Change, DiffDocument Diff)>? DiffOpenRequested;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessDocumentRequested;
    public event EventHandler<BotModel>? BotTerminalFocusRequested;
    public event EventHandler<TicketModel>? BotTicketSelected;
    public event EventHandler<WorktreeModel>? BotWorktreeSelected;
    public event EventHandler<(BotModel Bot, WorktreeModel Worktree)>? BotWorktreeLaunchRequested;
    public event EventHandler<string>? StatusNotice;

    public RightInspectorViewModel(
        IWorkspaceStateService workspaceState,
        IGitService gitService,
        IFileSystemService fileSystem,
        IDiffService diffService,
        IBotHarnessService? botHarnessService = null,
        IBotSessionStore? botSessionStore = null,
        IFolderPickerService? folderPicker = null,
        IShellLauncherService? shellLauncher = null)
    {
        _workspaceState = workspaceState;
        _gitService = gitService;
        _fileSystem = fileSystem;
        _diffService = diffService;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _botSessionStore = botSessionStore;
        _folderPicker = folderPicker;
        _shellLauncher = shellLauncher ?? new NoopShellLauncherService();
    }

    partial void OnEditBotRolePresetChanged(BotRolePreset value)
    {
        if (string.IsNullOrWhiteSpace(EditBotRole) || IsPresetDefaultRole(EditBotRole))
        {
            EditBotRole = BotRolePresetMetadata.GetDefaultRoleSummary(value);
        }
    }

    public void RefreshTicketsList()
    {
        Tickets.Clear();
        foreach (var ticket in _workspaceState.GetTickets())
        {
            Tickets.Add(ticket);
        }
    }

    public async Task SetScopeAsync(string? ticketId)
    {
        RefreshTicketsList();
        IsAllScope = string.IsNullOrWhiteSpace(ticketId);

        if (IsAllScope)
        {
            if (IsBotTarget)
            {
                ClearBotMetadata();
                TargetKind = InspectorTargetKind.None;
            }

            AllScopeTab = AllScopeInspectorTab.TicketStatus;
            return;
        }

        var firstWorktree = _workspaceState.GetWorktreesForTicket(ticketId!).FirstOrDefault();
        if (firstWorktree is not null)
        {
            await LoadWorktreeAsync(firstWorktree);
            return;
        }

        ClearTarget("연결된 워크트리가 없습니다.");
    }

    public Task LoadBotAsync(BotModel bot)
    {
        if (bot is null)
        {
            return Task.CompletedTask;
        }

        CancelPendingOperations(waitTimeoutMs: 0);
        ClearWorktreeMetadata();
        TargetKind = InspectorTargetKind.Bot;
        ActiveBotId = bot.Id;
        IsEditingBotSettings = false;
        BotEditValidationError = null;

        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        var latest = _workspaceState.GetBot(bot.Id) ?? bot;
        PopulateBotDetails(latest);
        return Task.CompletedTask;
    }

    public async Task LoadWorktreeAsync(WorktreeModel worktree)
    {
        ClearBotMetadata();
        TargetKind = InspectorTargetKind.Worktree;
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        ApplyWorktreeMetadata(worktree);
        await LoadDirectoryTargetAsync(
            worktree.Id,
            worktree.Name,
            worktree.BranchName,
            worktree.Path,
            worktree.IsRealPath);
    }

    public async Task LoadProjectAsync(ProjectModel project)
    {
        ClearBotMetadata();
        ClearWorktreeMetadata();
        TargetKind = InspectorTargetKind.Project;
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        await LoadDirectoryTargetAsync(
            project.Id,
            project.Name,
            project.DefaultBranch,
            project.RootPath,
            project.IsRealPath);
    }

    public void RefreshActiveState()
    {
        if (TargetKind == InspectorTargetKind.Bot)
        {
            if (string.IsNullOrWhiteSpace(ActiveBotId))
            {
                return;
            }

            var latestBot = _workspaceState.GetBot(ActiveBotId);
            if (latestBot is null)
            {
                ClearBotMetadata();
                TargetKind = InspectorTargetKind.None;
                if (IsAllScope)
                {
                    AllScopeTab = AllScopeInspectorTab.TicketStatus;
                }

                return;
            }

            PopulateBotDetails(latestBot);
            return;
        }

        if (TargetKind == InspectorTargetKind.Worktree)
        {
            RefreshActiveWorktreeMetadata();
            return;
        }

        if (TargetKind == InspectorTargetKind.Project && !string.IsNullOrWhiteSpace(_activeTargetId))
        {
            var project = _workspaceState.GetProject(_activeTargetId);
            if (project is null)
            {
                return;
            }

            var rootWorktree = _workspaceState.GetAllWorktrees()
                .FirstOrDefault(w =>
                    string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(w.Path.TrimEnd('\\', '/'), project.RootPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            ActiveTargetBranch = rootWorktree?.BranchName ?? project.DefaultBranch;
        }
    }

    public void RefreshActiveWorktreeMetadata()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId))
        {
            return;
        }

        var latest = _workspaceState.GetWorktree(ActiveWorktreeId);
        if (latest is null)
        {
            return;
        }

        ActiveTargetName = latest.Name;
        ActiveTargetBranch = latest.BranchName;
        ActiveTargetPath = latest.Path;
        SyncWorktreeParticipants(latest);

        if (!IsEditingWorktreePurpose)
        {
            ActiveWorktreePurpose = latest.EffectivePurpose;
        }
    }

    [RelayCommand]
    private void ToggleWorktreePurposeExpanded()
    {
        IsWorktreePurposeExpanded = !IsWorktreePurposeExpanded;
    }

    [RelayCommand]
    private void BeginEditWorktreePurpose()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId))
        {
            return;
        }

        WorktreePurposeDraft = ActiveWorktreePurpose;
        IsWorktreePurposeExpanded = true;
        IsEditingWorktreePurpose = true;
    }

    [RelayCommand]
    private void SaveWorktreePurpose()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId))
        {
            return;
        }

        var updated = _workspaceState.UpdateWorktreePurpose(ActiveWorktreeId, WorktreePurposeDraft);
        if (updated is not null)
        {
            ActiveWorktreePurpose = updated.Purpose;
            StatusNotice?.Invoke(this, $"워크트리 '{updated.Name}' 목적을 저장했습니다.");
        }

        IsEditingWorktreePurpose = false;
    }

    [RelayCommand]
    private void CancelEditWorktreePurpose()
    {
        IsEditingWorktreePurpose = false;
        WorktreePurposeDraft = ActiveWorktreePurpose;
    }

    [RelayCommand(CanExecute = nameof(CanAddBotToActiveWorktree))]
    private void AddBotToActiveWorktree()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId) || SelectedBotToJoinWorktree is null)
        {
            return;
        }

        var bot = SelectedBotToJoinWorktree;
        var updated = _workspaceState.AddBotToWorktree(ActiveWorktreeId, bot.Id);
        if (updated is null)
        {
            return;
        }

        SyncWorktreeParticipants(updated);
        StatusNotice?.Invoke(this, $"워크트리 '{updated.Name}'에 봇 '{bot.Name}'을(를) 참여시켰습니다.");
    }

    private bool CanAddBotToActiveWorktree()
    {
        return IsWorktreeTarget &&
               !string.IsNullOrWhiteSpace(ActiveWorktreeId) &&
               SelectedBotToJoinWorktree is not null;
    }

    [RelayCommand]
    private void RemoveBotFromActiveWorktree(BotModel? bot)
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId) || bot is null)
        {
            return;
        }

        var updated = _workspaceState.RemoveBotFromWorktree(ActiveWorktreeId, bot.Id);
        if (updated is null)
        {
            return;
        }

        SyncWorktreeParticipants(updated);
        StatusNotice?.Invoke(this, $"워크트리 '{updated.Name}'에서 봇 '{bot.Name}'을(를) 제외했습니다.");
    }

    [RelayCommand]
    private void LaunchBotInActiveWorktree(BotModel? bot)
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId) || bot is null)
        {
            return;
        }

        var worktree = _workspaceState.GetWorktree(ActiveWorktreeId);
        if (worktree is null)
        {
            return;
        }

        BotWorktreeLaunchRequested?.Invoke(this, (bot, worktree));
    }

    [RelayCommand]
    private void BeginEditBotSettings()
    {
        if (ActiveBot is null)
        {
            return;
        }

        PopulateEditBotDraft(ActiveBot);
        BotEditValidationError = null;
        IsEditingBotSettings = true;
    }

    [RelayCommand]
    private void CancelEditBotSettings()
    {
        IsEditingBotSettings = false;
        BotEditValidationError = null;
        if (ActiveBot is not null)
        {
            PopulateEditBotDraft(ActiveBot);
        }
    }

    [RelayCommand]
    private void BrowseEditBotHarnessFolder()
    {
        if (_folderPicker is null)
        {
            return;
        }

        var picked = _folderPicker.PickFolder("봇 하네스 폴더 선택");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            EditBotHarnessPath = picked;
        }
    }

    [RelayCommand]
    private void SaveBotSettings()
    {
        if (ActiveBot is null)
        {
            return;
        }

        var trimmedName = EditBotName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            BotEditValidationError = "봇 이름을 입력해 주세요.";
            return;
        }

        var updated = _workspaceState.UpdateBot(
            ActiveBot.Id,
            new BotUpdateRequest(
                Name: trimmedName,
                Role: EditBotRole.Trim(),
                RolePreset: EditBotRolePreset,
                AgentType: EditBotAgentType,
                Description: EditBotDescription.Trim(),
                HarnessPath: EditBotHarnessPath.Trim()));

        if (updated is null)
        {
            BotEditValidationError = "봇 정보를 저장하지 못했습니다. 대상 봇을 찾을 수 없습니다.";
            return;
        }

        IsEditingBotSettings = false;
        BotEditValidationError = null;
        PopulateBotDetails(updated);
        StatusNotice?.Invoke(this, $"봇 '{updated.Name}' 설정을 저장했습니다.");
    }

    [RelayCommand]
    private void OpenBotHarnessFolder()
    {
        var path = !string.IsNullOrWhiteSpace(ActiveBotHarnessInfo?.HarnessPath)
            ? ActiveBotHarnessInfo.HarnessPath
            : ActiveBot?.HarnessPath;

        if (string.IsNullOrWhiteSpace(path))
        {
            BotInspectorErrorMessage = "하네스 경로가 설정되지 않았습니다.";
            return;
        }

        var opened = _shellLauncher.OpenFolder(path);
        if (opened)
        {
            BotInspectorErrorMessage = null;
            StatusNotice?.Invoke(this, $"하네스 폴더 열기: {path}");
            return;
        }

        if (!Directory.Exists(path))
        {
            BotInspectorErrorMessage = "하네스 폴더가 존재하지 않습니다.";
        }

        StatusNotice?.Invoke(this, $"하네스 폴더를 열 수 없습니다: {path}");
    }

    [RelayCommand]
    private void OpenBotHarnessDocument(string? fileName)
    {
        if (ActiveBot is null || string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }

        BotHarnessDocumentRequested?.Invoke(this, (ActiveBot, fileName.Trim()));
    }

    [RelayCommand]
    private void FocusActiveBotTerminal()
    {
        if (ActiveBot is null)
        {
            return;
        }

        BotTerminalFocusRequested?.Invoke(this, ActiveBot);
    }

    [RelayCommand]
    private void RefreshBotInspector()
    {
        if (string.IsNullOrWhiteSpace(ActiveBotId))
        {
            return;
        }

        var latest = _workspaceState.GetBot(ActiveBotId);
        if (latest is null)
        {
            ClearBotMetadata();
            TargetKind = InspectorTargetKind.None;
            return;
        }

        PopulateBotDetails(latest);
    }

    [RelayCommand]
    private void SelectBotTicket(TicketModel? ticket)
    {
        if (ticket is null)
        {
            return;
        }

        BotTicketSelected?.Invoke(this, ticket);
    }

    [RelayCommand]
    private void SelectBotWorktree(WorktreeModel? worktree)
    {
        if (worktree is null)
        {
            return;
        }

        BotWorktreeSelected?.Invoke(this, worktree);
    }

    [RelayCommand]
    private void LaunchActiveBotInWorktree(WorktreeModel? worktree)
    {
        if (ActiveBot is null || worktree is null)
        {
            return;
        }

        BotWorktreeLaunchRequested?.Invoke(this, (ActiveBot, worktree));
    }

    [RelayCommand]
    private async Task ReturnToFilesAndGitAsync()
    {
        if (!IsBotTarget)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_activeTargetId))
        {
            var worktree = _workspaceState.GetWorktree(_activeTargetId);
            if (worktree is not null)
            {
                await LoadWorktreeAsync(worktree);
                return;
            }

            var project = _workspaceState.GetProject(_activeTargetId);
            if (project is not null)
            {
                await LoadProjectAsync(project);
                return;
            }
        }

        var firstProject = _workspaceState.GetAllProjects().FirstOrDefault();
        if (firstProject is not null)
        {
            await LoadProjectAsync(firstProject);
            return;
        }

        ClearBotMetadata();
        TargetKind = InspectorTargetKind.None;
    }

    [RelayCommand]
    private void SelectTicketStatusTab()
    {
        AllScopeTab = AllScopeInspectorTab.TicketStatus;
    }

    [RelayCommand]
    private void SelectFilesAndGitTab()
    {
        AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        if (IsBotTarget)
        {
            return;
        }

        if (FileTree.Count == 0 && ChangedFiles.Count == 0)
        {
            var firstProject = _workspaceState.GetAllProjects().FirstOrDefault();
            if (firstProject is not null)
            {
                _ = LoadProjectAsync(firstProject);
            }
        }
    }

    [RelayCommand]
    private void SwitchToTicket(TicketModel? ticket)
    {
        if (ticket is null)
        {
            return;
        }

        TicketScopeRequested?.Invoke(this, ticket.Id);
    }

    [RelayCommand]
    public async Task OpenChangedFileAsync(GitFileChange? change)
    {
        if (change is null)
        {
            return;
        }

        try
        {
            var pair = await _gitService.GetFileDiffContentsAsync(change, ActiveTargetPath);
            var diff = _diffService.BuildDiff(
                change.RelativePath,
                pair.StatusLabel,
                pair.OldContent,
                pair.NewContent);

            DiffOpenRequested?.Invoke(this, (change, diff));
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Diff를 불러오지 못했습니다: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task OpenFileNodeAsync(FileTreeNode? node)
    {
        if (node is null || node.IsDirectory)
        {
            return;
        }

        try
        {
            var content = await _fileSystem.ReadFileContentAsync(node);
            FileOpenRequested?.Invoke(this, (node, content));
        }
        catch (Exception ex)
        {
            ErrorMessage = $"파일을 열지 못했습니다: {ex.Message}";
        }
    }

    public async Task RefreshCurrentTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeTargetId) || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        await LoadDirectoryTargetAsync(
            _activeTargetId,
            ActiveTargetName,
            ActiveTargetBranch,
            ActiveTargetPath,
            _activeTargetIsRealPath);
    }

    public void CancelPendingOperations(int waitTimeoutMs = DefaultCancelWaitTimeoutMs)
    {
        CancellationTokenSource? ctsToCancel;
        Task[] tasksToWait = [];

        lock (_targetLoadSync)
        {
            ctsToCancel = _targetLoadCts;
            _targetLoadCts = null;

            if (waitTimeoutMs > 0)
            {
                var pending = new List<Task>(_inFlightLoadTasks.Count + 1);
                foreach (var task in _inFlightLoadTasks)
                {
                    if (!task.IsCompleted)
                    {
                        pending.Add(task);
                    }
                }

                if (_activeLoadTask is { IsCompleted: false } activeTask && !pending.Contains(activeTask))
                {
                    pending.Add(activeTask);
                }

                tasksToWait = pending.ToArray();
            }
        }

        CancelSafely(ctsToCancel);

        if (waitTimeoutMs > 0 && tasksToWait.Length > 0)
        {
            try
            {
                Task.WhenAll(tasksToWait).Wait(waitTimeoutMs);
            }
            catch
            {
                // Ignore cancellation or transient I/O errors during shutdown cleanup.
            }
        }

        bool hasActiveLoad;
        lock (_targetLoadSync)
        {
            hasActiveLoad = _targetLoadCts is not null;
        }

        if (!hasActiveLoad)
        {
            IsLoading = false;
        }
    }

    private async Task LoadDirectoryTargetAsync(
        string targetId,
        string name,
        string branch,
        string path,
        bool isRealPath)
    {
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        var ioCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ioTask = ioCompletion.Task;

        var previousCts = BeginTargetLoad(cts, ioTask);
        CancelSafely(previousCts);

        _activeTargetId = targetId;
        _activeTargetIsRealPath = isRealPath;
        ActiveTargetName = name;
        ActiveTargetBranch = branch;
        ActiveTargetPath = path;
        IsLoading = true;
        ErrorMessage = null;

        try
        {
            if (token.IsCancellationRequested || !IsCurrentLoad(cts))
            {
                return;
            }

            // Offload real-path git calls to the thread pool so CancelPendingOperations
            // on the WPF UI thread never deadlocks waiting for process termination.
            var changesTask = isRealPath
                ? Task.Run(() => _gitService.GetChangedFilesAsync(targetId, path, isRealPath, token), token)
                : _gitService.GetChangedFilesAsync(targetId, path, isRealPath, token);
            var treeTask = _fileSystem.LoadFileTreeAsync(targetId, path, isRealPath, token);

            var whenAllTask = Task.WhenAll(changesTask, treeTask);
            _ = whenAllTask.ContinueWith(
                static (_, state) => ((TaskCompletionSource)state!).TrySetResult(),
                ioCompletion,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            await whenAllTask;

            if (token.IsCancellationRequested || !IsCurrentLoad(cts))
            {
                return;
            }

            ChangedFiles.Clear();
            foreach (var item in changesTask.Result)
            {
                ChangedFiles.Add(item);
            }

            FileTree.Clear();
            foreach (var node in treeTask.Result)
            {
                FileTree.Add(node);
            }

            HasNoChanges = ChangedFiles.Count == 0;
            HasNoFiles = FileTree.Count == 0;
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded or shutdown-canceled directory loads.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && IsCurrentLoad(cts))
            {
                ErrorMessage = $"파일/Git 상태를 읽는 중 오류가 발생했습니다: {ex.Message}";
            }
        }
        finally
        {
            ioCompletion.TrySetResult();
            var isCurrent = EndTargetLoad(cts, ioTask);
            if (isCurrent && !token.IsCancellationRequested)
            {
                IsLoading = false;
            }
        }
    }

    private CancellationTokenSource? BeginTargetLoad(CancellationTokenSource cts, Task ioTask)
    {
        lock (_targetLoadSync)
        {
            var previous = _targetLoadCts;
            _targetLoadCts = cts;
            _activeLoadTask = ioTask;
            _inFlightLoadTasks.Add(ioTask);
            return previous;
        }
    }

    private bool EndTargetLoad(CancellationTokenSource cts, Task ioTask)
    {
        lock (_targetLoadSync)
        {
            _inFlightLoadTasks.Remove(ioTask);
            if (ReferenceEquals(_activeLoadTask, ioTask))
            {
                _activeLoadTask = null;
            }

            if (ReferenceEquals(_targetLoadCts, cts))
            {
                _targetLoadCts = null;
                return true;
            }

            return false;
        }
    }

    private bool IsCurrentLoad(CancellationTokenSource cts)
    {
        lock (_targetLoadSync)
        {
            return ReferenceEquals(_targetLoadCts, cts);
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completed and disposed by the owning load operation.
        }
    }

    private void ClearTarget(string emptyTitle)
    {
        CancelPendingOperations(waitTimeoutMs: 0);
        ClearBotMetadata();
        ClearWorktreeMetadata();
        TargetKind = InspectorTargetKind.None;
        ActiveTargetName = emptyTitle;
        ActiveTargetBranch = string.Empty;
        ActiveTargetPath = string.Empty;
        ChangedFiles.Clear();
        FileTree.Clear();
        HasNoChanges = true;
        HasNoFiles = true;
        ErrorMessage = null;
    }

    private void ApplyWorktreeMetadata(WorktreeModel worktree)
    {
        IsWorktreeTarget = true;
        ActiveWorktreeId = worktree.Id;
        ActiveWorktreePurpose = worktree.EffectivePurpose;
        WorktreePurposeDraft = ActiveWorktreePurpose;
        IsEditingWorktreePurpose = false;
        SyncWorktreeParticipants(worktree);
    }

    private void ClearWorktreeMetadata()
    {
        IsWorktreeTarget = false;
        ActiveWorktreeId = null;
        ActiveWorktreeAssignedBotName = string.Empty;
        ActiveWorktreePurpose = string.Empty;
        WorktreePurposeDraft = string.Empty;
        IsEditingWorktreePurpose = false;
        ActiveWorktreeParticipants.Clear();
        AvailableBotsToJoinWorktree.Clear();
        SelectedBotToJoinWorktree = null;
        HasActiveWorktreeParticipants = false;
        HasAvailableBotsToJoinWorktree = false;
    }

    private void SyncWorktreeParticipants(WorktreeModel worktree)
    {
        var previousSelectedId = SelectedBotToJoinWorktree?.Id;
        var participantIds = worktree.EffectiveParticipantBotIds;
        var participantSet = new HashSet<string>(participantIds, StringComparer.OrdinalIgnoreCase);

        ActiveWorktreeParticipants.Clear();
        foreach (var botId in participantIds)
        {
            var bot = _workspaceState.GetBot(botId);
            if (bot is not null)
            {
                ActiveWorktreeParticipants.Add(bot);
            }
        }

        AvailableBotsToJoinWorktree.Clear();
        foreach (var bot in _workspaceState.GetAllBots())
        {
            if (!participantSet.Contains(bot.Id))
            {
                AvailableBotsToJoinWorktree.Add(bot);
            }
        }

        HasActiveWorktreeParticipants = ActiveWorktreeParticipants.Count > 0;
        HasAvailableBotsToJoinWorktree = AvailableBotsToJoinWorktree.Count > 0;

        SelectedBotToJoinWorktree = !string.IsNullOrWhiteSpace(previousSelectedId)
            ? AvailableBotsToJoinWorktree.FirstOrDefault(b =>
                  string.Equals(b.Id, previousSelectedId, StringComparison.OrdinalIgnoreCase))
              ?? AvailableBotsToJoinWorktree.FirstOrDefault()
            : AvailableBotsToJoinWorktree.FirstOrDefault();

        ActiveWorktreeAssignedBotName = FormatParticipantSummary(ActiveWorktreeParticipants);
    }

    private void PopulateBotDetails(BotModel bot)
    {
        ActiveBotId = bot.Id;
        ActiveBot = bot;
        BotInspectorErrorMessage = null;

        ActiveBotSession = LoadBotSession(bot);
        ActiveBotLaunchCommand = AgentTypeMetadata.GetDefaultLaunchCommand(
            bot.AgentType,
            bot.Name,
            ActiveBotSession?.LastAgentSessionId,
            ActiveBotSession?.ResumeOnReopen == true) ?? "스크립트 전용";

        try
        {
            ActiveBotHarnessInfo = _botHarnessService.ReadHarnessInfo(bot);
        }
        catch (Exception ex)
        {
            ActiveBotHarnessInfo = null;
            BotInspectorErrorMessage = $"봇 하네스 정보를 읽지 못했습니다: {ex.Message}";
        }

        ActiveBotTickets.Clear();
        foreach (var ticket in _workspaceState.GetTicketsForBot(bot.Id))
        {
            ActiveBotTickets.Add(ticket);
        }

        HasActiveBotTickets = ActiveBotTickets.Count > 0;

        ActiveBotWorktrees.Clear();
        foreach (var worktree in _workspaceState.GetWorktreesForBot(bot.Id))
        {
            ActiveBotWorktrees.Add(worktree);
        }

        HasActiveBotWorktrees = ActiveBotWorktrees.Count > 0;

        if (!IsEditingBotSettings)
        {
            PopulateEditBotDraft(bot);
        }
    }

    private void PopulateEditBotDraft(BotModel bot)
    {
        EditBotName = bot.Name;
        EditBotRolePreset = bot.RolePreset;
        EditBotRole = bot.Role;
        EditBotAgentType = bot.AgentType;
        EditBotDescription = bot.Description;
        EditBotHarnessPath = bot.HarnessPath;
    }

    private void ClearBotMetadata()
    {
        ActiveBotId = null;
        ActiveBot = null;
        ActiveBotLaunchCommand = string.Empty;
        ActiveBotHarnessInfo = null;
        ActiveBotSession = null;
        BotInspectorErrorMessage = null;
        ActiveBotTickets.Clear();
        ActiveBotWorktrees.Clear();
        HasActiveBotTickets = false;
        HasActiveBotWorktrees = false;
        IsEditingBotSettings = false;
        BotEditValidationError = null;
    }

    private BotSessionState? LoadBotSession(BotModel bot)
    {
        try
        {
            if (_botSessionStore is not null)
            {
                return _botSessionStore.Load(bot);
            }

            if (string.IsNullOrWhiteSpace(bot.HarnessPath))
            {
                return null;
            }

            return new BotSessionStore(_botHarnessService).Load(bot);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatParticipantSummary(IReadOnlyList<BotModel> participants)
    {
        if (participants.Count == 0)
        {
            return string.Empty;
        }

        if (participants.Count == 1)
        {
            return participants[0].Name;
        }

        return string.Join(", ", participants.Select(b => b.Name));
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
