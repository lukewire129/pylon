using System.Collections.ObjectModel;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Inspector;

public enum AllScopeInspectorTab
{
    WorkStatus,
    FilesAndGit
}

public enum FilesGitInspectorTab
{
    Changes,
    Files
}

public enum InspectorTargetKind
{
    None,
    Project,
    Worktree,
    Bot
}

public sealed record CrossRepoGitChangeItem(
    string ProjectName,
    string WorktreeName,
    string WorktreePath,
    GitFileChange Change);

public sealed record WorktreeVerifyResultItem(
    string WorktreeId,
    string ProjectName,
    string WorktreeName,
    string Command,
    bool Passed,
    double ElapsedSeconds,
    string Output);

public sealed partial class WorktreeRunItemViewModel : ObservableObject
{
    public string WorktreeId { get; }
    public string ProjectName { get; }
    public string WorktreeName { get; }
    public string BranchName { get; }
    public WorktreeRunStatus RunStatus { get; }
    public string RunStatusText { get; }
    public string AgentBadge { get; }
    public string? RunSessionId { get; }
    public string SummaryText { get; }
    public string TimeText { get; }
    public bool IsRunActive => RunStatus is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting;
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
    private string? _activeScopeWorkId;
    private bool _activeTargetIsRealPath;

    public ObservableCollection<WorkModel> Works { get; } = [];
    public ObservableCollection<WorkOpenProjectSummary> ActiveWorkOpenProjects { get; } = [];
    public ObservableCollection<WorktreeRunItemViewModel> ActiveWorkWorktreeRuns { get; } = [];
    public ObservableCollection<WorkActivityEntry> ActiveWorkActivities { get; } = [];
    public ObservableCollection<CrossRepoGitChangeItem> UnifiedWorkChanges { get; } = [];
    public ObservableCollection<WorktreeVerifyResultItem> ActiveWorkVerifyResults { get; } = [];
    public ObservableCollection<GitFileChange> ChangedFiles { get; } = [];
    public ObservableCollection<GitFileChange> StagedFiles { get; } = [];
    public ObservableCollection<GitFileChange> UnstagedFiles { get; } = [];
    public ObservableCollection<FileTreeNode> FileTree { get; } = [];
    public ObservableCollection<HarnessTreeNode> HarnessTree { get; } = [];
    public ObservableCollection<WorkModel> ActiveBotWorks { get; } = [];
    public ObservableCollection<WorktreeModel> ActiveBotWorktrees { get; } = [];
    private readonly Dictionary<string, bool> _worktreeRunExpandedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _expandedFileTreePathsByTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset LoadedAt, IReadOnlyList<GitFileChange> Changes, IReadOnlyList<FileTreeNode> Tree, GitRemoteHostKind RemoteHost)> _directorySnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DirectoryCacheTtl = TimeSpan.FromSeconds(15);
    private const int MaxDirectorySnapshotCacheEntries = 24;
    private const int MaxExpandedFileTreeTargets = 64;
    private const int MaxLazyRefreshDirectoriesPerLoad = 64;
    private static readonly HashSet<string> EmptyExpandedPathSet = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeFileTreeKey;

    private void PruneDirectorySnapshotCache(DateTimeOffset now)
    {
        List<string>? expiredKeys = null;
        foreach (var pair in _directorySnapshotCache)
        {
            if ((now - pair.Value.LoadedAt) > DirectoryCacheTtl)
            {
                expiredKeys ??= new List<string>();
                expiredKeys.Add(pair.Key);
            }
        }

        if (expiredKeys is not null)
        {
            foreach (var key in expiredKeys)
            {
                _directorySnapshotCache.Remove(key);
            }
        }

        if (_directorySnapshotCache.Count <= MaxDirectorySnapshotCacheEntries)
        {
            return;
        }

        var overflow = _directorySnapshotCache.Count - MaxDirectorySnapshotCacheEntries;
        var oldestKeys = _directorySnapshotCache
            .OrderBy(pair => pair.Value.LoadedAt)
            .Take(overflow)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in oldestKeys)
        {
            _directorySnapshotCache.Remove(key);
        }
    }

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
    [NotifyPropertyChangedFor(nameof(ShowAllScopeWorkStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    [NotifyPropertyChangedFor(nameof(ShowTabSwitcher))]
    [NotifyPropertyChangedFor(nameof(ShowWorkStatusSegment))]
    [NotifyPropertyChangedFor(nameof(IsFilesTabSelected))]
    private bool _isAllScope = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeWorkStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    [NotifyPropertyChangedFor(nameof(IsWorkStatusTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsFilesTabSelected))]
    private AllScopeInspectorTab _allScopeTab = AllScopeInspectorTab.WorkStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBotTarget))]
    [NotifyPropertyChangedFor(nameof(IsProjectTarget))]
    [NotifyPropertyChangedFor(nameof(ShowBotInspector))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(ShowDailyMemoryCleanupStatus))]
    [NotifyPropertyChangedFor(nameof(ShowPendingCleanupNotes))]
    [NotifyPropertyChangedFor(nameof(AllScopeDetailTabLabel))]
    private InspectorTargetKind _targetKind = InspectorTargetKind.None;

    [ObservableProperty]
    private string _activeTargetName = "선택된 워크트리 없음";

    [ObservableProperty]
    private string _activeTargetBranch = string.Empty;

    [ObservableProperty]
    private string _activeTargetPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDailyMemoryCleanupStatus))]
    private string _dailyMemoryCleanupStatusText = string.Empty;

    public ObservableCollection<CleanupNoteItem> PendingCleanupNotes { get; } = [];

    public bool ShowDailyMemoryCleanupStatus =>
        IsProjectTarget && !string.IsNullOrWhiteSpace(DailyMemoryCleanupStatusText);

    public bool ShowPendingCleanupNotes =>
        IsProjectTarget && PendingCleanupNotes.Count > 0;

    public string PendingCleanupNotesHeader =>
        $"확인할 기억 메모 {PendingCleanupNotes.Count}건";

    public bool HasMultiplePendingCleanupNotes => PendingCleanupNotes.Count > 1;

    public bool IsActiveTargetRealPath => _activeTargetIsRealPath;

    private GitRemoteHostKind _lastRemoteHostKind = GitRemoteHostKind.None;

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
    private string _activeWorktreeResumeCommandPreview = "claude";

    [ObservableProperty]
    private bool _hasActiveWorkWorktreeRuns;

    [ObservableProperty]
    private bool _hasActiveWorkActivities;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChangesTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsFilesTreeTabSelected))]
    private FilesGitInspectorTab _filesGitTab = FilesGitInspectorTab.Files;

    public bool IsChangesTabSelected => FilesGitTab == FilesGitInspectorTab.Changes;
    public bool IsFilesTreeTabSelected => FilesGitTab == FilesGitInspectorTab.Files;

    /// <summary>The commit history card of the selected workspace: (folder, label).</summary>
    public event EventHandler<(string Path, string Label)>? HistoryOpenRequested;

    [RelayCommand]
    private void OpenHistory()
    {
        if (!string.IsNullOrWhiteSpace(ActiveTargetPath) && _activeTargetIsRealPath)
        {
            HistoryOpenRequested?.Invoke(this, (ActiveTargetPath, ActiveTargetName));
        }
    }

    [RelayCommand]
    private void SelectChangesTab()
    {
        FilesGitTab = FilesGitInspectorTab.Changes;
    }

    [RelayCommand]
    private void SelectFilesTreeTab()
    {
        FilesGitTab = FilesGitInspectorTab.Files;
    }

    [ObservableProperty]
    private bool _hasUnifiedWorkChanges;

    [ObservableProperty]
    private string _unifiedWorkChangesSummary = "변경된 파일 없음";

    [ObservableProperty]
    private bool _isLoadingUnifiedChanges;

    [ObservableProperty]
    private bool _hasActiveWorkVerifyResults;

    [ObservableProperty]
    private bool _isVerifyingWorkAll;

    [ObservableProperty]
    private string _commitMessageDraft = string.Empty;

    [ObservableProperty]
    private bool _isSourceControlBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteDifference))]
    [NotifyPropertyChangedFor(nameof(IsBehindRemote))]
    [NotifyPropertyChangedFor(nameof(HasRemoteAhead))]
    [NotifyPropertyChangedFor(nameof(RemoteSyncBadgeText))]
    [NotifyPropertyChangedFor(nameof(RemoteAheadBadgeText))]
    [NotifyPropertyChangedFor(nameof(PullButtonLabel))]
    private int _remoteAheadCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteDifference))]
    [NotifyPropertyChangedFor(nameof(IsBehindRemote))]
    [NotifyPropertyChangedFor(nameof(HasRemoteAhead))]
    [NotifyPropertyChangedFor(nameof(RemoteSyncBadgeText))]
    [NotifyPropertyChangedFor(nameof(RemoteBehindBadgeText))]
    [NotifyPropertyChangedFor(nameof(PullButtonLabel))]
    private int _remoteBehindCount;

    public bool HasRemoteDifference => RemoteAheadCount > 0 || RemoteBehindCount > 0;
    public bool IsBehindRemote => RemoteBehindCount > 0;
    public bool HasRemoteAhead => RemoteAheadCount > 0;
    public string RemoteBehindBadgeText => RemoteBehindCount > 0 ? $"↓{RemoteBehindCount}" : string.Empty;
    public string RemoteAheadBadgeText => RemoteAheadCount > 0 ? $"↑{RemoteAheadCount}" : string.Empty;
    public string RemoteSyncBadgeText => new GitRemoteSyncStatus(RemoteAheadCount, RemoteBehindCount, HasRemoteDifference).CompactBadgeText;
    public string PullButtonLabel => RemoteBehindCount > 0 ? $"풀 (↓{RemoteBehindCount})" : "풀";

    [ObservableProperty]
    private string? _sourceControlMessage;

    [ObservableProperty]
    private bool _showPostMergeCleanupBanner;

    [ObservableProperty]
    private string _postMergeCleanupSummary = string.Empty;

    private string? _postMergeCleanupWorktreeId;

    [ObservableProperty]
    private bool _hasPullRequestAction;

    [ObservableProperty]
    private string _pullRequestActionLabel = "PR 만들기";

    [ObservableProperty]
    private bool _isActiveWorkApprovalPending;

    [ObservableProperty]
    private bool _isActiveWorkCompleted;

    [ObservableProperty]
    private AgentType _selectedWorktreeRunAgentType = AgentType.Claude;

    [ObservableProperty]
    private string _worktreeRunPromptDraft = string.Empty;

    [ObservableProperty]
    private string _activeProjectVerifyCommand = string.Empty;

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
    private bool _hasActiveWorkOpenProjects;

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
    private bool _hasActiveBotWorks;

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

    public bool HasStagedFiles => StagedFiles.Count > 0;
    public bool HasUnstagedFiles => UnstagedFiles.Count > 0;
    public string StagedFilesHeader => $"스테이징됨 ({StagedFiles.Count})";
    public string UnstagedFilesHeader => $"변경 사항 ({UnstagedFiles.Count})";
    public string CommitButtonToolTip => HasStagedFiles
        ? "스테이징된 변경 파일만 커밋합니다"
        : "모든 변경 파일을 스테이징하고 커밋합니다";

    private void ApplyChangedFiles(IEnumerable<GitFileChange> items)
    {
        ChangedFiles.Clear();
        StagedFiles.Clear();
        UnstagedFiles.Clear();

        foreach (var item in items)
        {
            ChangedFiles.Add(item);
            if (item.IsStaged)
            {
                StagedFiles.Add(item);
            }
            else
            {
                UnstagedFiles.Add(item);
            }
        }

        HasNoChanges = ChangedFiles.Count == 0;
        OnPropertyChanged(nameof(HasStagedFiles));
        OnPropertyChanged(nameof(HasUnstagedFiles));
        OnPropertyChanged(nameof(StagedFilesHeader));
        OnPropertyChanged(nameof(UnstagedFilesHeader));
        OnPropertyChanged(nameof(CommitButtonToolTip));
    }

    [ObservableProperty]
    private bool _hasNoFiles;

    public bool IsBotTarget => TargetKind == InspectorTargetKind.Bot;
    public bool IsProjectTarget => TargetKind == InspectorTargetKind.Project;
    public bool ShowTabSwitcher => IsAllScope;
    public bool ShowWorkStatusSegment => IsAllScope;
    public bool ShowAllScopeWorkStatus => IsAllScope && AllScopeTab == AllScopeInspectorTab.WorkStatus;
    public bool ShowBotInspector => IsBotTarget && (!IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit);
    public bool ShowFilesAndGit => !IsBotTarget && (!IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit);
    public string AllScopeDetailTabLabel => IsBotTarget ? "봇 설정" : "파일 · Git";
    public bool IsWorkStatusTabSelected => AllScopeTab == AllScopeInspectorTab.WorkStatus;
    public bool IsFilesTabSelected => (!IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit);
    public bool ShowWorktreePurposeCard => IsWorktreeTarget;
    public bool ShowWorktreeRunCard => IsWorktreeTarget;
    public bool HasWorktreePurpose => !string.IsNullOrWhiteSpace(ActiveWorktreePurpose);
    public bool ShowWorktreePurposeBody => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && HasWorktreePurpose;
    public bool ShowWorktreePurposeEmptyHint => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && !HasWorktreePurpose;
    public string ActiveWorktreeRunStatusText => WorktreeRunStatusMetadata.ToDisplayText(ActiveWorktreeRunStatus);
    public bool IsActiveWorktreeRunActive => ActiveWorktreeRunStatus is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting;
    public bool HasActiveWorktreeRunAgentBadge => !string.IsNullOrWhiteSpace(ActiveWorktreeRunAgentBadge);
    public bool HasActiveWorktreeRunSessionId => !string.IsNullOrWhiteSpace(ActiveWorktreeRunSessionId);
    public bool HasActiveWorktreeRunSummary => !string.IsNullOrWhiteSpace(ActiveWorktreeRunSummary);
    public bool HasActiveWorktreeRunTimeText => !string.IsNullOrWhiteSpace(ActiveWorktreeRunTimeText);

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

    public event EventHandler<string>? WorkScopeRequested;
    public event EventHandler<string>? WorkOpenProjectSelected;
    public event EventHandler<(FileTreeNode Node, FileReadResult ReadResult)>? FileOpenRequested;
    public event EventHandler<(GitFileChange Change, DiffDocument Diff)>? DiffOpenRequested;
    public event EventHandler<(BotModel Bot, string FileName)>? BotHarnessDocumentRequested;
    public event EventHandler<(BotModel Bot, HarnessTreeNode Node, FileReadResult ReadResult)>? BotHarnessFileNodeOpened;
    public event EventHandler<BotModel>? BotTerminalFocusRequested;
    public event EventHandler<WorkModel>? BotWorkSelected;
    public event EventHandler<WorktreeModel>? BotWorktreeSelected;
    public event EventHandler<(BotModel Bot, WorktreeModel Worktree)>? BotWorktreeLaunchRequested;
    public event EventHandler<string>? WorktreeCleanupRequested;
    public event EventHandler<(string Path, string Label)>? PowerShellOpenRequested;
    public event EventHandler<(string FolderPath, IReadOnlyList<CleanupNoteItem> Notes)>? CleanupNoteReplyRequested;
    public event EventHandler<string>? CleanupNotesChanged;
    public event EventHandler<string>? StatusNotice;

    /// <summary>Yes/No confirmation (title, message) before executing an executable file such as .exe.</summary>
    public Func<string, string, bool>? ConfirmExecutableLaunch { get; set; }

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

    public void RefreshWorksList()
    {
        Works.Clear();
        foreach (var work in _workspaceState.GetWorks())
        {
            if (work.Status == WorkStatus.Completed &&
                _workspaceState.GetWorktreesForWork(work.Id).Count == 0)
            {
                continue;
            }

            Works.Add(work);
        }

        RefreshActiveWorkOpenProjects();
    }

    public void RefreshActiveWorkOpenProjects()
    {
        ActiveWorkOpenProjects.Clear();
        if (string.IsNullOrWhiteSpace(_activeScopeWorkId))
        {
            HasActiveWorkOpenProjects = false;
            ActiveWorkWorktreeRuns.Clear();
            HasActiveWorkWorktreeRuns = false;
            return;
        }

        foreach (var summary in _workspaceState.GetOpenProjectsForWork(_activeScopeWorkId))
        {
            ActiveWorkOpenProjects.Add(summary);
        }

        HasActiveWorkOpenProjects = ActiveWorkOpenProjects.Count > 0;
        RefreshActiveWorkWorktreeRuns();
    }

    public void RefreshActiveWorkWorktreeRuns()
    {
        foreach (var existing in ActiveWorkWorktreeRuns)
        {
            _worktreeRunExpandedStates[existing.WorktreeId] = existing.IsExpanded;
        }

        ActiveWorkWorktreeRuns.Clear();
        ActiveWorkActivities.Clear();
        if (string.IsNullOrWhiteSpace(_activeScopeWorkId))
        {
            HasActiveWorkWorktreeRuns = false;
            HasActiveWorkActivities = false;
            IsActiveWorkApprovalPending = false;
            IsActiveWorkCompleted = false;
            return;
        }

        var activeWork = _workspaceState.GetWork(_activeScopeWorkId);
        IsActiveWorkApprovalPending = activeWork?.IsApprovalPending == true;
        IsActiveWorkCompleted = activeWork?.Status == WorkStatus.Completed;
        if (activeWork is not null)
        {
            foreach (var entry in activeWork.SafeActivityLog.OrderByDescending(e => e.CreatedAt).Take(25))
            {
                ActiveWorkActivities.Add(entry);
            }
        }

        HasActiveWorkActivities = ActiveWorkActivities.Count > 0;

        var projects = _workspaceState.GetAllProjects()
            .ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var wt in _workspaceState.GetWorktreesForWork(_activeScopeWorkId))
        {
            var projectName = projects.TryGetValue(wt.ProjectId, out var name) ? name : wt.ProjectId;
            var effectiveAgent = ResolveEffectiveAgentType(wt);
            var defaultExpanded = wt.HasRunActivity ||
                                  string.Equals(wt.Id, ActiveWorktreeId, StringComparison.OrdinalIgnoreCase);
            var isExpanded = _worktreeRunExpandedStates.TryGetValue(wt.Id, out var savedExpanded)
                ? savedExpanded
                : defaultExpanded;
            ActiveWorkWorktreeRuns.Add(new WorktreeRunItemViewModel(wt, projectName, effectiveAgent, isExpanded));
        }

        HasActiveWorkWorktreeRuns = ActiveWorkWorktreeRuns.Count > 0;
    }

    public async Task SetScopeAsync(string? workId)
    {
        _activeScopeWorkId = workId;
        RefreshWorksList();
        IsAllScope = string.IsNullOrWhiteSpace(workId);

        if (IsAllScope)
        {
            if (IsBotTarget)
            {
                ClearBotMetadata();
                TargetKind = InspectorTargetKind.None;
            }

            UnifiedWorkChanges.Clear();
            HasUnifiedWorkChanges = false;
            UnifiedWorkChangesSummary = "변경된 파일 없음";
            ActiveWorkVerifyResults.Clear();
            HasActiveWorkVerifyResults = false;

            AllScopeTab = AllScopeInspectorTab.WorkStatus;
            return;
        }

        ActiveWorkVerifyResults.Clear();
        HasActiveWorkVerifyResults = false;

        var unifiedTask = LoadUnifiedWorkChangesAsync(workId);
        var firstWorktree = _workspaceState.GetWorktreesForWork(workId!).FirstOrDefault();
        if (firstWorktree is not null)
        {
            await Task.WhenAll(LoadWorktreeAsync(firstWorktree), unifiedTask);
            return;
        }

        await unifiedTask;
        ClearTarget("연결된 워크트리가 없습니다.");
    }

    public async Task LoadUnifiedWorkChangesAsync(string? workId)
    {
        UnifiedWorkChanges.Clear();
        if (string.IsNullOrWhiteSpace(workId))
        {
            HasUnifiedWorkChanges = false;
            UnifiedWorkChangesSummary = "변경된 파일 없음";
            return;
        }

        IsLoadingUnifiedChanges = true;
        try
        {
            var worktrees = _workspaceState.GetWorktreesForWork(workId);
            var projectsById = _workspaceState.GetAllProjects()
                .ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);

            var tasks = worktrees.Select(async wt =>
            {
                var projName = projectsById.TryGetValue(wt.ProjectId, out var name) ? name : wt.ProjectId;
                var changes = wt.IsRealPath
                    ? await Task.Run(() => _gitService.GetChangedFilesAsync(wt.Id, wt.Path, wt.IsRealPath))
                    : await _gitService.GetChangedFilesAsync(wt.Id, wt.Path, wt.IsRealPath);
                return changes.Select(c => new CrossRepoGitChangeItem(projName, wt.Name, wt.Path, c)).ToList();
            }).ToList();

            var results = await Task.WhenAll(tasks);
            var allItems = results.SelectMany(x => x).ToList();

            // Also watch external referenced Git repos (e.g., ..\dx.modules) — show ONLY if modified!
            var knownPaths = worktrees
                .Where(w => w.IsRealPath && !string.IsNullOrWhiteSpace(w.Path))
                .Select(w => Path.GetFullPath(w.Path).TrimEnd('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var externalRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var wt in worktrees.Where(w => w.IsRealPath))
            {
                foreach (var extRoot in _gitService.DiscoverExternalReferencedGitRepos(wt.Path))
                {
                    if (!knownPaths.Contains(extRoot))
                    {
                        externalRoots.Add(extRoot);
                    }
                }
            }

            foreach (var extRoot in externalRoots)
            {
                var extChanges = await Task.Run(() => _gitService.GetChangedFilesAsync($"ext:{extRoot}", extRoot, isRealPath: true));
                if (extChanges.Count > 0)
                {
                    var extName = $"외부 · {Path.GetFileName(extRoot)}";
                    foreach (var c in extChanges)
                    {
                        allItems.Add(new CrossRepoGitChangeItem(extName, Path.GetFileName(extRoot), extRoot, c));
                    }
                }
            }

            foreach (var item in allItems)
            {
                UnifiedWorkChanges.Add(item);
            }

            HasUnifiedWorkChanges = UnifiedWorkChanges.Count > 0;
            var projCount = allItems.Select(i => i.ProjectName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            UnifiedWorkChangesSummary = allItems.Count == 0
                ? "변경된 파일 없음"
                : $"{projCount}개 작업공간 · 변경 {allItems.Count}개";
        }
        catch
        {
            HasUnifiedWorkChanges = UnifiedWorkChanges.Count > 0;
        }
        finally
        {
            IsLoadingUnifiedChanges = false;
        }
    }

    [RelayCommand]
    public async Task OpenUnifiedChangeAsync(CrossRepoGitChangeItem? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            var diffPair = await _gitService.GetFileDiffContentsAsync(item.Change, item.WorktreePath);
            var doc = _diffService.BuildDiff(
                $"[{item.ProjectName}] {item.Change.RelativePath}",
                diffPair.OldContent,
                diffPair.NewContent,
                diffPair.StatusLabel);
            DiffOpenRequested?.Invoke(this, (item.Change, doc));
        }
        catch (Exception ex)
        {
            ErrorMessage = $"통합 Git Diff를 열지 못했습니다: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RefreshUnifiedWorkChanges()
    {
        _ = LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
        _ = RefreshCurrentTargetAsync();
        if (!string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            _ = RefreshRemoteSyncStatusAsync(ActiveTargetPath, fetchFirst: true);
        }
    }

    [RelayCommand]
    public async Task CommitActiveTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(CommitMessageDraft))
        {
            SourceControlMessage = "커밋 메시지를 입력해 주세요.";
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var result = HasStagedFiles
                ? await _gitService.CommitStagedAsync(ActiveTargetPath, CommitMessageDraft)
                : await _gitService.CommitAllAsync(ActiveTargetPath, CommitMessageDraft);
            SourceControlMessage = result.Message;
            StatusNotice?.Invoke(this, result.Message);
            if (result.Succeeded)
            {
                CommitMessageDraft = string.Empty;
                _directorySnapshotCache.Clear();
                await RefreshCurrentTargetAsync();
                await LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    [RelayCommand]
    public async Task StageFileAsync(GitFileChange? change)
    {
        if (change is null || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.StageFileAsync(ActiveTargetPath, change.RelativePath));
    }

    [RelayCommand]
    public async Task UnstageFileAsync(GitFileChange? change)
    {
        if (change is null || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.UnstageFileAsync(ActiveTargetPath, change.RelativePath));
    }

    [RelayCommand]
    public async Task StageAllAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.StageAllAsync(ActiveTargetPath));
    }

    [RelayCommand]
    public async Task UnstageAllAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.UnstageAllAsync(ActiveTargetPath));
    }

    [RelayCommand]
    public async Task StageUnifiedChangeAsync(CrossRepoGitChangeItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.WorktreePath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.StageFileAsync(item.WorktreePath, item.Change.RelativePath));
    }

    [RelayCommand]
    public async Task UnstageUnifiedChangeAsync(CrossRepoGitChangeItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.WorktreePath))
        {
            return;
        }

        await RunStagingOperationAsync(
            () => _gitService.UnstageFileAsync(item.WorktreePath, item.Change.RelativePath));
    }

    private async Task RunStagingOperationAsync(Func<Task<GitOperationResult>> action)
    {
        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var result = await action();
            SourceControlMessage = result.Message;
            StatusNotice?.Invoke(this, result.Message);
            if (result.Succeeded)
            {
                _directorySnapshotCache.Clear();
                await RefreshCurrentTargetAsync();
                await LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    [RelayCommand]
    public async Task PushActiveTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var extWarning = await BuildExternalRepoWarningAsync(ActiveTargetPath);
            var result = await _gitService.PushBranchAsync(ActiveTargetPath, ActiveTargetBranch);
            SourceControlMessage = string.IsNullOrWhiteSpace(extWarning)
                ? result.Message
                : $"{result.Message}\r\n{extWarning}";
            StatusNotice?.Invoke(this, SourceControlMessage);
            if (result.Succeeded)
            {
                await RefreshRemoteSyncStatusAsync(ActiveTargetPath, fetchFirst: false);
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    public async Task PullActiveTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var result = await _gitService.PullBranchAsync(ActiveTargetPath);
            SourceControlMessage = result.Message;
            StatusNotice?.Invoke(this, result.Message);
            if (result.Succeeded)
            {
                await RefreshCurrentTargetAsync();
                await RefreshRemoteSyncStatusAsync(ActiveTargetPath, fetchFirst: false);
                await LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
            }
            else
            {
                await RefreshRemoteSyncStatusAsync(ActiveTargetPath, fetchFirst: false);
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    public async Task FetchActiveTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var sync = await RefreshRemoteSyncStatusAsync(ActiveTargetPath, fetchFirst: true);
            SourceControlMessage = !sync.HasUpstream
                ? "원격 추적 브랜치(upstream)가 설정되어 있지 않습니다."
                : (sync.HasDifference
                    ? $"원격 동기화 차이 감지: {sync.CompactBadgeText}"
                    : "원격 저장소와 최신 상태입니다.");
            StatusNotice?.Invoke(this, SourceControlMessage);
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    private async Task<GitRemoteSyncStatus> RefreshRemoteSyncStatusAsync(string? path, bool fetchFirst)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            RemoteAheadCount = 0;
            RemoteBehindCount = 0;
            return GitRemoteSyncStatus.None;
        }

        var sync = await Task.Run(() => _gitService.GetRemoteSyncStatusAsync(path, fetchFirst));
        RemoteAheadCount = sync.AheadCount;
        RemoteBehindCount = sync.BehindCount;
        if (IsProjectTarget && !string.IsNullOrWhiteSpace(_activeTargetId))
        {
            _workspaceState.UpdateProjectRemoteSync(_activeTargetId, sync.AheadCount, sync.BehindCount);
        }

        return sync;
    }

    [RelayCommand]
    public async Task MergeActiveWorktreeIntoBaseAsync()
    {
        if (!IsWorktreeTarget || string.IsNullOrWhiteSpace(ActiveWorktreeId))
        {
            SourceControlMessage = "워크트리를 선택한 상태에서 머지할 수 있습니다.";
            return;
        }

        var wt = _workspaceState.GetWorktree(ActiveWorktreeId);
        var project = wt is not null ? _workspaceState.GetProject(wt.ProjectId) : null;
        if (wt is null || project is null || string.IsNullOrWhiteSpace(project.RootPath))
        {
            SourceControlMessage = "원본 작업공간 경로를 찾을 수 없습니다.";
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            var extWarning = await BuildExternalRepoWarningAsync(wt.Path);
            var result = await _gitService.MergeBranchIntoBaseAsync(project.RootPath, wt.BranchName);
            SourceControlMessage = string.IsNullOrWhiteSpace(extWarning)
                ? result.Message
                : $"{result.Message}\r\n{extWarning}";
            StatusNotice?.Invoke(this, SourceControlMessage);

            if (result.Succeeded)
            {
                _postMergeCleanupWorktreeId = wt.Id;
                PostMergeCleanupSummary = $"'{wt.BranchName}' 병합 완료. 워크트리와 로컬 브랜치를 정리할까요?";
                ShowPostMergeCleanupBanner = true;
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    [RelayCommand]
    private void CleanupMergedWorktree()
    {
        if (string.IsNullOrWhiteSpace(_postMergeCleanupWorktreeId))
        {
            ClearPostMergeCleanupBanner();
            return;
        }

        var wtId = _postMergeCleanupWorktreeId;
        ClearPostMergeCleanupBanner();
        WorktreeCleanupRequested?.Invoke(this, wtId);
    }

    [RelayCommand]
    private void DismissPostMergeCleanup()
    {
        ClearPostMergeCleanupBanner();
    }

    public void ClearPostMergeCleanupBanner()
    {
        _postMergeCleanupWorktreeId = null;
        PostMergeCleanupSummary = string.Empty;
        ShowPostMergeCleanupBanner = false;
    }

    [RelayCommand]
    public async Task OpenPullRequestForActiveTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        IsSourceControlBusy = true;
        SourceControlMessage = null;
        try
        {
            string? targetBranch = null;
            if (IsWorktreeTarget && !string.IsNullOrWhiteSpace(ActiveWorktreeId))
            {
                var wt = _workspaceState.GetWorktree(ActiveWorktreeId);
                var project = wt is not null ? _workspaceState.GetProject(wt.ProjectId) : null;
                targetBranch = project?.DefaultBranch;
            }

            var url = await _gitService.GetPullRequestCreateUrlAsync(ActiveTargetPath, ActiveTargetBranch, targetBranch);
            if (string.IsNullOrWhiteSpace(url))
            {
                SourceControlMessage = "origin 원격 저장소 URL을 찾지 못했습니다.";
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
                var extWarning = await BuildExternalRepoWarningAsync(ActiveTargetPath);
                SourceControlMessage = string.IsNullOrWhiteSpace(extWarning)
                    ? "PR/MR 생성 페이지를 브라우저로 열었습니다."
                    : $"PR/MR 생성 페이지를 브라우저로 열었습니다.\r\n{extWarning}";
                StatusNotice?.Invoke(this, $"PR/MR 열기: {url}");
            }
            catch (Exception ex)
            {
                SourceControlMessage = $"브라우저를 열지 못했습니다: {ex.Message}";
            }
        }
        finally
        {
            IsSourceControlBusy = false;
        }
    }

    private async Task<string?> BuildExternalRepoWarningAsync(string targetPath)
    {
        if (!_activeTargetIsRealPath || string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
        {
            return null;
        }

        var externalRoots = _gitService.DiscoverExternalReferencedGitRepos(targetPath);
        if (externalRoots.Count == 0)
        {
            return null;
        }

        var dirtyNames = new List<string>();
        foreach (var extRoot in externalRoots)
        {
            var changes = await Task.Run(() => _gitService.GetChangedFilesAsync($"ext:{extRoot}", extRoot, isRealPath: true));
            var unpushed = await _gitService.GetUnpushedCommitCountAsync(extRoot);
            if (changes.Count > 0 || unpushed > 0)
            {
                dirtyNames.Add(Path.GetFileName(extRoot));
            }
        }

        if (dirtyNames.Count == 0)
        {
            return null;
        }

        return $"⚠ 참고: 외부 참조 레포({string.Join(", ", dirtyNames)})에도 미반영 변경사항이 있습니다.";
    }

    public void SetVerifyResults(IReadOnlyList<WorktreeVerifyResultItem> results)
    {
        ActiveWorkVerifyResults.Clear();
        foreach (var item in results)
        {
            ActiveWorkVerifyResults.Add(item);
        }

        HasActiveWorkVerifyResults = ActiveWorkVerifyResults.Count > 0;
    }

    public async Task LoadBotAsync(BotModel bot, bool forceRefresh = false)
    {
        if (bot is null)
        {
            return;
        }

        var isSameLoadedBot = !forceRefresh
            && TargetKind == InspectorTargetKind.Bot
            && string.Equals(ActiveBotId, bot.Id, StringComparison.OrdinalIgnoreCase)
            && !IsLoadingHarnessTree
            && string.IsNullOrWhiteSpace(HarnessTreeErrorMessage);

        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        var latest = _workspaceState.GetBot(bot.Id) ?? bot;
        if (isSameLoadedBot)
        {
            PopulateBotDetails(latest);
            return;
        }

        CancelPendingOperations(waitTimeoutMs: 0);
        ClearWorktreeMetadata();
        ClearDailyMemoryCleanupState();
        TargetKind = InspectorTargetKind.Bot;
        ActiveBotId = bot.Id;
        IsEditingBotSettings = false;
        BotEditValidationError = null;
        IsCreatingHarnessEntry = false;
        NewHarnessEntryValidationError = null;
        SelectedHarnessDirectoryRelativePath = string.Empty;

        PopulateBotDetails(latest);
        await LoadHarnessTreeForActiveBotAsync(latest);
    }

    public async Task LoadWorktreeAsync(WorktreeModel worktree, bool forceRefresh = false)
    {
        var isSameLoadedTarget = !forceRefresh
            && TargetKind == InspectorTargetKind.Worktree
            && string.Equals(_activeTargetId, worktree.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ActiveTargetPath, worktree.Path, StringComparison.OrdinalIgnoreCase)
            && !IsLoading
            && string.IsNullOrWhiteSpace(ErrorMessage);

        ClearBotMetadata();
        ClearDailyMemoryCleanupState();
        TargetKind = InspectorTargetKind.Worktree;
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        ApplyWorktreeMetadata(worktree);
        if (isSameLoadedTarget)
        {
            ActiveTargetName = worktree.Name;
            ActiveTargetBranch = worktree.BranchName;
            return;
        }

        await LoadDirectoryTargetAsync(
            worktree.Id,
            worktree.Name,
            worktree.BranchName,
            worktree.Path,
            worktree.IsRealPath);
    }

    public async Task LoadProjectAsync(ProjectModel project, bool forceRefresh = false)
    {
        var isSameLoadedTarget = !forceRefresh
            && TargetKind == InspectorTargetKind.Project
            && string.Equals(_activeTargetId, project.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ActiveTargetPath, project.RootPath, StringComparison.OrdinalIgnoreCase)
            && !IsLoading
            && string.IsNullOrWhiteSpace(ErrorMessage);

        ClearBotMetadata();
        ClearWorktreeMetadata();
        TargetKind = InspectorTargetKind.Project;
        RefreshDailyMemoryCleanupStatus(project.RootPath);
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        ActiveProjectVerifyCommand = project.VerifyCommand;

        if (isSameLoadedTarget)
        {
            ActiveTargetName = project.Name;
            ActiveTargetBranch = project.DefaultBranch;
            return;
        }

        await LoadDirectoryTargetAsync(
            project.Id,
            project.Name,
            project.DefaultBranch,
            project.RootPath,
            project.IsRealPath);
    }

    [RelayCommand]
    private void OpenActiveTargetPowerShell()
    {
        if (string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(ActiveTargetName) ? "PowerShell" : ActiveTargetName;
        PowerShellOpenRequested?.Invoke(this, (ActiveTargetPath, label));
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
                    AllScopeTab = AllScopeInspectorTab.WorkStatus;
                }

                return;
            }

            var previousHarnessPath = ActiveBot?.HarnessPath;
            PopulateBotDetails(latestBot);
            if (!string.Equals(previousHarnessPath, latestBot.HarnessPath, StringComparison.OrdinalIgnoreCase))
            {
                _ = LoadHarnessTreeForActiveBotAsync(latestBot);
            }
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
                ResetToEmpty();
                return;
            }

            var rootWorktree = _workspaceState.GetAllWorktrees()
                .FirstOrDefault(w =>
                    string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(w.Path.TrimEnd('\\', '/'), project.RootPath.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            ActiveTargetName = project.Name;
            ActiveTargetBranch = rootWorktree?.BranchName ?? project.DefaultBranch;
            RefreshDailyMemoryCleanupStatus(project.RootPath);
        }
    }

    public void RefreshDailyMemoryCleanupStatus()
    {
        if (TargetKind == InspectorTargetKind.Project && !string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            RefreshDailyMemoryCleanupStatus(ActiveTargetPath);
            return;
        }

        ClearDailyMemoryCleanupState();
    }

    [RelayCommand]
    private void ReplyToCleanupNote(CleanupNoteItem? note)
    {
        if (!IsProjectTarget || string.IsNullOrWhiteSpace(ActiveTargetPath) || note is null)
        {
            return;
        }

        CleanupNoteReplyRequested?.Invoke(this, (ActiveTargetPath, [note]));
    }

    [RelayCommand]
    private void ReplyToAllCleanupNotes()
    {
        if (!IsProjectTarget || string.IsNullOrWhiteSpace(ActiveTargetPath) || PendingCleanupNotes.Count == 0)
        {
            return;
        }

        CleanupNoteReplyRequested?.Invoke(this, (ActiveTargetPath, PendingCleanupNotes.ToList()));
    }

    [RelayCommand]
    private void DismissCleanupNote(CleanupNoteItem? note)
    {
        if (!IsProjectTarget || string.IsNullOrWhiteSpace(ActiveTargetPath) || note is null)
        {
            return;
        }

        var folder = ActiveTargetPath;
        if (DailyMemoryCleanupNotes.Dismiss(folder, note.Id))
        {
            RefreshDailyMemoryCleanupStatus(folder);
            CleanupNotesChanged?.Invoke(this, folder);
            StatusNotice?.Invoke(this, "기억 정리 메모를 확인 처리했습니다.");
        }
        else if (File.Exists(DailyMemoryCleanup.NotesPath(folder)))
        {
            StatusNotice?.Invoke(this, "기억 정리 메모 파일이 사용 중이라 지금 확인 처리하지 못했습니다. 잠시 후 다시 시도해 주세요.");
        }
    }

    [RelayCommand]
    private void DismissAllCleanupNotes()
    {
        if (!IsProjectTarget || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        var folder = ActiveTargetPath;
        if (DailyMemoryCleanupNotes.DismissAll(folder))
        {
            RefreshDailyMemoryCleanupStatus(folder);
            CleanupNotesChanged?.Invoke(this, folder);
            StatusNotice?.Invoke(this, "미확인 기억 정리 메모를 모두 비웠습니다.");
        }
        else if (File.Exists(DailyMemoryCleanup.NotesPath(folder)))
        {
            StatusNotice?.Invoke(this, "기억 정리 메모 파일이 사용 중이라 지금 비우지 못했습니다. 잠시 후 다시 시도해 주세요.");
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
            ResetToEmpty();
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
    private void SelectWorkOpenProject(WorkOpenProjectSummary? summary)
    {
        if (summary is null)
        {
            return;
        }

        WorkOpenProjectSelected?.Invoke(this, summary.ProjectId);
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
    private void SelectBotWork(WorkModel? work)
    {
        if (work is null)
        {
            return;
        }

        BotWorkSelected?.Invoke(this, work);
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
    private void SelectWorkStatusTab()
    {
        AllScopeTab = AllScopeInspectorTab.WorkStatus;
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
    private void SwitchToWork(WorkModel? work)
    {
        if (work is null)
        {
            return;
        }

        WorkScopeRequested?.Invoke(this, work.Id);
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
        if (node is null || node.IsDirectory || node.IsPlaceholder)
        {
            return;
        }

        if (!node.IsVirtual && !string.IsNullOrWhiteSpace(node.FullPath))
        {
            var action = ExternalFileOpenPolicy.Classify(node.Extension);
            if (action == FileOpenAction.OpenWithDefaultApp)
            {
                LaunchWithDefaultApp(node.FullPath, node.Name, isExecutable: false);
                return;
            }

            if (action == FileOpenAction.ConfirmExecutableLaunch)
            {
                if (!ConfirmLaunchExecutable(node.Name, node.FullPath, isExplicitExternalOpen: false))
                {
                    ErrorMessage = null;
                    StatusNotice?.Invoke(this, $"실행 취소됨: {node.Name}");
                    return;
                }

                LaunchWithDefaultApp(node.FullPath, node.Name, isExecutable: true);
                return;
            }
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

    public async Task LoadDirectoryChildrenAsync(FileTreeNode? directoryNode)
    {
        if (directoryNode is null ||
            !directoryNode.IsDirectory ||
            directoryNode.IsVirtual ||
            !directoryNode.HasUnloadedChildren ||
            directoryNode.IsLoadingChildren ||
            string.IsNullOrWhiteSpace(directoryNode.FullPath))
        {
            return;
        }

        directoryNode.IsLoadingChildren = true;
        try
        {
            var rootPath = ResolveTreeRootPath(directoryNode);
            var children = await _fileSystem.LoadDirectoryChildrenAsync(
                ActiveWorktreeId ?? directoryNode.WorktreeId ?? string.Empty,
                rootPath,
                directoryNode.FullPath);

            directoryNode.Children.Clear();
            foreach (var child in children)
            {
                directoryNode.Children.Add(child);
            }

            directoryNode.HasUnloadedChildren = false;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"폴더를 불러오지 못했습니다: {ex.Message}";
        }
        finally
        {
            directoryNode.IsLoadingChildren = false;
        }
    }

    private string ResolveTreeRootPath(FileTreeNode directoryNode)
    {
        if (!string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return ActiveTargetPath;
        }

        if (!string.IsNullOrWhiteSpace(directoryNode.FullPath) &&
            !string.IsNullOrWhiteSpace(directoryNode.RelativePath))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryNode.FullPath));
            var normalizedRel = directoryNode.RelativePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Trim(Path.DirectorySeparatorChar);
            var suffix = Path.DirectorySeparatorChar + normalizedRel;
            if (full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && full.Length > suffix.Length)
            {
                return full[..^suffix.Length];
            }
        }

        return directoryNode.FullPath;
    }

    public bool OpenFileTreeTargetWithDefaultApp(FileTreeNode? node)
    {
        if (node is null || node.IsDirectory || node.IsVirtual || node.IsPlaceholder || string.IsNullOrWhiteSpace(node.FullPath))
        {
            return false;
        }

        var requiresConfirm = ExternalFileOpenPolicy.RequiresConfirmationForExplicitExternalOpen(node.Extension);
        if (requiresConfirm && !ConfirmLaunchExecutable(node.Name, node.FullPath, isExplicitExternalOpen: true))
        {
            ErrorMessage = null;
            StatusNotice?.Invoke(this, $"실행 취소됨: {node.Name}");
            return false;
        }

        return LaunchWithDefaultApp(node.FullPath, node.Name, isExecutable: requiresConfirm);
    }

    private bool ConfirmLaunchExecutable(string fileName, string fullPath, bool isExplicitExternalOpen)
    {
        var handler = ConfirmExecutableLaunch;
        if (handler is null)
        {
            return false;
        }

        var title = isExplicitExternalOpen ? "파일 실행 확인" : "실행 파일 실행";
        var message = $"'{fileName}' 파일을 실행하시겠습니까?\n\n경로: {fullPath}\n\n신뢰할 수 있는 파일인지 확인한 후 실행하세요.";
        return handler(title, message);
    }

    private bool LaunchWithDefaultApp(string fullPath, string fileName, bool isExecutable)
    {
        var launched = _shellLauncher.OpenFileWithDefaultApp(fullPath);
        if (launched)
        {
            ErrorMessage = null;
            StatusNotice?.Invoke(this, isExecutable ? $"실행됨: {fileName}" : $"기본 앱으로 열기: {fileName}");
            return true;
        }

        ErrorMessage = isExecutable
            ? $"실행하지 못했습니다: {fileName}"
            : $"기본 앱으로 열지 못했습니다: {fileName}";
        return false;
    }

    public bool OpenFileTreeTargetInExplorer(FileTreeNode? node)
    {
        if (node is not null && !node.IsVirtual && !string.IsNullOrWhiteSpace(node.FullPath))
        {
            return _shellLauncher.RevealInExplorer(node.FullPath);
        }

        if (!string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return _shellLauncher.OpenFolder(ActiveTargetPath);
        }

        return false;
    }

    public async Task<bool> CreateFileInDirectoryAsync(string parentDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var trimmed = fileName.Trim().TrimStart('\\', '/');
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(trimmed))
        {
            ErrorMessage = "유효하지 않은 파일 이름입니다.";
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(Path.Combine(parentDirectory, trimmed));
            var normalizedParent = Path.GetFullPath(parentDirectory);
            if (!fullPath.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage = "유효하지 않은 파일 경로입니다.";
                return false;
            }

            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                ErrorMessage = $"이미 존재하는 이름입니다: {trimmed}";
                return false;
            }

            await _fileSystem.WriteFileContentAsync(fullPath, string.Empty);
            _directorySnapshotCache.Clear();
            await RefreshCurrentTargetAsync();

            var relative = !string.IsNullOrWhiteSpace(ActiveTargetPath)
                ? Path.GetRelativePath(ActiveTargetPath, fullPath).Replace('\\', '/')
                : Path.GetFileName(fullPath);

            var newNode = new FileTreeNode
            {
                Name = Path.GetFileName(fullPath),
                FullPath = fullPath,
                RelativePath = relative,
                IsDirectory = false,
                IsVirtual = false,
                Extension = Path.GetExtension(fullPath),
                WorktreeId = ActiveWorktreeId
            };

            await OpenFileNodeAsync(newNode);
            ErrorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"새 파일을 생성하지 못했습니다: {ex.Message}";
            return false;
        }
    }

    public async Task<bool> CreateFolderInDirectoryAsync(string parentDirectory, string folderName)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        var trimmed = folderName.Trim().TrimStart('\\', '/');
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(trimmed))
        {
            ErrorMessage = "유효하지 않은 폴더 이름입니다.";
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(Path.Combine(parentDirectory, trimmed));
            var normalizedParent = Path.GetFullPath(parentDirectory);
            if (!fullPath.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage = "유효하지 않은 폴더 경로입니다.";
                return false;
            }

            if (Directory.Exists(fullPath) || File.Exists(fullPath))
            {
                ErrorMessage = $"이미 존재하는 이름입니다: {trimmed}";
                return false;
            }

            Directory.CreateDirectory(fullPath);
            _directorySnapshotCache.Clear();
            await RefreshCurrentTargetAsync();
            ErrorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"새 폴더를 생성하지 못했습니다: {ex.Message}";
            return false;
        }
    }

    public async Task RefreshCurrentTargetAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeTargetId) || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        var effectiveBranch = ActiveTargetBranch;
        if (_activeTargetIsRealPath && Directory.Exists(ActiveTargetPath))
        {
            try
            {
                var liveBranch = await Task.Run(() => _gitService.GetCurrentBranchAsync(ActiveTargetPath));
                if (!string.IsNullOrWhiteSpace(liveBranch))
                {
                    effectiveBranch = liveBranch;
                }
            }
            catch
            {
                // Fall back to existing ActiveTargetBranch on transient git error.
            }
        }

        await LoadDirectoryTargetAsync(
            _activeTargetId,
            ActiveTargetName,
            effectiveBranch,
            ActiveTargetPath,
            _activeTargetIsRealPath,
            bypassCache: true);

        RefreshDailyMemoryCleanupStatus();
    }

    /// <summary>
    /// Invalidates cached snapshots for <paramref name="targetPath"/> so the next focus/load reads fresh data.
    /// </summary>
    public void InvalidateCachedPath(string? targetPath)
    {
        var normalizedTarget = NormalizeComparablePath(targetPath);
        if (string.IsNullOrEmpty(normalizedTarget))
        {
            return;
        }

        var staleKeys = _directorySnapshotCache.Keys
            .Where(k =>
            {
                var sep = k.IndexOf('|');
                var cachedPath = sep >= 0 ? k[(sep + 1)..] : k;
                return string.Equals(NormalizeComparablePath(cachedPath), normalizedTarget, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
        foreach (var key in staleKeys)
        {
            _directorySnapshotCache.Remove(key);
        }
    }

    /// <summary>
    /// Refreshes the currently focused target's git changes and file tree without toggling the loading spinner.
    /// Intended for background FileSystemWatcher triggers.
    /// </summary>
    public async Task RefreshCurrentTargetQuietlyAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeTargetId) || string.IsNullOrWhiteSpace(ActiveTargetPath))
        {
            return;
        }

        InvalidateCachedPath(ActiveTargetPath);

        await LoadDirectoryTargetAsync(
            _activeTargetId,
            ActiveTargetName,
            ActiveTargetBranch,
            ActiveTargetPath,
            _activeTargetIsRealPath,
            bypassCache: true,
            quiet: true);

        RefreshDailyMemoryCleanupStatus();

        if (!IsAllScope && !string.IsNullOrWhiteSpace(_activeScopeWorkId))
        {
            await LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
        }
    }

    /// <summary>
    /// Invalidates cached snapshots for <paramref name="targetPath"/> after an agent finishes a turn/session,
    /// and immediately reloads the file tree and git changes when the inspector is showing that folder (or work scope).
    /// </summary>
    public async Task RefreshAfterAgentHookAsync(string? targetPath)
    {
        InvalidateCachedPath(targetPath);

        var normalizedTarget = NormalizeComparablePath(targetPath);
        var activeNormalized = NormalizeComparablePath(ActiveTargetPath);
        if (!string.IsNullOrEmpty(activeNormalized) &&
            (string.IsNullOrEmpty(normalizedTarget) ||
             string.Equals(activeNormalized, normalizedTarget, StringComparison.OrdinalIgnoreCase)))
        {
            await RefreshCurrentTargetAsync();
        }

        if (!IsAllScope && !string.IsNullOrWhiteSpace(_activeScopeWorkId))
        {
            await LoadUnifiedWorkChangesAsync(_activeScopeWorkId);
        }
    }

    private static string NormalizeComparablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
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
        bool isRealPath,
        bool bypassCache = false,
        bool quiet = false)
    {
        var cacheKey = $"{targetId}|{path}";
        var now = DateTimeOffset.UtcNow;
        if (!bypassCache && _directorySnapshotCache.TryGetValue(cacheKey, out var cached))
        {
            if ((now - cached.LoadedAt) <= DirectoryCacheTtl)
            {
                CancelPendingOperations(waitTimeoutMs: 0);
                _activeTargetId = targetId;
                _activeTargetIsRealPath = isRealPath;
                ActiveTargetName = name;
                ActiveTargetBranch = branch;
                ActiveTargetPath = path;
                IsLoading = false;
                ErrorMessage = null;

                ApplyChangedFiles(cached.Changes);

                var cachedExpandedKeys = ApplyFileTree(cacheKey, cached.Tree, out var cachedLazyDirsToRefresh);
                ApplyRemoteHostKind(cached.RemoteHost);

                if (isRealPath && cachedLazyDirsToRefresh.Count > 0)
                {
                    await RefreshExpandedLazyDirectoriesAsync(
                        cachedLazyDirsToRefresh,
                        targetId,
                        path,
                        cacheKey,
                        cachedExpandedKeys,
                        cts: null,
                        CancellationToken.None);
                }

                return;
            }

            _directorySnapshotCache.Remove(cacheKey);
        }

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
        if (!quiet)
        {
            IsLoading = true;
            ErrorMessage = null;
        }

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
            var remoteHostTask = quiet
                ? Task.FromResult(_lastRemoteHostKind)
                : (isRealPath
                    ? Task.Run(() => _gitService.DetectRemoteHostKindAsync(path, isRealPath, token), token)
                    : _gitService.DetectRemoteHostKindAsync(path, isRealPath, token));
            var syncStatusTask = isRealPath
                ? Task.Run(() => _gitService.GetRemoteSyncStatusAsync(path, fetchFirst: false, token), token)
                : Task.FromResult(GitRemoteSyncStatus.None);
            var liveBranchTask = isRealPath
                ? Task.Run(() => _gitService.GetCurrentBranchAsync(path, token), token)
                : Task.FromResult(branch);

            var whenAllTask = Task.WhenAll(changesTask, treeTask, remoteHostTask, syncStatusTask, liveBranchTask);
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

            var resolvedBranch = !string.IsNullOrWhiteSpace(liveBranchTask.Result)
                ? liveBranchTask.Result.Trim()
                : branch;
            if (!string.Equals(ActiveTargetBranch, resolvedBranch, StringComparison.Ordinal))
            {
                ActiveTargetBranch = resolvedBranch;
            }

            if (isRealPath && TargetKind == InspectorTargetKind.Project && !string.IsNullOrWhiteSpace(resolvedBranch))
            {
                _workspaceState.UpdateProjectCurrentBranch(targetId, resolvedBranch);
            }

            ApplyChangedFiles(changesTask.Result);

            var expandedKeys = ApplyFileTree(cacheKey, treeTask.Result, out var lazyDirsToRefresh);
            ApplyRemoteHostKind(remoteHostTask.Result);
            RemoteAheadCount = syncStatusTask.Result.AheadCount;
            RemoteBehindCount = syncStatusTask.Result.BehindCount;
            if (IsProjectTarget && !string.IsNullOrWhiteSpace(targetId))
            {
                _workspaceState.UpdateProjectRemoteSync(targetId, syncStatusTask.Result.AheadCount, syncStatusTask.Result.BehindCount);
            }

            if (isRealPath && lazyDirsToRefresh.Count > 0)
            {
                await RefreshExpandedLazyDirectoriesAsync(
                    lazyDirsToRefresh,
                    targetId,
                    path,
                    cacheKey,
                    expandedKeys,
                    cts,
                    token);

                if (token.IsCancellationRequested || !IsCurrentLoad(cts))
                {
                    return;
                }
            }

            var cachedAt = DateTimeOffset.UtcNow;
            _directorySnapshotCache[cacheKey] = (cachedAt, changesTask.Result, FileTree.ToList(), remoteHostTask.Result);
            PruneDirectorySnapshotCache(cachedAt);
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

    private string? _pendingCleanupNotesFolder;

    private void RefreshDailyMemoryCleanupStatus(string folder)
    {
        if (!ScratchFolder.IsScratch(folder) || !ScratchFolder.IsPinned(folder))
        {
            ClearDailyMemoryCleanupState();
            return;
        }

        if (DailyMemoryCleanupNotes.TryRead(folder, out var notes))
        {
            _pendingCleanupNotesFolder = folder;
            ApplyPendingCleanupNotes(notes);
        }
        else if (_pendingCleanupNotesFolder is null || !WorkspacePath.IsSame(_pendingCleanupNotesFolder, folder))
        {
            _pendingCleanupNotesFolder = null;
            ApplyPendingCleanupNotes([]);
        }

        var info = ScratchFolder.ReadInfo(folder);
        if (info is not { DailyMemoryCleanup: true })
        {
            DailyMemoryCleanupStatusText = "매일 기억 정리: 꺼짐";
            return;
        }

        try
        {
            var last = DailyMemoryCleanup.FormatRecordStatus(DailyMemoryCleanup.OpenStore().Get(folder), DateTimeOffset.Now);
            DailyMemoryCleanupStatusText = $"{last} · {DailyMemoryCleanup.NormalizeTime(info.DailyMemoryCleanupAt)}";
        }
        catch
        {
            DailyMemoryCleanupStatusText = DailyMemoryCleanup.FormatLastStatus(null, DateTimeOffset.Now);
        }
    }

    private void ClearDailyMemoryCleanupState()
    {
        _pendingCleanupNotesFolder = null;
        DailyMemoryCleanupStatusText = string.Empty;
        ApplyPendingCleanupNotes([]);
    }

    private void ApplyPendingCleanupNotes(IReadOnlyList<CleanupNoteItem> notes)
    {
        var unchanged = PendingCleanupNotes.Count == notes.Count;
        if (unchanged)
        {
            for (var i = 0; i < notes.Count; i++)
            {
                if (PendingCleanupNotes[i] != notes[i])
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (!unchanged)
        {
            PendingCleanupNotes.Clear();
            foreach (var note in notes)
            {
                PendingCleanupNotes.Add(note);
            }
        }

        OnPropertyChanged(nameof(ShowPendingCleanupNotes));
        OnPropertyChanged(nameof(PendingCleanupNotesHeader));
        OnPropertyChanged(nameof(HasMultiplePendingCleanupNotes));
    }

    private void ApplyRemoteHostKind(GitRemoteHostKind hostKind)
    {
        _lastRemoteHostKind = hostKind;
        switch (hostKind)
        {
            case GitRemoteHostKind.GitHub:
            case GitRemoteHostKind.Bitbucket:
                HasPullRequestAction = true;
                PullRequestActionLabel = "PR 만들기";
                break;
            case GitRemoteHostKind.GitLab:
                HasPullRequestAction = true;
                PullRequestActionLabel = "MR 만들기";
                break;
            default:
                HasPullRequestAction = false;
                PullRequestActionLabel = string.Empty;
                break;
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

    public void ResetToEmpty()
    {
        ClearTarget("선택된 워크트리 없음");
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.WorkStatus;
        }
    }

    private void ClearTarget(string emptyTitle)
    {
        CancelPendingOperations(waitTimeoutMs: 0);
        ClearBotMetadata();
        ClearWorktreeMetadata();
        _activeTargetId = null;
        _activeTargetIsRealPath = false;
        TargetKind = InspectorTargetKind.None;
        ActiveTargetName = emptyTitle;
        ActiveTargetBranch = string.Empty;
        ActiveTargetPath = string.Empty;
        ClearDailyMemoryCleanupState();
        ApplyChangedFiles([]);
        SaveExpandedFileTreeState();
        _activeFileTreeKey = null;
        FileTree.Clear();
        HasNoFiles = true;
        ErrorMessage = null;
    }

    private readonly record struct FileTreeNodeKey(
        bool IsDirectory,
        bool IsVirtual,
        bool IsPlaceholder,
        string PathKey);

    private sealed class FileTreeNodeKeyComparer : IEqualityComparer<FileTreeNodeKey>
    {
        public static readonly FileTreeNodeKeyComparer Instance = new();

        public bool Equals(FileTreeNodeKey x, FileTreeNodeKey y) =>
            x.IsDirectory == y.IsDirectory &&
            x.IsVirtual == y.IsVirtual &&
            x.IsPlaceholder == y.IsPlaceholder &&
            StringComparer.OrdinalIgnoreCase.Equals(x.PathKey, y.PathKey);

        public int GetHashCode(FileTreeNodeKey obj) =>
            HashCode.Combine(
                obj.IsDirectory,
                obj.IsVirtual,
                obj.IsPlaceholder,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PathKey));
    }

    private static string GetNodeIdentityKey(FileTreeNode node) =>
        !string.IsNullOrWhiteSpace(node.RelativePath)
            ? node.RelativePath.Replace('\\', '/')
            : node.FullPath;

    private static FileTreeNodeKey MakeNodeKey(FileTreeNode node) =>
        new(node.IsDirectory, node.IsVirtual, node.IsPlaceholder, GetNodeIdentityKey(node));

    private void SaveExpandedFileTreeState()
    {
        if (string.IsNullOrWhiteSpace(_activeFileTreeKey))
        {
            return;
        }

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectExpandedDirectoryKeys(FileTree, expanded);
        if (expanded.Count == 0)
        {
            _expandedFileTreePathsByTarget.Remove(_activeFileTreeKey);
            return;
        }

        _expandedFileTreePathsByTarget[_activeFileTreeKey] = expanded;
        if (_expandedFileTreePathsByTarget.Count > MaxExpandedFileTreeTargets)
        {
            var keyToRemove = _expandedFileTreePathsByTarget.Keys
                .FirstOrDefault(k => !string.Equals(k, _activeFileTreeKey, StringComparison.OrdinalIgnoreCase));
            if (keyToRemove is not null)
            {
                _expandedFileTreePathsByTarget.Remove(keyToRemove);
            }
        }
    }

    private static void CollectExpandedDirectoryKeys(
        IEnumerable<FileTreeNode> nodes,
        HashSet<string> destination)
    {
        foreach (var node in nodes)
        {
            if (!node.IsDirectory || node.IsPlaceholder)
            {
                continue;
            }

            if (node.IsExpanded)
            {
                var key = GetNodeIdentityKey(node);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    destination.Add(key);
                }
            }

            if (node.Children.Count > 0)
            {
                CollectExpandedDirectoryKeys(node.Children, destination);
            }
        }
    }

    private IReadOnlySet<string> ApplyFileTree(
        string cacheKey,
        IReadOnlyList<FileTreeNode> incomingNodes,
        out List<FileTreeNode> lazyDirsToRefresh)
    {
        SaveExpandedFileTreeState();

        var expandedDirKeys = _expandedFileTreePathsByTarget.TryGetValue(cacheKey, out var saved)
            ? saved
            : EmptyExpandedPathSet;

        lazyDirsToRefresh = new List<FileTreeNode>();

        if (string.Equals(_activeFileTreeKey, cacheKey, StringComparison.OrdinalIgnoreCase))
        {
            MergeFileTreeNodes(FileTree, incomingNodes, expandedDirKeys, lazyDirsToRefresh);
        }
        else
        {
            FileTree.Clear();
            foreach (var node in incomingNodes)
            {
                ApplyExpandedStateRecursive(node, expandedDirKeys, lazyDirsToRefresh);
                FileTree.Add(node);
            }

            _activeFileTreeKey = cacheKey;
        }

        HasNoFiles = FileTree.Count == 0;
        return expandedDirKeys;
    }

    private static void ApplyExpandedStateRecursive(
        FileTreeNode node,
        IReadOnlySet<string> expandedDirKeys,
        List<FileTreeNode> lazyDirsToRefresh)
    {
        if (!node.IsDirectory || node.IsPlaceholder)
        {
            return;
        }

        var key = GetNodeIdentityKey(node);
        var shouldExpand = expandedDirKeys.Contains(key);
        if (node.IsExpanded != shouldExpand)
        {
            node.IsExpanded = shouldExpand;
        }

        if (shouldExpand && node.HasUnloadedChildren)
        {
            lazyDirsToRefresh.Add(node);
            return;
        }

        foreach (var child in node.Children)
        {
            ApplyExpandedStateRecursive(child, expandedDirKeys, lazyDirsToRefresh);
        }
    }

    private static void MergeFileTreeNodes(
        ObservableCollection<FileTreeNode> target,
        IReadOnlyList<FileTreeNode> incoming,
        IReadOnlySet<string> expandedDirKeys,
        List<FileTreeNode> lazyDirsToRefresh)
    {
        var incomingKeys = new HashSet<FileTreeNodeKey>(FileTreeNodeKeyComparer.Instance);
        for (var i = 0; i < incoming.Count; i++)
        {
            incomingKeys.Add(MakeNodeKey(incoming[i]));
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!incomingKeys.Contains(MakeNodeKey(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        var existingByKey = new Dictionary<FileTreeNodeKey, FileTreeNode>(FileTreeNodeKeyComparer.Instance);
        foreach (var node in target)
        {
            existingByKey.TryAdd(MakeNodeKey(node), node);
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            var incomingNode = incoming[i];
            var key = MakeNodeKey(incomingNode);

            if (existingByKey.TryGetValue(key, out var existing))
            {
                var currentIndex = target.IndexOf(existing);
                if (currentIndex >= 0 && currentIndex != i)
                {
                    target.Move(currentIndex, i);
                }

                if (ReferenceEquals(existing, incomingNode))
                {
                    if (existing.IsDirectory && !existing.IsPlaceholder)
                    {
                        ApplyExpandedStateRecursive(existing, expandedDirKeys, lazyDirsToRefresh);
                    }

                    continue;
                }

                if (!string.Equals(existing.Name, incomingNode.Name, StringComparison.Ordinal))
                {
                    if (incomingNode.IsDirectory && !incomingNode.IsPlaceholder)
                    {
                        var shouldExpand = existing.IsExpanded || expandedDirKeys.Contains(key.PathKey);
                        incomingNode.IsExpanded = shouldExpand;
                        if (shouldExpand && incomingNode.HasUnloadedChildren)
                        {
                            lazyDirsToRefresh.Add(incomingNode);
                        }
                        else if (!incomingNode.HasUnloadedChildren)
                        {
                            foreach (var child in incomingNode.Children)
                            {
                                ApplyExpandedStateRecursive(child, expandedDirKeys, lazyDirsToRefresh);
                            }
                        }
                    }

                    target[i] = incomingNode;
                    continue;
                }

                if (existing.IsDirectory && !existing.IsPlaceholder)
                {
                    var shouldExpand = existing.IsExpanded || expandedDirKeys.Contains(key.PathKey);
                    if (existing.IsExpanded != shouldExpand)
                    {
                        existing.IsExpanded = shouldExpand;
                    }

                    if (incomingNode.HasUnloadedChildren)
                    {
                        if (existing.IsExpanded)
                        {
                            lazyDirsToRefresh.Add(existing);
                        }
                        else if (!existing.HasUnloadedChildren ||
                                 existing.Children.Count != 1 ||
                                 !existing.Children[0].IsPlaceholder)
                        {
                            existing.Children.Clear();
                            existing.Children.Add(FileTreeNode.CreatePlaceholder());
                            existing.HasUnloadedChildren = true;
                        }
                    }
                    else
                    {
                        existing.HasUnloadedChildren = false;
                        MergeFileTreeNodes(existing.Children, incomingNode.Children, expandedDirKeys, lazyDirsToRefresh);
                    }
                }
            }
            else
            {
                if (incomingNode.IsDirectory && !incomingNode.IsPlaceholder)
                {
                    ApplyExpandedStateRecursive(incomingNode, expandedDirKeys, lazyDirsToRefresh);
                }

                target.Insert(i, incomingNode);
            }
        }
    }

    private async Task RefreshExpandedLazyDirectoriesAsync(
        List<FileTreeNode> initialDirectories,
        string targetId,
        string rootPath,
        string cacheKey,
        IReadOnlySet<string> expandedDirKeys,
        CancellationTokenSource? cts,
        CancellationToken token)
    {
        var queue = new Queue<FileTreeNode>(initialDirectories);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refreshedCount = 0;

        while (queue.Count > 0 && refreshedCount < MaxLazyRefreshDirectoriesPerLoad)
        {
            if (token.IsCancellationRequested ||
                (cts is not null && !IsCurrentLoad(cts)) ||
                !string.Equals(_activeFileTreeKey, cacheKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var dir = queue.Dequeue();
            if (!dir.IsDirectory || dir.IsVirtual || dir.IsPlaceholder || !dir.IsExpanded ||
                dir.IsLoadingChildren || string.IsNullOrWhiteSpace(dir.FullPath))
            {
                continue;
            }

            if (!visited.Add(dir.FullPath))
            {
                continue;
            }

            refreshedCount++;
            dir.IsLoadingChildren = true;
            try
            {
                var children = await _fileSystem.LoadDirectoryChildrenAsync(
                    ActiveWorktreeId ?? dir.WorktreeId ?? targetId,
                    rootPath,
                    dir.FullPath,
                    token);

                if (token.IsCancellationRequested ||
                    (cts is not null && !IsCurrentLoad(cts)) ||
                    !string.Equals(_activeFileTreeKey, cacheKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var nestedLazyDirs = new List<FileTreeNode>();
                MergeFileTreeNodes(dir.Children, children, expandedDirKeys, nestedLazyDirs);
                dir.HasUnloadedChildren = false;

                foreach (var nested in nestedLazyDirs)
                {
                    queue.Enqueue(nested);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Keep existing children if transient IO error occurs while refreshing a lazy folder.
            }
            finally
            {
                dir.IsLoadingChildren = false;
            }
        }
    }

    private void ApplyWorktreeMetadata(WorktreeModel worktree)
    {
        IsWorktreeTarget = true;
        ActiveWorktreeId = worktree.Id;
        ActiveWorktreePurpose = worktree.EffectivePurpose;
        WorktreePurposeDraft = ActiveWorktreePurpose;
        WorktreeRunPromptDraft = string.IsNullOrWhiteSpace(worktree.RunPrompt)
            ? ActiveWorktreePurpose
            : worktree.RunPrompt;
        IsEditingWorktreePurpose = false;
        SyncWorktreeRunSummary(worktree);
        SelectedWorktreeRunAgentType = worktree.RunAgentType ?? ResolveEffectiveAgentType(worktree);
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
        ActiveWorktreeResumeCommandPreview = "claude";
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

        ActiveBotWorks.Clear();
        foreach (var work in _workspaceState.GetWorksForBot(bot.Id))
        {
            ActiveBotWorks.Add(work);
        }

        HasActiveBotWorks = ActiveBotWorks.Count > 0;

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
        ActiveBotWorks.Clear();
        ActiveBotWorktrees.Clear();
        HarnessTree.Clear();
        HarnessTreeState = HarnessTreeLoadState.NotConfigured;
        HarnessTreeErrorMessage = null;
        HarnessTotalFileCount = 0;
        HarnessTotalDirectoryCount = 0;
        SelectedHarnessDirectoryRelativePath = string.Empty;
        IsCreatingHarnessEntry = false;
        NewHarnessEntryName = string.Empty;
        NewHarnessEntryValidationError = null;
        HasActiveBotWorks = false;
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
