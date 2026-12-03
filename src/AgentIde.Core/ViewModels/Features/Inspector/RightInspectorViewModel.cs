using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.ViewModels.Features.Workspace;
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

public sealed partial class WorktreeRunItemViewModel : ObservableObject
{
    public string WorktreeId { get; }
    public string ProjectName { get; }
    public string WorktreeName { get; }
    public string BranchName { get; }
    public WorktreeRunStatus RunStatus { get; }
    public string RunStatusText { get; }
    public string AgentBadge { get; }
    public bool HasAgentBadge => !string.IsNullOrWhiteSpace(AgentBadge);
    public string? RunSessionId { get; }
    public bool HasSessionId => !string.IsNullOrWhiteSpace(RunSessionId);
    public string SummaryText { get; }
    public bool HasSummaryText => !string.IsNullOrWhiteSpace(SummaryText);
    public string TimeText { get; }
    public bool HasTimeText => !string.IsNullOrWhiteSpace(TimeText);
    public bool IsRunActive => RunStatus == WorktreeRunStatus.Running;
    public string ResumeCommandPreview { get; }

    [ObservableProperty]
    private bool _isExpanded;

    public WorktreeRunItemViewModel(
        WorktreeModel worktree,
        string projectName,
        AgentType effectiveAgentType,
        bool isExpanded)
    {
        WorktreeId = worktree.Id;
        ProjectName = projectName;
        WorktreeName = worktree.Name;
        BranchName = worktree.BranchName;
        RunStatus = worktree.RunStatus;
        RunStatusText = worktree.RunStatusText;
        AgentBadge = worktree.RunAgentType.HasValue
            ? worktree.RunAgentBadge
            : AgentTypeMetadata.ToBadgeText(effectiveAgentType);
        RunSessionId = worktree.RunSessionId;
        SummaryText = worktree.EffectiveSummaryText;
        TimeText = FormatRunTimeText(worktree.RunStartedAt, worktree.RunCompletedAt);
        ResumeCommandPreview = AgentTypeMetadata.GetResumeLaunchCommand(effectiveAgentType, worktree.RunSessionId)
            ?? "PowerShell";
        _isExpanded = isExpanded;
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
    }

    internal static string FormatRunTimeText(DateTimeOffset? startedAt, DateTimeOffset? completedAt)
    {
        if (!startedAt.HasValue)
        {
            return string.Empty;
        }

        var startStr = startedAt.Value.ToLocalTime().ToString("HH:mm:ss");
        if (!completedAt.HasValue)
        {
            return $"시작 {startStr}";
        }

        var endStr = completedAt.Value.ToLocalTime().ToString("HH:mm:ss");
        return $"{startStr} → {endStr}";
    }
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
    private CancellationTokenSource? _harnessLoadCts;
    private Task? _activeLoadTask;
    private string? _activeTargetId;
    private string? _activeScopeTicketId;
    private bool _activeTargetIsRealPath;

    public ObservableCollection<TicketModel> Tickets { get; } = [];
    public ObservableCollection<TicketOpenProjectSummary> ActiveTicketOpenProjects { get; } = [];
    public ObservableCollection<WorktreeRunItemViewModel> ActiveTicketWorktreeRuns { get; } = [];
    public ObservableCollection<GitFileChange> ChangedFiles { get; } = [];
    public ObservableCollection<FileTreeNode> FileTree { get; } = [];
    public ObservableCollection<HarnessTreeNode> HarnessTree { get; } = [];
    public ObservableCollection<WorkflowRuleItemViewModel> ChiefWorkflowRules { get; } = [];
    public ObservableCollection<TicketModel> ActiveBotTickets { get; } = [];
    public ObservableCollection<WorktreeModel> ActiveBotWorktrees { get; } = [];
    private readonly Dictionary<string, bool> _worktreeRunExpandedStates = new(StringComparer.OrdinalIgnoreCase);

    private static readonly BotRolePreset[] SpecialistBotRolePresets =
    [
        BotRolePreset.Orchestrator,
        BotRolePreset.Backend,
        BotRolePreset.Frontend,
        BotRolePreset.QA,
        BotRolePreset.Custom
    ];

    private static readonly BotRolePreset[] ChiefBotRolePresets =
    [
        BotRolePreset.Chief,
        BotRolePreset.Orchestrator,
        BotRolePreset.Backend,
        BotRolePreset.Frontend,
        BotRolePreset.QA,
        BotRolePreset.Custom
    ];

    public ObservableCollection<BotRolePreset> AvailableBotRolePresets { get; } =
        new(SpecialistBotRolePresets);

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
    [NotifyPropertyChangedFor(nameof(ShowWorktreeRunCard))]
    private bool _isWorktreeTarget;

    [ObservableProperty]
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
    [NotifyPropertyChangedFor(nameof(ActiveWorktreeRunStatusText))]
    [NotifyPropertyChangedFor(nameof(IsActiveWorktreeRunActive))]
    private WorktreeRunStatus _activeWorktreeRunStatus = WorktreeRunStatus.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWorktreeRunAgentBadge))]
    private string _activeWorktreeRunAgentBadge = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWorktreeRunSessionId))]
    private string? _activeWorktreeRunSessionId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWorktreeRunSummary))]
    private string _activeWorktreeRunSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveWorktreeRunTimeText))]
    private string _activeWorktreeRunTimeText = string.Empty;

    [ObservableProperty]
    private string _activeWorktreeResumeCommandPreview = "claude --continue";

    [ObservableProperty]
    private bool _isWorktreeRunExpanded = true;

    [ObservableProperty]
    private bool _hasActiveTicketWorktreeRuns;

    [ObservableProperty]
    private bool _isTicketRunsSectionExpanded = true;

    // Bot Inspector state
    [ObservableProperty]
    private string? _activeBotId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveBot))]
    [NotifyPropertyChangedFor(nameof(IsActiveBotChief))]
    [NotifyPropertyChangedFor(nameof(HasActiveBotDescription))]
    [NotifyPropertyChangedFor(nameof(HasActiveBotActivity))]
    [NotifyPropertyChangedFor(nameof(ActiveBotRolePresetDisplayName))]
    private BotModel? _activeBot;

    [ObservableProperty]
    private int _chiefActiveWorkflowRuleCount;

    [ObservableProperty]
    private int _chiefTotalWorkflowRuleCount;

    [ObservableProperty]
    private bool _hasNoChiefWorkflowRules;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeLoaded))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeNotConfigured))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeMissingFolder))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeError))]
    private HarnessTreeLoadState _harnessTreeState = HarnessTreeLoadState.NotConfigured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeLoaded))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeNotConfigured))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeMissingFolder))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeEmpty))]
    [NotifyPropertyChangedFor(nameof(ShowHarnessTreeError))]
    private bool _isLoadingHarnessTree;

    [ObservableProperty]
    private string? _harnessTreeErrorMessage;

    [ObservableProperty]
    private int _harnessTotalFileCount;

    [ObservableProperty]
    private int _harnessTotalDirectoryCount;

    [ObservableProperty]
    private bool _showHarnessSystemFiles = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedHarnessTargetLabel))]
    [NotifyPropertyChangedFor(nameof(HasSelectedHarnessSubfolder))]
    private string _selectedHarnessDirectoryRelativePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewHarnessEntryPromptLabel))]
    [NotifyPropertyChangedFor(nameof(NewHarnessEntryConfirmText))]
    private bool _isCreatingHarnessEntry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewHarnessEntryPromptLabel))]
    [NotifyPropertyChangedFor(nameof(NewHarnessEntryConfirmText))]
    private bool _isCreatingHarnessDirectory;

    [ObservableProperty]
    private string _newHarnessEntryName = string.Empty;

    [ObservableProperty]
    private string? _newHarnessEntryValidationError;

    [ObservableProperty]
    private bool _hasActiveTicketOpenProjects;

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
    public bool ShowWorktreeRunCard => IsWorktreeTarget;
    public bool HasWorktreePurpose => !string.IsNullOrWhiteSpace(ActiveWorktreePurpose);
    public bool ShowWorktreePurposeBody => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && HasWorktreePurpose;
    public bool ShowWorktreePurposeEmptyHint => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && !HasWorktreePurpose;
    public string ActiveWorktreeRunStatusText => WorktreeRunStatusMetadata.ToDisplayText(ActiveWorktreeRunStatus);
    public bool IsActiveWorktreeRunActive => ActiveWorktreeRunStatus == WorktreeRunStatus.Running;
    public bool HasActiveWorktreeRunAgentBadge => !string.IsNullOrWhiteSpace(ActiveWorktreeRunAgentBadge);
    public bool HasActiveWorktreeRunSessionId => !string.IsNullOrWhiteSpace(ActiveWorktreeRunSessionId);
    public bool HasActiveWorktreeRunSummary => !string.IsNullOrWhiteSpace(ActiveWorktreeRunSummary);
    public bool HasActiveWorktreeRunTimeText => !string.IsNullOrWhiteSpace(ActiveWorktreeRunTimeText);

    public bool HasActiveBot => ActiveBot is not null;
    public bool IsActiveBotChief => ActiveBot?.IsChief == true;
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

    public bool ShowHarnessTreeLoaded => !IsLoadingHarnessTree && HarnessTreeState == HarnessTreeLoadState.Loaded;
    public bool ShowHarnessTreeNotConfigured => !IsLoadingHarnessTree && HarnessTreeState == HarnessTreeLoadState.NotConfigured;
    public bool ShowHarnessTreeMissingFolder => !IsLoadingHarnessTree && HarnessTreeState == HarnessTreeLoadState.FolderNotFound;
    public bool ShowHarnessTreeEmpty => !IsLoadingHarnessTree && HarnessTreeState == HarnessTreeLoadState.Empty;
    public bool ShowHarnessTreeError => !IsLoadingHarnessTree && HarnessTreeState == HarnessTreeLoadState.Error;
    public bool HasSelectedHarnessSubfolder => !string.IsNullOrWhiteSpace(SelectedHarnessDirectoryRelativePath);
    public string SelectedHarnessTargetLabel => string.IsNullOrWhiteSpace(SelectedHarnessDirectoryRelativePath)
        ? "하네스 루트 (/)"
        : SelectedHarnessDirectoryRelativePath;
    public string NewHarnessEntryPromptLabel => IsCreatingHarnessDirectory
        ? "새 폴더 이름 (예: skills/custom)"
        : "새 파일 이름 (예: notes.md 또는 memory/memo.md)";
    public string NewHarnessEntryConfirmText => IsCreatingHarnessDirectory ? "폴더 생성" : "파일 생성";

    public event EventHandler<string>? TicketScopeRequested;
    public event EventHandler<string>? TicketOpenProjectSelected;
    public event EventHandler<(FileTreeNode Node, FileReadResult ReadResult)>? FileOpenRequested;
    public event EventHandler<(GitFileChange Change, DiffDocument Diff)>? DiffOpenRequested;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessDocumentRequested;
    public event EventHandler<(BotModel Bot, HarnessTreeNode Node, FileReadResult ReadResult)>? BotHarnessFileNodeOpened;
    public event EventHandler? WorkflowProcessRequested;
    public event EventHandler<BotModel>? BotTerminalFocusRequested;
    public event EventHandler<TicketModel>? BotTicketSelected;
    public event EventHandler<WorktreeModel>? BotWorktreeSelected;
    public event EventHandler<(BotModel Bot, WorktreeModel Worktree)>? BotWorktreeLaunchRequested;
    public event EventHandler<string>? WorktreeResumeTerminalRequested;
    public event EventHandler<string>? WorktreeRunCancelRequested;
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

    partial void OnShowHarnessSystemFilesChanged(bool value)
    {
        if (ActiveBot is not null && IsBotTarget)
        {
            _ = LoadHarnessTreeForActiveBotAsync(ActiveBot);
        }
    }

    public void RefreshTicketsList()
    {
        Tickets.Clear();
        foreach (var ticket in _workspaceState.GetTickets())
        {
            Tickets.Add(ticket);
        }

        RefreshActiveTicketOpenProjects();
    }

    public void RefreshActiveTicketOpenProjects()
    {
        ActiveTicketOpenProjects.Clear();
        if (string.IsNullOrWhiteSpace(_activeScopeTicketId))
        {
            HasActiveTicketOpenProjects = false;
            ActiveTicketWorktreeRuns.Clear();
            HasActiveTicketWorktreeRuns = false;
            return;
        }

        foreach (var summary in _workspaceState.GetOpenProjectsForTicket(_activeScopeTicketId))
        {
            ActiveTicketOpenProjects.Add(summary);
        }

        HasActiveTicketOpenProjects = ActiveTicketOpenProjects.Count > 0;
        RefreshActiveTicketWorktreeRuns();
    }

    public void RefreshActiveTicketWorktreeRuns()
    {
        foreach (var existing in ActiveTicketWorktreeRuns)
        {
            _worktreeRunExpandedStates[existing.WorktreeId] = existing.IsExpanded;
        }

        ActiveTicketWorktreeRuns.Clear();
        if (string.IsNullOrWhiteSpace(_activeScopeTicketId))
        {
            HasActiveTicketWorktreeRuns = false;
            return;
        }

        var projects = _workspaceState.GetAllProjects()
            .ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var wt in _workspaceState.GetWorktreesForTicket(_activeScopeTicketId))
        {
            var projectName = projects.TryGetValue(wt.ProjectId, out var name) ? name : wt.ProjectId;
            var effectiveAgent = ResolveEffectiveAgentType(wt);
            var defaultExpanded = wt.HasRunActivity ||
                                  string.Equals(wt.Id, ActiveWorktreeId, StringComparison.OrdinalIgnoreCase);
            var isExpanded = _worktreeRunExpandedStates.TryGetValue(wt.Id, out var savedExpanded)
                ? savedExpanded
                : defaultExpanded;
            ActiveTicketWorktreeRuns.Add(new WorktreeRunItemViewModel(wt, projectName, effectiveAgent, isExpanded));
        }

        HasActiveTicketWorktreeRuns = ActiveTicketWorktreeRuns.Count > 0;
    }

    public async Task SetScopeAsync(string? ticketId)
    {
        _activeScopeTicketId = ticketId;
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

    public async Task LoadBotAsync(BotModel bot)
    {
        if (bot is null)
        {
            return;
        }

        CancelPendingOperations(waitTimeoutMs: 0);
        ClearWorktreeMetadata();
        TargetKind = InspectorTargetKind.Bot;
        ActiveBotId = bot.Id;
        IsEditingBotSettings = false;
        BotEditValidationError = null;
        IsCreatingHarnessEntry = false;
        NewHarnessEntryValidationError = null;
        SelectedHarnessDirectoryRelativePath = string.Empty;

        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        var latest = _workspaceState.GetBot(bot.Id) ?? bot;
        PopulateBotDetails(latest);
        await LoadHarnessTreeForActiveBotAsync(latest);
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
            _ = LoadHarnessTreeForActiveBotAsync(latestBot);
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
        SyncWorktreeRunSummary(latest);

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

    [RelayCommand]
    private void ToggleWorktreeRunExpanded()
    {
        IsWorktreeRunExpanded = !IsWorktreeRunExpanded;
    }

    [RelayCommand]
    private void ToggleTicketRunsSectionExpanded()
    {
        IsTicketRunsSectionExpanded = !IsTicketRunsSectionExpanded;
    }

    [RelayCommand]
    private void ResumeActiveWorktreeInTerminal()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId))
        {
            return;
        }

        WorktreeResumeTerminalRequested?.Invoke(this, ActiveWorktreeId);
    }

    [RelayCommand]
    private void ResumeWorktreeInTerminal(string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return;
        }

        WorktreeResumeTerminalRequested?.Invoke(this, worktreeId.Trim());
    }

    [RelayCommand]
    private void CancelWorktreeRun(string? worktreeId)
    {
        var targetId = string.IsNullOrWhiteSpace(worktreeId) ? ActiveWorktreeId : worktreeId.Trim();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        WorktreeRunCancelRequested?.Invoke(this, targetId);
    }

    [RelayCommand]
    private async Task SelectWorktreeFromRunItemAsync(WorktreeRunItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var wt = _workspaceState.GetWorktree(item.WorktreeId);
        if (wt is not null)
        {
            await LoadWorktreeAsync(wt);
        }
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
        _ = LoadHarnessTreeForActiveBotAsync(updated);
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
        _ = LoadHarnessTreeForActiveBotAsync(latest);
    }

    [RelayCommand]
    private void OpenWorkflowProcess()
    {
        WorkflowProcessRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleChiefWorkflowRule(WorkflowRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var updated = _workspaceState.UpdateWorkflowRule(
            item.Id,
            new WorkflowRuleUpdateRequest(IsEnabled: !item.IsEnabled));
        if (updated is not null)
        {
            RefreshChiefWorkflowSummary();
            StatusNotice?.Invoke(this, updated.IsEnabled
                ? $"위임 규칙 '{updated.Condition}' 활성화"
                : $"위임 규칙 '{updated.Condition}' 비활성화");
        }
    }

    [RelayCommand]
    private void MoveChiefWorkflowRuleUp(WorkflowRuleItemViewModel? item)
    {
        if (item is null || !item.CanMoveUp)
        {
            return;
        }

        if (_workspaceState.MoveWorkflowRule(item.Id, -1))
        {
            RefreshChiefWorkflowSummary();
        }
    }

    [RelayCommand]
    private void MoveChiefWorkflowRuleDown(WorkflowRuleItemViewModel? item)
    {
        if (item is null || !item.CanMoveDown)
        {
            return;
        }

        if (_workspaceState.MoveWorkflowRule(item.Id, 1))
        {
            RefreshChiefWorkflowSummary();
        }
    }

    [RelayCommand]
    private void SelectTicketOpenProject(TicketOpenProjectSummary? summary)
    {
        if (summary is null)
        {
            return;
        }

        TicketOpenProjectSelected?.Invoke(this, summary.ProjectId);
    }

    [RelayCommand]
    private void ResetHarnessTargetToRoot()
    {
        SelectedHarnessDirectoryRelativePath = string.Empty;
    }

    [RelayCommand]
    private void BeginCreateHarnessFile()
    {
        IsCreatingHarnessDirectory = false;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
        IsCreatingHarnessEntry = true;
    }

    [RelayCommand]
    private void BeginCreateHarnessDirectory()
    {
        IsCreatingHarnessDirectory = true;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
        IsCreatingHarnessEntry = true;
    }

    [RelayCommand]
    private void CancelCreateHarnessEntry()
    {
        IsCreatingHarnessEntry = false;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
    }

    [RelayCommand]
    public async Task ConfirmCreateHarnessEntryAsync()
    {
        if (ActiveBot is null)
        {
            return;
        }

        var rootPath = !string.IsNullOrWhiteSpace(ActiveBotHarnessInfo?.HarnessPath)
            ? ActiveBotHarnessInfo.HarnessPath
            : ActiveBot.HarnessPath;

        var result = IsCreatingHarnessDirectory
            ? _botHarnessService.CreateHarnessDirectory(rootPath, SelectedHarnessDirectoryRelativePath, NewHarnessEntryName)
            : _botHarnessService.CreateHarnessFile(rootPath, SelectedHarnessDirectoryRelativePath, NewHarnessEntryName);

        if (!result.Succeeded)
        {
            NewHarnessEntryValidationError = result.Message;
            return;
        }

        IsCreatingHarnessEntry = false;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
        StatusNotice?.Invoke(this, result.Message);

        PopulateBotDetails(ActiveBot);
        await LoadHarnessTreeForActiveBotAsync(ActiveBot);

        if (result.CreatedNode is { IsDirectory: false } createdFile)
        {
            await OpenHarnessFileNodeAsync(createdFile);
        }
        else if (result.CreatedNode is { IsDirectory: true } createdDir)
        {
            SelectedHarnessDirectoryRelativePath = createdDir.RelativePath;
        }
    }

    [RelayCommand]
    public async Task ScaffoldActiveBotHarnessAsync()
    {
        if (ActiveBot is null)
        {
            return;
        }

        try
        {
            _botHarnessService.ScaffoldHarness(ActiveBot);
            if (ActiveBot.IsChief)
            {
                _botHarnessService.SyncWorkflowDocument(
                    ActiveBot,
                    _workspaceState.GetWorkflowRules(),
                    _workspaceState.GetAllBots());
            }

            PopulateBotDetails(ActiveBot);
            await LoadHarnessTreeForActiveBotAsync(ActiveBot);
            StatusNotice?.Invoke(this, $"'{ActiveBot.Name}' 하네스 폴더를 초기화했습니다.");
        }
        catch (Exception ex)
        {
            BotInspectorErrorMessage = $"하네스 폴더를 초기화하지 못했습니다: {ex.Message}";
        }
    }

    public async Task HandleHarnessTreeNodeSelectedAsync(HarnessTreeNode? node)
    {
        if (node is null)
        {
            return;
        }

        if (node.IsDirectory)
        {
            SelectedHarnessDirectoryRelativePath = node.RelativePath;
            return;
        }

        var parentDir = Path.GetDirectoryName(node.RelativePath)?.Replace('\\', '/') ?? string.Empty;
        SelectedHarnessDirectoryRelativePath = parentDir;
        await OpenHarnessFileNodeAsync(node);
    }

    public async Task OpenHarnessFileNodeAsync(HarnessTreeNode? node)
    {
        if (ActiveBot is null || node is null || node.IsDirectory)
        {
            return;
        }

        try
        {
            var fileNode = new FileTreeNode
            {
                Name = node.Name,
                FullPath = node.FullPath,
                RelativePath = node.RelativePath,
                IsDirectory = false,
                IsVirtual = false,
                Extension = node.Extension,
                WorktreeId = $"harness:{ActiveBot.Id}"
            };

            var readResult = await _fileSystem.ReadFileAsync(fileNode);
            BotHarnessFileNodeOpened?.Invoke(this, (ActiveBot, node, readResult));
        }
        catch (Exception ex)
        {
            BotInspectorErrorMessage = $"하네스 파일을 열지 못했습니다: {ex.Message}";
        }
    }

    public async Task LoadHarnessTreeForActiveBotAsync(BotModel bot)
    {
        CancellationTokenSource cts = new();
        var token = cts.Token;
        CancellationTokenSource? previousHarnessCts;
        lock (_targetLoadSync)
        {
            previousHarnessCts = _harnessLoadCts;
            _harnessLoadCts = cts;
        }

        CancelSafely(previousHarnessCts);
        IsLoadingHarnessTree = true;
        HarnessTreeErrorMessage = null;

        try
        {
            var result = await _botHarnessService.LoadHarnessTreeAsync(
                bot.HarnessPath,
                ShowHarnessSystemFiles,
                token);

            if (token.IsCancellationRequested || !IsCurrentHarnessLoad(cts))
            {
                return;
            }

            HarnessTree.Clear();
            foreach (var node in result.Nodes)
            {
                HarnessTree.Add(node);
            }

            HarnessTreeState = result.State;
            HarnessTotalFileCount = result.TotalFileCount;
            HarnessTotalDirectoryCount = result.TotalDirectoryCount;
            HarnessTreeErrorMessage = result.ErrorMessage;
        }
        catch (OperationCanceledException)
        {
            // Ignore superseded or shutdown-canceled harness scans.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && IsCurrentHarnessLoad(cts))
            {
                HarnessTree.Clear();
                HarnessTreeState = HarnessTreeLoadState.Error;
                HarnessTreeErrorMessage = $"하네스 폴더를 탐색하지 못했습니다: {ex.Message}";
            }
        }
        finally
        {
            var isCurrent = false;
            lock (_targetLoadSync)
            {
                if (ReferenceEquals(_harnessLoadCts, cts))
                {
                    _harnessLoadCts = null;
                    isCurrent = true;
                }
            }

            if (isCurrent && !token.IsCancellationRequested)
            {
                IsLoadingHarnessTree = false;
            }

            cts.Dispose();
        }
    }

    private bool IsCurrentHarnessLoad(CancellationTokenSource cts)
    {
        lock (_targetLoadSync)
        {
            return ReferenceEquals(_harnessLoadCts, cts);
        }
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
            var readResult = await _fileSystem.ReadFileAsync(node);
            FileOpenRequested?.Invoke(this, (node, readResult));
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
        CancellationTokenSource? harnessCtsToCancel;
        Task[] tasksToWait = [];

        lock (_targetLoadSync)
        {
            ctsToCancel = _targetLoadCts;
            _targetLoadCts = null;
            harnessCtsToCancel = _harnessLoadCts;
            _harnessLoadCts = null;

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
        CancelSafely(harnessCtsToCancel);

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
            IsLoadingHarnessTree = false;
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
        SyncWorktreeRunSummary(worktree);
    }

    private void ClearWorktreeMetadata()
    {
        IsWorktreeTarget = false;
        ActiveWorktreeId = null;
        ActiveWorktreeAssignedBotName = string.Empty;
        ActiveWorktreePurpose = string.Empty;
        WorktreePurposeDraft = string.Empty;
        IsEditingWorktreePurpose = false;
        ActiveWorktreeRunStatus = WorktreeRunStatus.Idle;
        ActiveWorktreeRunAgentBadge = string.Empty;
        ActiveWorktreeRunSessionId = null;
        ActiveWorktreeRunSummary = string.Empty;
        ActiveWorktreeRunTimeText = string.Empty;
        ActiveWorktreeResumeCommandPreview = "claude --continue";
    }

    private void SyncWorktreeRunSummary(WorktreeModel worktree)
    {
        var bot = !string.IsNullOrWhiteSpace(worktree.AssignedBotId)
            ? _workspaceState.GetBot(worktree.AssignedBotId)
            : null;
        var effectiveAgent = ResolveEffectiveAgentType(worktree, bot);

        ActiveWorktreeAssignedBotName = bot?.Name ?? string.Empty;
        ActiveWorktreeRunStatus = worktree.RunStatus;
        ActiveWorktreeRunAgentBadge = worktree.RunAgentType.HasValue
            ? worktree.RunAgentBadge
            : AgentTypeMetadata.ToBadgeText(effectiveAgent);
        ActiveWorktreeRunSessionId = worktree.RunSessionId;
        ActiveWorktreeRunSummary = worktree.RunSummary;
        ActiveWorktreeRunTimeText = WorktreeRunItemViewModel.FormatRunTimeText(worktree.RunStartedAt, worktree.RunCompletedAt);
        ActiveWorktreeResumeCommandPreview = AgentTypeMetadata.GetResumeLaunchCommand(effectiveAgent, worktree.RunSessionId)
            ?? "PowerShell";
    }

    private AgentType ResolveEffectiveAgentType(WorktreeModel worktree, BotModel? bot = null)
    {
        if (worktree.RunAgentType.HasValue)
        {
            return worktree.RunAgentType.Value;
        }

        bot ??= !string.IsNullOrWhiteSpace(worktree.AssignedBotId)
            ? _workspaceState.GetBot(worktree.AssignedBotId)
            : null;

        return bot?.AgentType ?? AgentType.Claude;
    }

    private void PopulateBotDetails(BotModel bot)
    {
        ActiveBotId = bot.Id;
        ActiveBot = bot;
        BotInspectorErrorMessage = null;
        SyncAvailableBotRolePresets(bot.IsChief);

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

        RefreshChiefWorkflowSummary();
    }

    private void RefreshChiefWorkflowSummary()
    {
        ChiefWorkflowRules.Clear();
        if (ActiveBot is null || !ActiveBot.IsChief)
        {
            ChiefActiveWorkflowRuleCount = 0;
            ChiefTotalWorkflowRuleCount = 0;
            HasNoChiefWorkflowRules = false;
            return;
        }

        var allBots = _workspaceState.GetAllBots();
        var botLookup = allBots.ToDictionary(b => b.Id, b => b, StringComparer.OrdinalIgnoreCase);
        var rules = _workspaceState.GetWorkflowRules();

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var steps = new List<WorkflowStepDisplayModel>(rule.Steps.Count);
            for (var s = 0; s < rule.Steps.Count; s++)
            {
                var step = rule.Steps[s];
                if (botLookup.TryGetValue(step.BotId, out var matched))
                {
                    steps.Add(new WorkflowStepDisplayModel(
                        s + 1,
                        matched.Id,
                        matched.Name,
                        matched.AgentBadge,
                        step.ActionNote,
                        matched.Status,
                        IsKnownBot: true));
                }
                else
                {
                    steps.Add(new WorkflowStepDisplayModel(
                        s + 1,
                        step.BotId,
                        step.BotId,
                        "unknown",
                        step.ActionNote,
                        BotStatus.Offline,
                        IsKnownBot: false));
                }
            }

            ChiefWorkflowRules.Add(new WorkflowRuleItemViewModel(
                rule,
                steps,
                ActiveBot.Name,
                canMoveUp: i > 0,
                canMoveDown: i < rules.Count - 1));
        }

        ChiefTotalWorkflowRuleCount = ChiefWorkflowRules.Count;
        ChiefActiveWorkflowRuleCount = ChiefWorkflowRules.Count(r => r.IsEnabled);
        HasNoChiefWorkflowRules = ChiefWorkflowRules.Count == 0;
    }

    private void SyncAvailableBotRolePresets(bool isChief)
    {
        var desired = isChief ? ChiefBotRolePresets : SpecialistBotRolePresets;
        if (AvailableBotRolePresets.SequenceEqual(desired))
        {
            return;
        }

        AvailableBotRolePresets.Clear();
        foreach (var preset in desired)
        {
            AvailableBotRolePresets.Add(preset);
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
        ChiefWorkflowRules.Clear();
        HarnessTree.Clear();
        HarnessTreeState = HarnessTreeLoadState.NotConfigured;
        HarnessTreeErrorMessage = null;
        HarnessTotalFileCount = 0;
        HarnessTotalDirectoryCount = 0;
        SelectedHarnessDirectoryRelativePath = string.Empty;
        IsCreatingHarnessEntry = false;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
        ChiefActiveWorkflowRuleCount = 0;
        ChiefTotalWorkflowRuleCount = 0;
        HasNoChiefWorkflowRules = false;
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
