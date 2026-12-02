using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentIde.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private bool _suppressScopeChange;

    public LeftSidebarViewModel Sidebar { get; }
    public WorkspaceTabsViewModel Workspace { get; }
    public RightInspectorViewModel Inspector { get; }

    public ObservableCollection<JobScopeOption> ScopeOptions { get; } = [];

    [ObservableProperty]
    private JobScopeOption? _selectedScope;

    [ObservableProperty]
    private string _statusMessage = "준비 완료";

    [ObservableProperty]
    private string _localApiStatus = "로컬 API 시작 중...";

    public MainShellViewModel(
        IWorkspaceStateService workspaceState,
        ILocalApiInfo localApiInfo,
        IUiDispatcher dispatcher,
        LeftSidebarViewModel sidebar,
        WorkspaceTabsViewModel workspace,
        RightInspectorViewModel inspector)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;
        Sidebar = sidebar;
        Workspace = workspace;
        Inspector = inspector;

        Sidebar.BotClicked += OnBotClicked;
        Sidebar.ProjectClicked += OnProjectClicked;
        Sidebar.WorktreeClicked += OnWorktreeClicked;
        Sidebar.StatusNotice += (_, msg) => StatusMessage = msg;

        Inspector.JobScopeRequested += OnJobScopeRequested;
        Inspector.FileOpenRequested += OnFileOpenRequested;
        Inspector.DiffOpenRequested += OnDiffOpenRequested;

        _workspaceState.StateChanged += OnWorkspaceStateChanged;
        _localApiInfo.Ready += OnLocalApiReady;

        RebuildScopeOptions();
        UpdateLocalApiStatus();
    }

    public async Task InitializeAsync(string? initialJobId = SampleWorkspaceSeed.Job1Id)
    {
        var target = ScopeOptions.FirstOrDefault(s => s.JobId == initialJobId)
            ?? ScopeOptions.FirstOrDefault();

        if (target is not null)
        {
            await ApplyScopeAsync(target);
        }
    }

    partial void OnSelectedScopeChanged(JobScopeOption? value)
    {
        if (_suppressScopeChange || value is null)
        {
            return;
        }

        _ = ApplyScopeAsync(value);
    }

    public async Task ApplyScopeAsync(JobScopeOption scope)
    {
        _suppressScopeChange = true;
        SelectedScope = scope;
        _suppressScopeChange = false;

        Sidebar.RefreshForScope(scope.JobId);
        await Inspector.SetScopeAsync(scope.JobId);

        if (!scope.IsAll && !string.IsNullOrWhiteSpace(scope.JobId))
        {
            var snapshot = _workspaceState.BuildJobGraph(scope.JobId);
            if (snapshot is not null)
            {
                Workspace.OpenOrFocusJobGraph(
                    snapshot,
                    ApproveJobFromGraph,
                    SelectWorktreeFromGraph,
                    OpenAgentTerminalById,
                    OpenPowerShellForPath);
            }

            var firstWorktree = _workspaceState.GetWorktreesForJob(scope.JobId).FirstOrDefault();
            Sidebar.SelectedWorktreeId = firstWorktree?.Id;
            StatusMessage = $"Job 스코프 전환: {scope.DisplayName}";
            return;
        }

        Sidebar.SelectedWorktreeId = null;
        StatusMessage = "전체 스코프 — 모든 봇 · 원본 프로젝트 · 전체 Job 현황 표시 중";
    }

    public void SwitchScopeByJobId(string? jobId)
    {
        var option = string.IsNullOrWhiteSpace(jobId)
            ? ScopeOptions.FirstOrDefault(s => s.IsAll)
            : ScopeOptions.FirstOrDefault(s => string.Equals(s.JobId, jobId, StringComparison.OrdinalIgnoreCase));

        if (option is not null)
        {
            _ = ApplyScopeAsync(option);
        }
    }

    public void Shutdown()
    {
        Workspace.CloseAll();
    }

    private void RebuildScopeOptions()
    {
        var currentJobId = SelectedScope?.JobId;
        ScopeOptions.Clear();
        ScopeOptions.Add(JobScopeOption.All);

        foreach (var job in _workspaceState.GetJobs())
        {
            ScopeOptions.Add(new JobScopeOption(job.Id, job.Title, false, job.Id));
        }

        _suppressScopeChange = true;
        SelectedScope = ScopeOptions.FirstOrDefault(s => s.JobId == currentJobId)
            ?? ScopeOptions.FirstOrDefault();
        _suppressScopeChange = false;
    }

    private void OnBotClicked(object? sender, BotModel bot)
    {
        OpenAgentTerminal(bot);
    }

    private void OnProjectClicked(object? sender, ProjectModel project)
    {
        _ = Inspector.LoadProjectAsync(project);
        OpenPowerShellForPath(project.RootPath, project.Name);
        StatusMessage = $"프로젝트 선택: {project.Name}";
    }

    private void OnWorktreeClicked(object? sender, WorktreeModel worktree)
    {
        _ = Inspector.LoadWorktreeAsync(worktree);
        OpenPowerShellForPath(worktree.Path, worktree.Name);
        StatusMessage = $"워크트리 선택: {worktree.Name} ({worktree.BranchName})";
    }

    private void OnJobScopeRequested(object? sender, string jobId)
    {
        SwitchScopeByJobId(jobId);
    }

    private void OnFileOpenRequested(object? sender, (FileTreeNode Node, string Content) args)
    {
        Workspace.OpenOrFocusFile(args.Node, args.Content);
        StatusMessage = $"파일 열기: {args.Node.RelativePath}";
    }

    private void OnDiffOpenRequested(object? sender, (GitFileChange Change, DiffDocument Diff) args)
    {
        Workspace.OpenOrFocusDiff(args.Change, args.Diff);
        StatusMessage = $"Git Diff 열기: {args.Change.RelativePath}";
    }

    private void ApproveJobFromGraph(string jobId)
    {
        if (_workspaceState.ApproveJob(jobId))
        {
            StatusMessage = "승인 대기 항목을 승인했습니다. 그래프와 상태가 즉시 반영되었습니다.";
        }
    }

    private void SelectWorktreeFromGraph(string worktreeId)
    {
        var wt = _workspaceState.GetWorktree(worktreeId);
        if (wt is null)
        {
            return;
        }

        Sidebar.SelectedWorktreeId = wt.Id;
        _ = Inspector.LoadWorktreeAsync(wt);
        StatusMessage = $"그래프에서 워크트리 선택: {wt.Name}";
    }

    private void OpenAgentTerminalById(string botId)
    {
        var bot = _workspaceState.GetBot(botId);
        if (bot is not null)
        {
            OpenAgentTerminal(bot);
        }
    }

    private void OpenAgentTerminal(BotModel bot)
    {
        var projects = _workspaceState.GetAllProjects();
        var defaultDir = projects.FirstOrDefault(p => p.IsRealPath)?.RootPath
            ?? Directory.GetCurrentDirectory();

        Workspace.OpenOrFocusAgentTerminal(bot, projects, defaultDir);
        StatusMessage = $"에이전트 터미널 열기: {bot.Name} ({bot.AgentBadge})";
    }

    private void OpenPowerShellForPath(string path, string label)
    {
        var effectivePath = Directory.Exists(path)
            ? path
            : _workspaceState.GetAllProjects().FirstOrDefault(p => p.IsRealPath)?.RootPath
              ?? Directory.GetCurrentDirectory();

        Workspace.OpenOrFocusPowerShell(effectivePath, label);
    }

    private void OnWorkspaceStateChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            var currentJobId = SelectedScope?.JobId;
            RebuildScopeOptions();
            Sidebar.RefreshForScope(currentJobId);
            Inspector.RefreshJobsList();
            Workspace.RefreshOpenJobGraphs(id => _workspaceState.BuildJobGraph(id));
        });
    }

    private void OnLocalApiReady(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(UpdateLocalApiStatus);
    }

    private void UpdateLocalApiStatus()
    {
        LocalApiStatus = _localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? $"로컬 API 활성 · {_localApiInfo.BaseUrl}"
            : "로컬 API 대기 중";
    }
}
