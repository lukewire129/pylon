using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Notifications;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private readonly IThemeService _themeService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IFileSystemService _fileSystem;
    private bool _suppressScopeChange;
    private bool _isInitialized;
    private bool _isShuttingDown;

    public LeftSidebarViewModel Sidebar { get; }
    public WorkspaceTabsViewModel Workspace { get; }
    public RightInspectorViewModel Inspector { get; }
    public BotNotificationsViewModel Notifications { get; }

    public ObservableCollection<TicketScopeOption> ScopeOptions { get; } = [];

    [ObservableProperty]
    private TicketScopeOption? _selectedScope;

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
        BotNotificationsViewModel? notifications = null,
        IBotHarnessService? botHarnessService = null,
        IFileSystemService? fileSystem = null)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;
        _themeService = themeService ?? new ThemeService();
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _fileSystem = fileSystem ?? new FileSystemService();

        Sidebar = sidebar;
        Workspace = workspace;
        Inspector = inspector;
        Notifications = notifications ?? new BotNotificationsViewModel(workspaceState, localApiInfo, dispatcher);

        if (_workspaceState.InitialUiState is { } savedUi)
        {
            _themeService.SetTheme(savedUi.ThemeMode);
        }

        _isDarkTheme = _themeService.IsDarkTheme;

        Sidebar.BotClicked += OnBotClicked;
        Sidebar.BotHarnessFileRequested += OnBotHarnessFileRequested;
        Sidebar.ProjectClicked += OnProjectClicked;
        Sidebar.WorktreeClicked += OnWorktreeClicked;
        Sidebar.StatusNotice += (_, msg) => StatusMessage = msg;

        Inspector.TicketScopeRequested += OnTicketScopeRequested;
        Inspector.FileOpenRequested += OnFileOpenRequested;
        Inspector.DiffOpenRequested += OnDiffOpenRequested;
        Inspector.StatusNotice += (_, msg) => StatusMessage = msg;

        Workspace.FileSaved += OnWorkspaceFileSaved;
        Workspace.TabsChanged += OnWorkspaceTabsChanged;
        Workspace.BotWorkingDirectoryChanged += OnBotWorkingDirectoryChanged;
        Notifications.StatusNotice += (_, msg) => StatusMessage = msg;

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
                  ?? ScopeOptions.FirstOrDefault(s => s.TicketId == SampleWorkspaceSeed.Ticket1Id)
                  ?? ScopeOptions.FirstOrDefault(s => !s.IsAll)
                  ?? ScopeOptions.FirstOrDefault();
        }
        else
        {
            target = ScopeOptions.FirstOrDefault(s => s.TicketId == SampleWorkspaceSeed.Ticket1Id)
                ?? ScopeOptions.FirstOrDefault(s => !s.IsAll)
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
                    OpenPowerShellForPath);
            }

            var firstWorktree = _workspaceState.GetWorktreesForTicket(scope.TicketId).FirstOrDefault();
            Sidebar.SelectedWorktreeId = firstWorktree?.Id;
            StatusMessage = $"티켓 스코프 전환: {scope.DisplayName}";
            PersistAppState();
            return;
        }

        Sidebar.SelectedWorktreeId = null;
        StatusMessage = "전체 스코프 — 모든 봇 · 프로젝트 그룹 · 전체 티켓 현황 표시 중";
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
        Workspace.PersistAllBotSessions();
        PersistAppState(force: true);
        Workspace.CloseAll();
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
                        OpenAgentTerminal(bot);
                    }

                    break;

                case PersistedTabKind.PowerShellTerminal when !string.IsNullOrWhiteSpace(entry.WorkingDirectory):
                    if (Directory.Exists(entry.WorkingDirectory))
                    {
                        OpenPowerShellForPath(entry.WorkingDirectory, entry.Label ?? entry.Title);
                    }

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
        OpenAgentTerminal(bot);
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

            var content = await _fileSystem.ReadFileContentAsync(node);
            Workspace.OpenOrFocusFile(node, content);
            StatusMessage = $"봇 하네스 파일 열기: {args.Bot.Name} · {args.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"하네스 파일을 열지 못했습니다: {ex.Message}";
        }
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

    private void OnTicketScopeRequested(object? sender, string ticketId)
    {
        SwitchScopeByTicketId(ticketId);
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

    private void OnWorkspaceFileSaved(object? sender, string filePath)
    {
        StatusMessage = $"저장 완료: {Path.GetFileName(filePath)}";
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

        Sidebar.SelectedWorktreeId = wt.Id;
        _ = Inspector.LoadWorktreeAsync(wt);
        StatusMessage = $"티켓 그래프에서 워크트리 선택: {wt.Name}";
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

        var tab = Workspace.OpenOrFocusAgentTerminal(bot, projects, defaultDir);
        _workspaceState.UpdateBotLastWorkingDirectory(bot.Id, tab.WorkingDirectory);
        StatusMessage = $"에이전트 터미널 열기: {bot.Name} ({bot.AgentBadge})";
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
            Inspector.RefreshTicketsList();
            Inspector.RefreshActiveWorktreeMetadata();
            Workspace.RefreshOpenTicketGraphs(id => _workspaceState.BuildTicketGraph(id));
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

    private void UpdateLocalApiStatus()
    {
        LocalApiStatus = _localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? $"로컬 API 활성 · {_localApiInfo.BaseUrl}"
            : "로컬 API 대기 중";
    }
}
