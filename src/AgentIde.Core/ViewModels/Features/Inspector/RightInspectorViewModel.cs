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

public sealed partial class RightInspectorViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly IGitService _gitService;
    private readonly IFileSystemService _fileSystem;
    private readonly IDiffService _diffService;

    private string? _activeTargetId;
    private bool _activeTargetIsRealPath;

    public ObservableCollection<TicketModel> Tickets { get; } = [];
    public ObservableCollection<GitFileChange> ChangedFiles { get; } = [];
    public ObservableCollection<FileTreeNode> FileTree { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeTicketStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    private bool _isAllScope = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeTicketStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(IsTicketStatusTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsFilesTabSelected))]
    private AllScopeInspectorTab _allScopeTab = AllScopeInspectorTab.TicketStatus;

    [ObservableProperty]
    private string _activeTargetName = "선택된 워크트리 없음";

    [ObservableProperty]
    private string _activeTargetBranch = string.Empty;

    [ObservableProperty]
    private string _activeTargetPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreePurposeCard))]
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
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _hasNoChanges;

    [ObservableProperty]
    private bool _hasNoFiles;

    public bool ShowAllScopeTicketStatus => IsAllScope && AllScopeTab == AllScopeInspectorTab.TicketStatus;
    public bool ShowFilesAndGit => !IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit;
    public bool IsTicketStatusTabSelected => AllScopeTab == AllScopeInspectorTab.TicketStatus;
    public bool IsFilesTabSelected => AllScopeTab == AllScopeInspectorTab.FilesAndGit;
    public bool ShowWorktreePurposeCard => IsWorktreeTarget;
    public bool HasWorktreePurpose => !string.IsNullOrWhiteSpace(ActiveWorktreePurpose);
    public bool ShowWorktreePurposeBody => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && HasWorktreePurpose;
    public bool ShowWorktreePurposeEmptyHint => IsWorktreePurposeExpanded && !IsEditingWorktreePurpose && !HasWorktreePurpose;

    public event EventHandler<string>? TicketScopeRequested;
    public event EventHandler<(FileTreeNode Node, string Content)>? FileOpenRequested;
    public event EventHandler<(GitFileChange Change, DiffDocument Diff)>? DiffOpenRequested;
    public event EventHandler<string>? StatusNotice;

    public RightInspectorViewModel(
        IWorkspaceStateService workspaceState,
        IGitService gitService,
        IFileSystemService fileSystem,
        IDiffService diffService)
    {
        _workspaceState = workspaceState;
        _gitService = gitService;
        _fileSystem = fileSystem;
        _diffService = diffService;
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

    public async Task LoadWorktreeAsync(WorktreeModel worktree)
    {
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
        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.FilesAndGit;
        }

        ClearWorktreeMetadata();
        await LoadDirectoryTargetAsync(
            project.Id,
            project.Name,
            project.DefaultBranch,
            project.RootPath,
            project.IsRealPath);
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

        var botName = ResolveAssignedBotName(latest.AssignedBotId);
        ActiveWorktreeAssignedBotName = botName;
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
    private void SelectTicketStatusTab()
    {
        AllScopeTab = AllScopeInspectorTab.TicketStatus;
    }

    [RelayCommand]
    private void SelectFilesAndGitTab()
    {
        AllScopeTab = AllScopeInspectorTab.FilesAndGit;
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

    private async Task LoadDirectoryTargetAsync(
        string targetId,
        string name,
        string branch,
        string path,
        bool isRealPath)
    {
        _activeTargetId = targetId;
        _activeTargetIsRealPath = isRealPath;
        ActiveTargetName = name;
        ActiveTargetBranch = branch;
        ActiveTargetPath = path;
        IsLoading = true;
        ErrorMessage = null;

        try
        {
            var changesTask = _gitService.GetChangedFilesAsync(targetId, path, isRealPath);
            var treeTask = _fileSystem.LoadFileTreeAsync(targetId, path, isRealPath);
            await Task.WhenAll(changesTask, treeTask);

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
        catch (Exception ex)
        {
            ErrorMessage = $"파일/Git 상태를 읽는 중 오류가 발생했습니다: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ClearTarget(string emptyTitle)
    {
        ClearWorktreeMetadata();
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
        ActiveWorktreeAssignedBotName = ResolveAssignedBotName(worktree.AssignedBotId);
        ActiveWorktreePurpose = worktree.EffectivePurpose;
        WorktreePurposeDraft = ActiveWorktreePurpose;
        IsEditingWorktreePurpose = false;
    }

    private void ClearWorktreeMetadata()
    {
        IsWorktreeTarget = false;
        ActiveWorktreeId = null;
        ActiveWorktreeAssignedBotName = string.Empty;
        ActiveWorktreePurpose = string.Empty;
        WorktreePurposeDraft = string.Empty;
        IsEditingWorktreePurpose = false;
    }

    private string ResolveAssignedBotName(string? botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return string.Empty;
        }

        return _workspaceState.GetBot(botId)?.Name ?? botId;
    }
}
