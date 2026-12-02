using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Inspector;

public enum AllScopeInspectorTab
{
    JobStatus,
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

    public ObservableCollection<JobModel> Jobs { get; } = [];
    public ObservableCollection<GitFileChange> ChangedFiles { get; } = [];
    public ObservableCollection<FileTreeNode> FileTree { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeJobStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    private bool _isAllScope = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllScopeJobStatus))]
    [NotifyPropertyChangedFor(nameof(ShowFilesAndGit))]
    [NotifyPropertyChangedFor(nameof(IsJobStatusTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsFilesTabSelected))]
    private AllScopeInspectorTab _allScopeTab = AllScopeInspectorTab.JobStatus;

    [ObservableProperty]
    private string _activeTargetName = "선택된 워크트리 없음";

    [ObservableProperty]
    private string _activeTargetBranch = string.Empty;

    [ObservableProperty]
    private string _activeTargetPath = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _hasNoChanges;

    [ObservableProperty]
    private bool _hasNoFiles;

    public bool ShowAllScopeJobStatus => IsAllScope && AllScopeTab == AllScopeInspectorTab.JobStatus;
    public bool ShowFilesAndGit => !IsAllScope || AllScopeTab == AllScopeInspectorTab.FilesAndGit;
    public bool IsJobStatusTabSelected => AllScopeTab == AllScopeInspectorTab.JobStatus;
    public bool IsFilesTabSelected => AllScopeTab == AllScopeInspectorTab.FilesAndGit;

    public event EventHandler<string>? JobScopeRequested;
    public event EventHandler<(FileTreeNode Node, string Content)>? FileOpenRequested;
    public event EventHandler<(GitFileChange Change, DiffDocument Diff)>? DiffOpenRequested;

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

    public void RefreshJobsList()
    {
        Jobs.Clear();
        foreach (var job in _workspaceState.GetJobs())
        {
            Jobs.Add(job);
        }
    }

    public async Task SetScopeAsync(string? jobId)
    {
        RefreshJobsList();
        IsAllScope = string.IsNullOrWhiteSpace(jobId);

        if (IsAllScope)
        {
            AllScopeTab = AllScopeInspectorTab.JobStatus;
            return;
        }

        var firstWorktree = _workspaceState.GetWorktreesForJob(jobId!).FirstOrDefault();
        if (firstWorktree is not null)
        {
            await LoadWorktreeAsync(firstWorktree);
            return;
        }

        ClearTarget("연결된 워크트리가 없습니다.");
    }

    public async Task LoadWorktreeAsync(WorktreeModel worktree)
    {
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

        await LoadDirectoryTargetAsync(
            project.Id,
            project.Name,
            project.DefaultBranch,
            project.RootPath,
            project.IsRealPath);
    }

    [RelayCommand]
    private void SelectJobStatusTab()
    {
        AllScopeTab = AllScopeInspectorTab.JobStatus;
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
    private void SwitchToJob(JobModel? job)
    {
        if (job is null)
        {
            return;
        }

        JobScopeRequested?.Invoke(this, job.Id);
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
        ActiveTargetName = emptyTitle;
        ActiveTargetBranch = string.Empty;
        ActiveTargetPath = string.Empty;
        ChangedFiles.Clear();
        FileTree.Clear();
        HasNoChanges = true;
        HasNoFiles = true;
        ErrorMessage = null;
    }
}
