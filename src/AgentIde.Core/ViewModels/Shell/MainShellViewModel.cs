using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : ObservableObject
{
    private const int InspectorShutdownWaitTimeoutMs = 1500;

    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private readonly IThemeService _themeService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IFileSystemService _fileSystem;
    private readonly IWorktreeAgentRunner? _worktreeAgentRunner;
    private bool _suppressScopeChange;
    private bool _isInitialized;
    private bool _isShuttingDown;

    public LeftSidebarViewModel Sidebar { get; }
    public WorkspaceTabsViewModel Workspace { get; }
    public RightInspectorViewModel Inspector { get; }

    public ObservableCollection<TicketScopeOption> ScopeOptions { get; } = [];
    public ObservableCollection<TicketOpenProjectSummary> ActiveTicketOpenProjects { get; } = [];

    [ObservableProperty]
    private TicketScopeOption? _selectedScope;

    [ObservableProperty]
    private bool _isTicketScopeActive;

    [ObservableProperty]
    private bool _hasNoActiveTicketOpenProjects;

    [ObservableProperty]
    private string _activeTicketOpenProjectsSummary = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "준비 완료";

    [ObservableProperty]
    private string _localApiStatus = "로컬 API 시작 중...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeToggleLabel))]
    [NotifyPropertyChangedFor(nameof(ThemeToggleTooltip))]
    private bool _isDarkTheme;

    public AppThemeMode CurrentTheme => _themeService.CurrentTheme;
    public string ThemeToggleLabel => IsDarkTheme ? "라이트" : "다크";
    public string ThemeToggleTooltip => IsDarkTheme ? "라이트 테마로 전환" : "다크 테마로 전환";

    public MainShellViewModel(
        IWorkspaceStateService workspaceState,
        ILocalApiInfo localApiInfo,
        IUiDispatcher dispatcher,
        LeftSidebarViewModel sidebar,
        WorkspaceTabsViewModel workspace,
        RightInspectorViewModel inspector,
        IThemeService? themeService = null,
        IBotHarnessService? botHarnessService = null,
        IFileSystemService? fileSystem = null,
        IWorktreeAgentRunner? worktreeAgentRunner = null)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;
        _themeService = themeService ?? new ThemeService();
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _fileSystem = fileSystem ?? new FileSystemService();
        _worktreeAgentRunner = worktreeAgentRunner;

        Sidebar = sidebar;
        Workspace = workspace;
        Inspector = inspector;

        if (_workspaceState.InitialUiState is { } savedUi)
        {
            _themeService.SetTheme(savedUi.ThemeMode);
        }

        _isDarkTheme = _themeService.IsDarkTheme;

        Sidebar.BotClicked += OnBotClicked;
        Sidebar.BotHarnessFileRequested += OnBotHarnessFileRequested;
        Sidebar.WorkflowProcessRequested += OnWorkflowProcessRequested;
        Sidebar.ProjectClicked += OnProjectClicked;
        Sidebar.WorktreeClicked += OnWorktreeClicked;
        Sidebar.BranchCreated += OnBranchCreated;
        Sidebar.StatusNotice += (_, msg) => StatusMessage = msg;

        Inspector.TicketScopeRequested += OnTicketScopeRequested;
        Inspector.TicketOpenProjectSelected += OnTicketOpenProjectSelected;
        Inspector.FileOpenRequested += OnFileOpenRequested;
        Inspector.DiffOpenRequested += OnDiffOpenRequested;
        Inspector.BotHarnessDocumentRequested += OnBotHarnessFileRequested;
        Inspector.BotHarnessFileNodeOpened += OnBotHarnessFileNodeOpened;
        Inspector.WorkflowProcessRequested += OnWorkflowProcessRequested;
        Inspector.BotTerminalFocusRequested += OnBotTerminalFocusRequested;
        Inspector.BotTicketSelected += OnBotTicketSelected;
        Inspector.BotWorktreeSelected += OnBotWorktreeSelected;
        Inspector.BotWorktreeLaunchRequested += OnBotWorktreeLaunchRequested;
        Inspector.WorktreeResumeTerminalRequested += OnWorktreeResumeTerminalRequested;
        Inspector.WorktreeRunCancelRequested += OnWorktreeRunCancelRequested;
        Inspector.StatusNotice += (_, msg) => StatusMessage = msg;

        Workspace.FileSaved += OnWorkspaceFileSaved;
        Workspace.TabsChanged += OnWorkspaceTabsChanged;
        Workspace.BotWorkingDirectoryChanged += OnBotWorkingDirectoryChanged;

        _workspaceState.StateChanged += OnWorkspaceStateChanged;
        _localApiInfo.Ready += OnLocalApiReady;
        _themeService.ThemeChanged += OnThemeChanged;

        RebuildScopeOptions();
        UpdateLocalApiStatus();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        _themeService.ToggleTheme();
    }

    [RelayCommand]
    public void OpenWorkflowProcess()
    {
        Workspace.OpenOrFocusWorkflowProcess(
            _workspaceState,
            botId =>
            {
                var bot = _workspaceState.GetBot(botId);
                if (bot is not null)
                {
                    OnBotClicked(this, bot);
                }
            },
            () =>
            {
                var chief = _workspaceState.GetChiefBot();
                OnBotHarnessFileRequested(this, (chief, BotHarnessService.WorkflowFileName));
            },
            msg => StatusMessage = msg);
        StatusMessage = "업무 프로세스(위임 규칙) 탭 열기";
    }

    [RelayCommand]
    private void OpenChiefTerminal()
    {
        var chief = _workspaceState.GetChiefBot();
        OnBotClicked(this, chief);
    }

    [RelayCommand]
    private void SelectTicketOpenProject(TicketOpenProjectSummary? summary)
    {
        if (summary is null)
        {
            return;
        }

        FocusTicketProject(summary.ProjectId);
    }

    public async Task InitializeAsync(string? initialTicketId = null)
    {
        var savedUi = initialTicketId is null ? _workspaceState.InitialUiState : null;

        TicketScopeOption? target;
        if (initialTicketId is not null)
        {
            target = ScopeOptions.FirstOrDefault(s => s.TicketId == initialTicketId)
                ?? ScopeOptions.FirstOrDefault();
        }
        else if (savedUi is not null)
        {
            target = savedUi.IsAllScope
                ? ScopeOptions.FirstOrDefault(s => s.IsAll)
                : ScopeOptions.FirstOrDefault(s => string.Equals(s.TicketId, savedUi.LastSelectedTicketId, StringComparison.OrdinalIgnoreCase))
                  ?? ScopeOptions.FirstOrDefault(s => s.IsAll)
                  ?? ScopeOptions.FirstOrDefault();
        }
        else
        {
            target = ScopeOptions.FirstOrDefault(s => s.IsAll)
                ?? ScopeOptions.FirstOrDefault();
        }

        if (target is not null)
        {
            await ApplyScopeAsync(target);
        }

        if (savedUi is not null && savedUi.OpenTabs.Count > 0)
        {
            RestoreOpenTabs(savedUi);
        }

        if (SelectedScope?.IsAll == true && Workspace.Tabs.Count == 0)
        {
            var chief = _workspaceState.GetChiefBot();
            OpenAgentTerminal(chief);
            StatusMessage = $"기본 대화 창구({chief.Name}) 준비 완료";
        }

        _isInitialized = true;
        PersistAppState();
    }

    partial void OnSelectedScopeChanged(TicketScopeOption? value)
    {
        if (_suppressScopeChange || value is null)
        {
            return;
        }

        _ = ApplyScopeAsync(value);
    }

    public async Task ApplyScopeAsync(TicketScopeOption scope)
    {
        _suppressScopeChange = true;
        SelectedScope = scope;
        _suppressScopeChange = false;

        Sidebar.RefreshForScope(scope.TicketId);
        RefreshActiveTicketOpenProjects(scope.TicketId);
        await Inspector.SetScopeAsync(scope.TicketId);

        if (!scope.IsAll && !string.IsNullOrWhiteSpace(scope.TicketId))
        {
            var snapshot = _workspaceState.BuildTicketGraph(scope.TicketId);
            if (snapshot is not null)
            {
                Workspace.OpenOrFocusTicketGraph(
                    snapshot,
                    ApproveTicketFromGraph,
                    SelectWorktreeFromGraph,
                    OpenAgentTerminalById,
                    OpenPowerShellForPath,
                    ResumeWorktreeInTerminal);
            }

            var firstWorktree = _workspaceState.GetWorktreesForTicket(scope.TicketId).FirstOrDefault();
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedWorktreeId = firstWorktree?.Id;
            StatusMessage = $"티켓 스코프 전환: {scope.DisplayName} ({ActiveTicketOpenProjectsSummary})";
            PersistAppState();
            return;
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = null;
        if (Workspace.Tabs.Count == 0)
        {
            OpenAgentTerminal(_workspaceState.GetChiefBot());
        }

        StatusMessage = "전체 스코프 — 메인 비서 기본 창구 · 전문 봇 · 프로젝트 그룹 · 전체 티켓 현황";
        PersistAppState();
    }

    public void SwitchScopeByTicketId(string? ticketId)
    {
        var option = string.IsNullOrWhiteSpace(ticketId)
            ? ScopeOptions.FirstOrDefault(s => s.IsAll)
            : ScopeOptions.FirstOrDefault(s => string.Equals(s.TicketId, ticketId, StringComparison.OrdinalIgnoreCase));

        if (option is not null)
        {
            _ = ApplyScopeAsync(option);
        }
    }

    public void Shutdown()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _worktreeAgentRunner?.CancelAllRuns(InspectorShutdownWaitTimeoutMs);
        Workspace.PersistAllBotSessions();
        PersistAppState(force: true);
        Workspace.CloseAll();
        Inspector.CancelPendingOperations(InspectorShutdownWaitTimeoutMs);
    }

    public void PersistAppState(bool force = false)
    {
        if (!force && (!_isInitialized || _isShuttingDown))
        {
            return;
        }

        try
        {
            var uiState = new AppUiState(
                _themeService.CurrentTheme,
                SelectedScope?.TicketId,
                SelectedScope?.IsAll ?? false,
                Workspace.CapturePersistedTabs(),
                Workspace.ActiveTab?.TabKey);

            _workspaceState.PersistState(uiState);
        }
        catch
        {
            // Keep UI resilient even if persistence encounters a transient I/O error.
        }
    }

    private void RestoreOpenTabs(AppUiState savedUi)
    {
        foreach (var entry in savedUi.OpenTabs)
        {
            switch (entry.Kind)
            {
                case PersistedTabKind.AgentTerminal when !string.IsNullOrWhiteSpace(entry.BotId):
                    var bot = _workspaceState.GetBot(entry.BotId);
                    if (bot is not null)
                    {
                        var worktreeId = ExtractWorktreeIdFromTabKey(entry.TabKey);
                        var worktree = string.IsNullOrWhiteSpace(worktreeId)
                            ? null
                            : _workspaceState.GetWorktree(worktreeId);
                        OpenAgentTerminal(bot, worktree);
                    }

                    break;

                case PersistedTabKind.PowerShellTerminal when !string.IsNullOrWhiteSpace(entry.WorkingDirectory):
                    if (Directory.Exists(entry.WorkingDirectory))
                    {
                        OpenPowerShellForPath(entry.WorkingDirectory, entry.Label ?? entry.Title);
                    }

                    break;

                case PersistedTabKind.WorkflowProcess:
                    OpenWorkflowProcess();
                    break;
            }
        }

        Workspace.FocusTabByKey(savedUi.ActiveTabKey);
    }

    private void RebuildScopeOptions()
    {
        var currentTicketId = SelectedScope?.TicketId;
        ScopeOptions.Clear();
        ScopeOptions.Add(TicketScopeOption.All);

        foreach (var ticket in _workspaceState.GetTickets())
        {
            ScopeOptions.Add(new TicketScopeOption(ticket.Id, ticket.Title, false, ticket.Id));
        }

        _suppressScopeChange = true;
        SelectedScope = ScopeOptions.FirstOrDefault(s => s.TicketId == currentTicketId)
            ?? ScopeOptions.FirstOrDefault();
        _suppressScopeChange = false;
    }

    private void OnBotClicked(object? sender, BotModel bot)
    {
        Sidebar.SelectedBotId = bot.Id;
        Sidebar.SelectedWorktreeId = null;
        OpenAgentTerminal(bot);
        _ = Inspector.LoadBotAsync(bot);
    }

    private async void OnBotHarnessFileRequested(object? sender, (BotModel Bot, string FileName) args)
    {
        try
        {
            var filePath = _botHarnessService.EnsureHarnessFile(args.Bot, args.FileName);
            var node = new FileTreeNode
            {
                Name = $"{args.Bot.Name}/{args.FileName}",
                FullPath = filePath,
                RelativePath = args.FileName,
                IsDirectory = false,
                IsVirtual = false,
                Extension = Path.GetExtension(args.FileName),
                WorktreeId = $"harness:{args.Bot.Id}"
            };

            var readResult = await _fileSystem.ReadFileAsync(node);
            Workspace.OpenOrFocusFile(node, readResult.Content, readResult.IsReadOnly, readResult.ReadOnlyReason);
            StatusMessage = $"봇 하네스 파일 열기: {args.Bot.Name} · {args.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"하네스 파일을 열지 못했습니다: {ex.Message}";
        }
    }

    private void OnProjectClicked(object? sender, ProjectModel project)
    {
        Sidebar.SelectedBotId = null;
        _ = Inspector.LoadProjectAsync(project);
        OpenPowerShellForPath(project.RootPath, project.Name);
        StatusMessage = $"프로젝트 선택: {project.Name}";
    }

    private void OnWorktreeClicked(object? sender, WorktreeModel worktree)
    {
        Sidebar.SelectedBotId = null;
        _ = Inspector.LoadWorktreeAsync(worktree);
        OpenPowerShellForPath(worktree.Path, worktree.Name);
        StatusMessage = $"워크트리 선택: {worktree.Name} ({worktree.BranchName})";
    }

    private void OnBranchCreated(object? sender, (ProjectModel Project, string BranchName, bool CheckedOut) args)
    {
        Inspector.RefreshActiveState();
        _ = Inspector.RefreshCurrentTargetAsync();
        StatusMessage = args.CheckedOut
            ? $"브랜치 '{args.BranchName}' 생성 및 전환 완료 ({args.Project.Name})"
            : $"브랜치 '{args.BranchName}' 생성 완료 ({args.Project.Name})";
    }

    private void OnBotTerminalFocusRequested(object? sender, BotModel bot)
    {
        OpenAgentTerminal(bot);
    }

    private void OnBotTicketSelected(object? sender, TicketModel ticket)
    {
        SwitchScopeByTicketId(ticket.Id);
    }

    private void OnBotWorktreeSelected(object? sender, WorktreeModel worktree)
    {
        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = worktree.Id;
        _ = Inspector.LoadWorktreeAsync(worktree);
        StatusMessage = $"워크트리 선택: {worktree.Name} ({worktree.BranchName})";
    }

    private void OnBotWorktreeLaunchRequested(object? sender, (BotModel Bot, WorktreeModel Worktree) args)
    {
        OpenAgentTerminal(args.Bot, args.Worktree);
    }

    private void OnWorktreeResumeTerminalRequested(object? sender, string worktreeId)
    {
        ResumeWorktreeInTerminal(worktreeId);
    }

    private void OnWorktreeRunCancelRequested(object? sender, string worktreeId)
    {
        if (_worktreeAgentRunner?.CancelRun(worktreeId) == true)
        {
            StatusMessage = "워크트리 에이전트 실행 중지를 요청했습니다.";
        }
    }

    public void ResumeWorktreeInTerminal(string worktreeId)
    {
        var worktree = _workspaceState.GetWorktree(worktreeId);
        if (worktree is null)
        {
            return;
        }

        var bot = !string.IsNullOrWhiteSpace(worktree.AssignedBotId)
            ? _workspaceState.GetBot(worktree.AssignedBotId)
            : null;
        var agentType = worktree.RunAgentType ?? bot?.AgentType ?? AgentType.Claude;
        var projects = _workspaceState.GetAllProjects();
        var projectRoot = _workspaceState.GetProject(worktree.ProjectId)?.RootPath;
        var fallbackDir = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : (projects.FirstOrDefault(p => p.IsRealPath)?.RootPath ?? Directory.GetCurrentDirectory());

        var tab = Workspace.OpenOrFocusWorktreeResumeTerminal(
            worktree,
            agentType,
            bot,
            projects,
            fallbackDir);

        var sessionNote = !string.IsNullOrWhiteSpace(worktree.RunSessionId)
            ? $"세션 {worktree.RunSessionId}"
            : "최근 세션 이어하기";
        StatusMessage = $"터미널에서 이어하기: {worktree.Name} ({tab.AgentLaunchCommand ?? "PowerShell"} · {sessionNote})";
    }

    private void OnTicketScopeRequested(object? sender, string ticketId)
    {
        SwitchScopeByTicketId(ticketId);
    }

    private void OnFileOpenRequested(object? sender, (FileTreeNode Node, FileReadResult ReadResult) args)
    {
        Workspace.OpenOrFocusFile(
            args.Node,
            args.ReadResult.Content,
            args.ReadResult.IsReadOnly,
            args.ReadResult.ReadOnlyReason);
        StatusMessage = $"파일 열기: {args.Node.RelativePath}";
    }

    private void OnDiffOpenRequested(object? sender, (GitFileChange Change, DiffDocument Diff) args)
    {
        Workspace.OpenOrFocusDiff(args.Change, args.Diff);
        StatusMessage = $"Git Diff 열기: {args.Change.RelativePath}";
    }

    private void OnWorkflowProcessRequested(object? sender, EventArgs e)
    {
        OpenWorkflowProcess();
    }

    private void OnBotHarnessFileNodeOpened(object? sender, (BotModel Bot, HarnessTreeNode Node, FileReadResult ReadResult) args)
    {
        var fileTreeNode = new FileTreeNode
        {
            Name = $"{args.Bot.Name}/{args.Node.RelativePath}",
            FullPath = args.Node.FullPath,
            RelativePath = args.Node.RelativePath,
            IsDirectory = false,
            IsVirtual = false,
            Extension = args.Node.Extension,
            WorktreeId = $"harness:{args.Bot.Id}"
        };

        Workspace.OpenOrFocusFile(
            fileTreeNode,
            args.ReadResult.Content,
            args.ReadResult.IsReadOnly,
            args.ReadResult.ReadOnlyReason);
        StatusMessage = $"봇 하네스 파일 열기: {args.Bot.Name} · {args.Node.RelativePath}";
    }

    private void OnTicketOpenProjectSelected(object? sender, string projectId)
    {
        FocusTicketProject(projectId);
    }

    private void FocusTicketProject(string projectId)
    {
        var project = _workspaceState.GetProject(projectId);
        if (project is null)
        {
            return;
        }

        var currentTicketId = SelectedScope?.TicketId;
        if (!string.IsNullOrWhiteSpace(currentTicketId))
        {
            var firstWorktree = _workspaceState.GetWorktreesForTicket(currentTicketId)
                .FirstOrDefault(w => string.Equals(w.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
            if (firstWorktree is not null)
            {
                Sidebar.SelectedBotId = null;
                Sidebar.SelectedWorktreeId = firstWorktree.Id;
                _ = Inspector.LoadWorktreeAsync(firstWorktree);
                StatusMessage = $"열린 프로젝트 선택: {project.Name} → {firstWorktree.Name} ({firstWorktree.BranchName})";
                return;
            }
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = null;
        _ = Inspector.LoadProjectAsync(project);
        StatusMessage = $"열린 프로젝트 선택: {project.Name}";
    }

    private void RefreshActiveTicketOpenProjects(string? ticketId)
    {
        ActiveTicketOpenProjects.Clear();
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            IsTicketScopeActive = false;
            HasNoActiveTicketOpenProjects = false;
            ActiveTicketOpenProjectsSummary = string.Empty;
            return;
        }

        IsTicketScopeActive = true;
        var summaries = _workspaceState.GetOpenProjectsForTicket(ticketId);
        foreach (var summary in summaries)
        {
            ActiveTicketOpenProjects.Add(summary);
        }

        HasNoActiveTicketOpenProjects = ActiveTicketOpenProjects.Count == 0;
        var wtTotal = ActiveTicketOpenProjects.Sum(p => p.OpenWorktreeCount);
        ActiveTicketOpenProjectsSummary = ActiveTicketOpenProjects.Count == 0
            ? "열린 프로젝트 없음"
            : $"열린 프로젝트 {ActiveTicketOpenProjects.Count} · 워크트리 {wtTotal}";
    }

    private void OnWorkspaceFileSaved(object? sender, string filePath)
    {
        StatusMessage = $"저장 완료: {Path.GetFileName(filePath)}";
        if (Inspector.IsBotTarget)
        {
            Inspector.RefreshBotInspectorCommand.Execute(null);
            return;
        }

        _ = Inspector.RefreshCurrentTargetAsync();
    }

    private void ApproveTicketFromGraph(string ticketId)
    {
        if (_workspaceState.ApproveTicket(ticketId))
        {
            StatusMessage = "승인 대기 항목을 승인했습니다. 티켓 그래프와 상태가 즉시 반영되었습니다.";
        }
    }

    private void SelectWorktreeFromGraph(string worktreeId)
    {
        var wt = _workspaceState.GetWorktree(worktreeId);
        if (wt is null)
        {
            return;
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = wt.Id;
        _ = Inspector.LoadWorktreeAsync(wt);
        StatusMessage = $"티켓 그래프에서 워크트리 선택: {wt.Name}";
    }

    public void OpenAgentTerminalById(string botId, string? worktreeId = null)
    {
        var bot = _workspaceState.GetBot(botId);
        if (bot is null)
        {
            return;
        }

        var worktree = string.IsNullOrWhiteSpace(worktreeId)
            ? null
            : _workspaceState.GetWorktree(worktreeId);
        OpenAgentTerminal(bot, worktree);
    }

    public void OpenAgentTerminal(BotModel bot, WorktreeModel? worktree = null)
    {
        var projects = _workspaceState.GetAllProjects();
        var defaultDir = projects.FirstOrDefault(p => p.IsRealPath)?.RootPath
            ?? Directory.GetCurrentDirectory();

        var tab = Workspace.OpenOrFocusAgentTerminal(bot, projects, defaultDir, worktree);
        if (worktree is null)
        {
            _workspaceState.UpdateBotLastWorkingDirectory(bot.Id, tab.WorkingDirectory);
            StatusMessage = $"에이전트 터미널 열기: {bot.Name} ({bot.AgentBadge})";
            return;
        }

        StatusMessage = $"워크트리 에이전트 터미널 열기: {bot.Name} @ {worktree.Name} ({worktree.BranchName})";
    }

    private void OnWorkspaceTabsChanged(object? sender, EventArgs e)
    {
        PersistAppState();
    }

    private void OnBotWorkingDirectoryChanged(object? sender, (string BotId, string WorkingDirectory) args)
    {
        _workspaceState.UpdateBotLastWorkingDirectory(args.BotId, args.WorkingDirectory);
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
            var currentTicketId = SelectedScope?.TicketId;
            RebuildScopeOptions();
            Sidebar.RefreshForScope(currentTicketId);
            RefreshActiveTicketOpenProjects(currentTicketId);
            Inspector.RefreshTicketsList();
            Inspector.RefreshActiveState();
            Workspace.RefreshOpenTicketGraphs(id => _workspaceState.BuildTicketGraph(id));
            Workspace.RefreshOpenWorkflowTabs();
            PersistAppState();
        });
    }

    private void OnLocalApiReady(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(UpdateLocalApiStatus);
    }

    private void OnThemeChanged(object? sender, AppThemeMode theme)
    {
        _dispatcher.Invoke(() =>
        {
            IsDarkTheme = theme == AppThemeMode.Dark;
            StatusMessage = theme == AppThemeMode.Dark
                ? "다크 테마로 전환했습니다."
                : "라이트 테마로 전환했습니다.";
            PersistAppState();
        });
    }

    private static string? ExtractWorktreeIdFromTabKey(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return null;
        }

        var separatorIndex = tabKey.IndexOf('@');
        if (separatorIndex < 0 || separatorIndex >= tabKey.Length - 1)
        {
            return null;
        }

        return tabKey[(separatorIndex + 1)..].Trim();
    }

    private void UpdateLocalApiStatus()
    {
        LocalApiStatus = _localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? $"로컬 API 활성 · {_localApiInfo.BaseUrl}"
            : "로컬 API 대기 중";
    }
}
