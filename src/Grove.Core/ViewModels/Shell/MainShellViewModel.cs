using System.Collections.ObjectModel;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.Core.Workers;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Grove.Core.ViewModels.Shell;

public sealed partial class QuickTicketProjectOption : ObservableObject
{
    public string ProjectId { get; }
    public string ProjectName { get; }
    public string RootPath { get; }

    [ObservableProperty]
    private bool _isSelected;

    public QuickTicketProjectOption(string projectId, string projectName, string rootPath)
    {
        ProjectId = projectId;
        ProjectName = projectName;
        RootPath = rootPath;
    }
}

public sealed partial class MainShellViewModel : ObservableObject
{
    private const int InspectorShutdownWaitTimeoutMs = 1500;

    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private readonly IThemeService _themeService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IFileSystemService _fileSystem;
    private readonly IGitService _gitService;
    private readonly IWorktreeContextService _worktreeContextService;
    private readonly IGrovePluginInstallerService _pluginInstaller;
    private readonly IAgentQuotaService _agentQuotaService;
    private readonly IGitHeadWatcherService _gitHeadWatcher;
    private readonly bool _autoRefreshQuotasOnInit;
    private readonly Func<string, string, CancellationToken, Task<WorktreeSetupRunResult>> _verifyCommandRunner;
    private readonly object _stateChangeUiSync = new();
    private bool _suppressScopeChange;
    private bool _isInitialized;
    private bool _isShuttingDown;
    private readonly CancellationTokenSource _daemonAgentPollCts = new();
    private int _daemonAgentPollStarted;

    public Func<string, string, bool>? ConfirmForceRemoveWorktree { get; set; }

    /// <summary>Reopen the workspace last viewed in this app or the TUI on startup (set by the real window only).</summary>
    public bool RestoreLastViewedWorkspaceOnStart { get; set; }

    /// <summary>Yes/No question (title, message) for cleaning up a workspace whose last card was closed.</summary>
    public Func<string, string, bool>? ConfirmWorkspaceCleanup { get; set; }

    /// <summary>Informational notice (title, message), e.g. cleanup refused because of unsaved work.</summary>
    public Action<string, string>? NotifyWorkspaceCleanup { get; set; }

    public LeftSidebarViewModel Sidebar { get; }
    public WorkspaceTabsViewModel Workspace { get; }
    public RightInspectorViewModel Inspector { get; }

    public ObservableCollection<TicketScopeOption> ScopeOptions { get; } = [];
    public ObservableCollection<TicketOpenProjectSummary> ActiveTicketOpenProjects { get; } = [];
    public ObservableCollection<QuickTicketProjectOption> QuickNewTicketProjects { get; } = [];
    public ObservableCollection<GrovePluginTargetStatus> PluginStatuses { get; } = [];
    public ObservableCollection<AgentUsageSummary> AgentUsageSummaries { get; } = [];
    public ObservableCollection<AgentQuotaSnapshot> InstalledAgentQuotas { get; } = [];

    [ObservableProperty]
    private bool _hasInstalledAgentQuotas;

    [ObservableProperty]
    private bool _isQuotaPopupOpen;

    [ObservableProperty]
    private bool _isDaemonPopupOpen;

    [ObservableProperty]
    private bool _isPrefixModeActive;

    [ObservableProperty]
    private bool _isShortcutHelpOpen;

    [ObservableProperty]
    private bool _isLeftSidebarVisible = true;

    [ObservableProperty]
    private bool _isRightInspectorVisible = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastClosedAgentSession))]
    private string? _lastClosedAgentLabel;

    private (string WorkingDirectory, string Label, string? ProjectId, string? ResumeCommand, string? SessionId)? _lastClosedAgentInfo;
    public bool HasLastClosedAgentSession => _lastClosedAgentInfo.HasValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DaemonChipText))]
    [NotifyPropertyChangedFor(nameof(DaemonDetailHeader))]
    private bool _isDaemonConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DaemonDetailHeader))]
    private int _daemonPid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DaemonChipText))]
    [NotifyPropertyChangedFor(nameof(DaemonDetailHeader))]
    private int _daemonSessionCount;

    public ObservableCollection<DaemonSessionInfo> DaemonSessions { get; } = [];
    public bool HasDaemonSessions => DaemonSessions.Count > 0;
    public string DaemonChipText => IsDaemonConnected ? $"Daemon · {DaemonSessionCount}" : "Daemon · 꺼짐";
    public string DaemonDetailHeader => IsDaemonConnected
        ? $"실행 중 (PID {DaemonPid} · 세션 {DaemonSessionCount}개)"
        : "실행 중이 아님 (터미널 열면 자동 기동)";

    public event EventHandler? ExitApplicationRequested;

    [ObservableProperty]
    private bool _isRefreshingQuotas;

    [ObservableProperty]
    private bool _isSettingsDialogOpen;

    [ObservableProperty]
    private string? _settingsStatusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTabContextUsage))]
    private string _activeTabContextUsageText = string.Empty;

    [ObservableProperty]
    private string _activeTabContextUsageLevel = "normal";

    public bool HasActiveTabContextUsage => !string.IsNullOrWhiteSpace(ActiveTabContextUsageText);

    [ObservableProperty]
    private bool _isQuickNewTicketDialogOpen;

    [ObservableProperty]
    private string _quickNewTicketName = string.Empty;

    [ObservableProperty]
    private string _quickNewTicketFolderName = string.Empty;

    [ObservableProperty]
    private string? _quickNewTicketError;

    [ObservableProperty]
    private bool _isCreatingQuickTicket;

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
        IGitService? gitService = null,
        Func<string, string, CancellationToken, Task<WorktreeSetupRunResult>>? verifyCommandRunner = null,
        IWorktreeContextService? worktreeContextService = null,
        IGrovePluginInstallerService? pluginInstaller = null,
        IAgentQuotaService? agentQuotaService = null,
        IGitHeadWatcherService? gitHeadWatcher = null)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;
        _themeService = themeService ?? new ThemeService();
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _fileSystem = fileSystem ?? new FileSystemService();
        _gitService = gitService ?? new GitService();
        _worktreeContextService = worktreeContextService ?? new WorktreeContextService();
        _pluginInstaller = pluginInstaller ?? new GrovePluginInstallerService();
        _autoRefreshQuotasOnInit = agentQuotaService is not null;
        _agentQuotaService = agentQuotaService ?? new AgentQuotaService();
        _gitHeadWatcher = gitHeadWatcher ?? new GitHeadWatcherService();
        _verifyCommandRunner = verifyCommandRunner ?? WorktreeBootstrapService.RunSetupCommandAsync;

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
        Sidebar.ProjectTerminalOpenRequested += OnProjectTerminalOpenRequested;
        Sidebar.WorktreeClicked += OnWorktreeClicked;
        Workspace.WorktreeIdForPath = FindWorktreeIdForPath;
        Sidebar.WorktreeCreated += OnWorktreeCreated;
        Sidebar.WorktreeCleanupRequested += (_, wt) => _ = CleanupWorktreeFromMenuAsync(wt);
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
        Inspector.TicketApproveAndDispatchRequested += OnTicketApproveAndDispatchRequested;
        Inspector.TicketCompleteRequested += OnTicketCompleteRequested;
        Inspector.WorktreeCleanupRequested += OnWorktreeCleanupRequested;
        Inspector.VerifyFailureSendToTerminalRequested += OnVerifyFailureSendToTerminalRequested;
        Inspector.PowerShellOpenRequested += OnPowerShellOpenRequested;
        Inspector.StatusNotice += (_, msg) => StatusMessage = msg;

        Workspace.FileSaved += OnWorkspaceFileSaved;
        Workspace.TabsChanged += OnWorkspaceTabsChanged;
        Workspace.TabClosed += OnWorkspaceTabClosed;
        Workspace.TabClosedByUser += (_, tab) => _ = OfferCleanupAfterLastCardClosedAsync(tab);
        Workspace.TabDetached += OnWorkspaceTabDetached;
        Sidebar.AgentActivityKillRequested += OnSidebarAgentActivityKillRequested;
        Workspace.ShellActionRequested += OnWorkspaceShellActionRequested;
        Workspace.TerminalAgentsChanged += (_, _) => SyncLiveTerminalAgentsToSidebar();
        Workspace.DocumentFileDropRequested += OnDocumentFileDropRequested;
        Workspace.BotWorkingDirectoryChanged += OnBotWorkingDirectoryChanged;
        Workspace.WorktreeSessionTitleChanged += OnWorktreeSessionTitleChanged;

        _workspaceState.StateChanged += OnWorkspaceStateChanged;
        _worktreeContextService.UsageChanged += OnUsageChanged;
        _agentQuotaService.QuotasChanged += OnQuotasChanged;
        _gitHeadWatcher.BranchChanged += OnGitHeadBranchChanged;
        Workspace.PropertyChanged += OnWorkspacePropertyChanged;
        _localApiInfo.Ready += OnLocalApiReady;
        _themeService.ThemeChanged += OnThemeChanged;

        RebuildScopeOptions();
        UpdateLocalApiStatus();
        RefreshActiveTabContextUsage();
        SyncInstalledAgentQuotas();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        _themeService.ToggleTheme();
    }

    [RelayCommand]
    public void OpenWorkflowProcess()
    {
        StatusMessage = "봇·업무 프로세스 탭은 제거되었습니다.";
    }

    [RelayCommand]
    private void OpenChiefTerminal()
    {
        var chief = _workspaceState.GetChiefBot();
        OnBotClicked(this, chief);
    }

    [RelayCommand]
    public void ToggleQuotaPopup()
    {
        IsQuotaPopupOpen = !IsQuotaPopupOpen;
        if (IsQuotaPopupOpen)
        {
            _ = _agentQuotaService.RefreshAllAsync(includeCliCommands: false);
            SyncInstalledAgentQuotas();
        }
    }

    [RelayCommand]
    public void ToggleDaemonPopup()
    {
        IsDaemonPopupOpen = !IsDaemonPopupOpen;
        if (IsDaemonPopupOpen)
        {
            _ = RefreshDaemonStatusAsync();
        }
    }

    [RelayCommand]
    public async Task RefreshDaemonStatusAsync()
    {
        var ping = await GroveTerminalDaemonClient.PingAsync(timeoutMs: 300).ConfigureAwait(false);
        var sessions = ping is not null
            ? await GroveTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false)
            : Array.Empty<DaemonSessionInfo>();

        _dispatcher.Invoke(() =>
        {
            IsDaemonConnected = ping is not null;
            DaemonPid = ping?.Pid ?? 0;
            DaemonSessionCount = ping?.SessionCount ?? 0;
            DaemonSessions.Clear();
            foreach (var session in sessions)
            {
                DaemonSessions.Add(session);
            }

            OnPropertyChanged(nameof(HasDaemonSessions));
        });
    }

    [RelayCommand]
    public async Task StopDaemonAsync()
    {
        IsDaemonPopupOpen = false;
        var stopped = await GroveTerminalDaemonClient.StopDaemonAsync(timeoutMs: 1000).ConfigureAwait(false);
        await RefreshDaemonStatusAsync().ConfigureAwait(false);
        _dispatcher.Invoke(() =>
        {
            StatusMessage = stopped ? "터미널 데몬을 중지했습니다." : "실행 중인 터미널 데몬이 없습니다.";
        });
    }

    [RelayCommand]
    public async Task StopDaemonAndExitAsync()
    {
        IsDaemonPopupOpen = false;
        await GroveTerminalDaemonClient.StopDaemonAsync(timeoutMs: 1000).ConfigureAwait(false);
        _dispatcher.Invoke(() =>
        {
            ExitApplicationRequested?.Invoke(this, EventArgs.Empty);
        });
    }

    [RelayCommand]
    public async Task RefreshQuotasAsync()
    {
        if (IsRefreshingQuotas)
        {
            return;
        }

        IsRefreshingQuotas = true;
        try
        {
            await _agentQuotaService.RefreshAllAsync(includeCliCommands: true);
            SyncInstalledAgentQuotas();
            RefreshActiveTabContextUsage();
            StatusMessage = "에이전트 사용량을 갱신했습니다.";
        }
        finally
        {
            IsRefreshingQuotas = false;
        }
    }

    private void OnQuotasChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(SyncInstalledAgentQuotas);
    }

    private void SyncInstalledAgentQuotas()
    {
        InstalledAgentQuotas.Clear();
        foreach (var q in _agentQuotaService.GetInstalledAgentQuotas())
        {
            InstalledAgentQuotas.Add(q);
        }

        HasInstalledAgentQuotas = InstalledAgentQuotas.Count > 0;
    }

    [RelayCommand]
    public void OpenSettings()
    {
        SettingsStatusMessage = null;
        RefreshSettingsStatus();
        IsSettingsDialogOpen = true;
    }

    [RelayCommand]
    public void CloseSettings()
    {
        IsSettingsDialogOpen = false;
    }

    [RelayCommand]
    public void RefreshSettingsStatus()
    {
        PluginStatuses.Clear();
        foreach (var status in _pluginInstaller.GetStatus())
        {
            PluginStatuses.Add(status);
        }

        AgentUsageSummaries.Clear();
        foreach (var summary in _worktreeContextService.GetAgentUsageSummaries())
        {
            AgentUsageSummaries.Add(summary);
        }
    }

    [RelayCommand]
    public void InstallPlugin(string? target)
    {
        var effectiveTarget = string.IsNullOrWhiteSpace(target) ? "all" : target.Trim();
        var results = _pluginInstaller.Install(effectiveTarget);
        RefreshSettingsStatus();
        var okCount = results.Count(r => r.Succeeded);
        if (okCount == results.Count)
        {
            var restarted = Workspace.RestartAllTerminalTabs();
            SettingsStatusMessage = restarted > 0
                ? $"플러그인 설치 완료 ({string.Join(", ", results.Select(r => r.Target))}) · 열린 터미널 {restarted}개 자동 재시작됨"
                : $"플러그인 설치 완료 ({string.Join(", ", results.Select(r => r.Target))})";
        }
        else
        {
            SettingsStatusMessage = string.Join(" / ", results.Select(r => r.Message));
        }

        StatusMessage = SettingsStatusMessage;
    }

    [RelayCommand]
    public void UninstallPlugin(string? target)
    {
        var effectiveTarget = string.IsNullOrWhiteSpace(target) ? "all" : target.Trim();
        var results = _pluginInstaller.Uninstall(effectiveTarget);
        RefreshSettingsStatus();
        SettingsStatusMessage = string.Join(" / ", results.Select(r => r.Message));
        StatusMessage = SettingsStatusMessage;
    }

    [RelayCommand]
    public void RestartAllTerminals()
    {
        var count = Workspace.RestartAllTerminalTabs();
        SettingsStatusMessage = count == 0
            ? "현재 열려 있는 터미널 탭이 없습니다."
            : $"열린 터미널 {count}개를 재시작했습니다.";
        StatusMessage = SettingsStatusMessage;
    }

    private void OnUsageChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            RefreshActiveTabContextUsage();
            if (IsSettingsDialogOpen)
            {
                RefreshSettingsStatus();
            }
        });
    }

    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceTabsViewModel.ActiveTab))
        {
            RefreshActiveTabContextUsage();
        }
    }

    public void RefreshActiveTabContextUsage()
    {
        if (Workspace.ActiveTab is not TerminalTabViewModel term)
        {
            ActiveTabContextUsageText = string.Empty;
            return;
        }

        AgentContextUsage? usage = null;
        if (!string.IsNullOrWhiteSpace(term.WorktreeId))
        {
            usage = _worktreeContextService.GetTargetUsage(term.WorktreeId);
        }

        if (usage is null && !string.IsNullOrWhiteSpace(term.WorkingDirectory))
        {
            var normalizedDir = term.WorkingDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var matchedWt = _workspaceState.GetAllWorktrees().FirstOrDefault(w =>
                !string.IsNullOrWhiteSpace(w.Path) &&
                string.Equals(w.Path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedDir, StringComparison.OrdinalIgnoreCase));
            if (matchedWt is not null)
            {
                usage = _worktreeContextService.GetTargetUsage(matchedWt.Id);
            }
            else
            {
                var matchedProj = _workspaceState.GetAllProjects().FirstOrDefault(p =>
                    !string.IsNullOrWhiteSpace(p.RootPath) &&
                    string.Equals(p.RootPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedDir, StringComparison.OrdinalIgnoreCase));
                if (matchedProj is not null)
                {
                    usage = _worktreeContextService.GetTargetUsage($"proj-{matchedProj.Id}");
                }
            }
        }

        ActiveTabContextUsageText = usage?.CompactDisplayText ?? string.Empty;
        ActiveTabContextUsageLevel = usage switch
        {
            null => "normal",
            { UsagePercent: >= 80 } => "danger",
            { UsagePercent: >= 60 } => "warning",
            _ => "normal"
        };
    }

    [RelayCommand]
    public void OpenCurrentWorkspaceTerminal()
    {
        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) &&
            _workspaceState.GetWorktree(Sidebar.SelectedWorktreeId) is { } wt)
        {
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(wt.Path);
            OpenPowerShellForPath(wt.Path, wt.Name, resumeCmd, resumeId, wt.ProjectId);
            StatusMessage = $"터미널 열기: {wt.Name}";
            return;
        }

        var project = !string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId)
            ? _workspaceState.GetProject(Sidebar.SelectedProjectId)
            : (!string.IsNullOrWhiteSpace(Workspace.ActiveProjectId)
                ? _workspaceState.GetProject(Workspace.ActiveProjectId)
                : _workspaceState.GetAllProjects().FirstOrDefault());

        if (project is not null)
        {
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(project.RootPath);
            OpenPowerShellForPath(project.RootPath, project.Name, resumeCmd, resumeId, project.Id);
            StatusMessage = $"터미널 열기: {project.Name}";
            return;
        }

        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        OpenPowerShellForPath(fallback, "PowerShell");
        StatusMessage = "터미널 열기";
    }

    [RelayCommand]
    public void ReopenLastClosedAgentSession()
    {
        if (_lastClosedAgentInfo is not { } info)
        {
            return;
        }

        var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(info.WorkingDirectory);
        var effectiveCmd = resumeCmd ?? info.ResumeCommand;
        var effectiveSessionId = resumeId ?? info.SessionId;
        if (!string.IsNullOrWhiteSpace(info.ProjectId))
        {
            Workspace.SwitchProjectScope(info.ProjectId, FindWorktreeIdForPath(info.WorkingDirectory));
        }

        OpenPowerShellForPath(info.WorkingDirectory, info.Label, effectiveCmd, effectiveSessionId, info.ProjectId);
        _lastClosedAgentInfo = null;
        LastClosedAgentLabel = null;
        OnPropertyChanged(nameof(HasLastClosedAgentSession));
        StatusMessage = $"에이전트 세션 복구: {info.Label}";
    }

    [RelayCommand]
    public void ToggleLeftSidebar()
    {
        IsLeftSidebarVisible = !IsLeftSidebarVisible;
    }

    [RelayCommand]
    public void ToggleRightInspector()
    {
        IsRightInspectorVisible = !IsRightInspectorVisible;
    }

    public void SetPrefixModeActive(bool active)
    {
        _dispatcher.Invoke(() => IsPrefixModeActive = active);
    }

    public void ExecutePrefixCommand(string action)
    {
        SetPrefixModeActive(false);

        var activeTerm = Workspace.ActiveTab as TerminalTabViewModel;
        var focusedPane = activeTerm?.FocusedPane ?? activeTerm;

        switch (action)
        {
            case "splitHorizontal":
                focusedPane?.SplitHorizontalCommand.Execute(null);
                break;
            case "splitVertical":
                focusedPane?.SplitVerticalCommand.Execute(null);
                break;
            case "prevPane":
                if (focusedPane is not null)
                {
                    focusedPane.FocusRelativePane(-1);
                }
                else
                {
                    Workspace.FocusAdjacentTab(-1);
                }
                break;
            case "nextPane":
                if (focusedPane is not null)
                {
                    focusedPane.FocusRelativePane(1);
                }
                else
                {
                    Workspace.FocusAdjacentTab(1);
                }
                break;
            case "prevTab":
                Workspace.FocusAdjacentTab(-1);
                break;
            case "nextTab":
                Workspace.FocusAdjacentTab(1);
                break;
            case "closePane":
                if (focusedPane is not null)
                {
                    focusedPane.CloseCurrentPaneCommand.Execute(null);
                }
                else if (Workspace.ActiveTab is not null)
                {
                    Workspace.CloseTabByUser(Workspace.ActiveTab);
                }
                break;
            case "newWork":
                OpenQuickNewTicket();
                break;
            case "prevWork":
                SelectAdjacentScope(-1);
                break;
            case "nextWork":
                SelectAdjacentScope(1);
                break;
            case "toggleHelp":
                IsShortcutHelpOpen = !IsShortcutHelpOpen;
                break;
            case "toggleLeftSidebar":
                ToggleLeftSidebar();
                break;
            case "toggleRightInspector":
                ToggleRightInspector();
                break;
        }
    }

    private void OnWorkspaceShellActionRequested(object? sender, string action)
    {
        switch (action)
        {
            case "prefixStart":
                SetPrefixModeActive(true);
                break;
            case "prefixCancel":
                SetPrefixModeActive(false);
                break;
            default:
                ExecutePrefixCommand(action);
                break;
        }
    }

    public void SelectAdjacentScope(int delta)
    {
        if (ScopeOptions.Count <= 1)
        {
            return;
        }

        var currentIndex = SelectedScope is not null ? ScopeOptions.IndexOf(SelectedScope) : 0;
        if (currentIndex < 0)
        {
            currentIndex = 0;
        }

        var nextIndex = ((currentIndex + delta) % ScopeOptions.Count + ScopeOptions.Count) % ScopeOptions.Count;
        SelectedScope = ScopeOptions[nextIndex];
    }

    [RelayCommand]
    public void OpenQuickNewTicket()
    {
        QuickNewTicketProjects.Clear();
        foreach (var project in _workspaceState.GetAllProjects())
        {
            QuickNewTicketProjects.Add(new QuickTicketProjectOption(project.Id, project.Name, project.RootPath));
        }

        QuickNewTicketName = string.Empty;
        QuickNewTicketFolderName = string.Empty;
        QuickNewTicketError = null;
        IsQuickNewTicketDialogOpen = true;
    }

    [RelayCommand]
    public void CancelQuickNewTicket()
    {
        IsQuickNewTicketDialogOpen = false;
        QuickNewTicketError = null;
    }

    [RelayCommand]
    public async Task ConfirmQuickNewTicketAsync()
    {
        var selected = QuickNewTicketProjects.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0)
        {
            QuickNewTicketError = "최소 1개 이상의 작업공간을 선택해 주세요.";
            return;
        }

        var (isValidFolder, resolvedFolder, folderError) = GrovePaths.ValidateOrGenerateWorkFolderName(QuickNewTicketFolderName);
        if (!isValidFolder)
        {
            QuickNewTicketError = folderError;
            return;
        }

        IsCreatingQuickTicket = true;
        QuickNewTicketError = null;
        try
        {
            var title = string.IsNullOrWhiteSpace(QuickNewTicketName)
                ? $"work-{resolvedFolder}"
                : QuickNewTicketName.Trim();

            var ticket = await CreateQuickTicketAsync(
                title,
                selected.Select(p => p.ProjectId).ToList(),
                resolvedFolder);

            IsQuickNewTicketDialogOpen = false;
            if (ticket is not null)
            {
                StatusMessage = $"새 작업 '{ticket.Title}' ({ticket.EffectiveFolderName}) 생성 및 워크트리 {selected.Count}개 준비 완료";
            }
        }
        catch (Exception ex)
        {
            QuickNewTicketError = ex.Message;
        }
        finally
        {
            IsCreatingQuickTicket = false;
        }
    }

    public async Task<TicketModel?> CreateQuickTicketAsync(
        string title,
        IReadOnlyList<string> projectIds,
        string? folderName = null)
    {
        var matchedProjects = _workspaceState.GetAllProjects()
            .Where(p => projectIds.Contains(p.Id, StringComparer.OrdinalIgnoreCase) ||
                        projectIds.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (matchedProjects.Count == 0)
        {
            return null;
        }

        var (isValidFolder, resolvedFolder, folderError) = GrovePaths.ValidateOrGenerateWorkFolderName(folderName);
        if (!isValidFolder)
        {
            throw new ArgumentException(folderError ?? "작업 폴더 이름이 올바르지 않습니다.", nameof(folderName));
        }

        var normalizedTitle = string.IsNullOrWhiteSpace(title)
            ? $"work-{resolvedFolder}"
            : title.Trim();

        var ticket = _workspaceState.AddTicket(new TicketCreateRequest(
            Title: normalizedTitle,
            Summary: $"{string.Join(", ", matchedProjects.Select(p => p.Name))} 멀티 작업공간 작업",
            Status: WorkStatus.InProgress,
            RelatedProjectIds: matchedProjects.Select(p => p.Id).ToList(),
            ParticipantBotIds: [_workspaceState.GetChiefBot().Id],
            IsApprovalPending: false,
            FolderName: resolvedFolder));

        var slugBase = resolvedFolder;

        foreach (var project in matchedProjects)
        {
            var projSlug = string.Join('-', project.Name.ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-')
                .Aggregate(string.Empty, (a, b) => a + b)
                .Split('-', StringSplitOptions.RemoveEmptyEntries));
            var wtName = $"{projSlug}-{slugBase}";
            var branchName = $"work/{slugBase}";

            if (project.IsRealPath && Directory.Exists(project.RootPath))
            {
                var (gitWt, _) = await _workspaceState.CreateGitWorktreeAsync(
                    project.Id,
                    wtName,
                    branchName,
                    createNewBranch: true,
                    baseBranch: null,
                    targetPath: null,
                    purpose: normalizedTitle,
                    ticketId: ticket.Id);
                if (gitWt is not null)
                {
                    TriggerWorktreeSetupInBackground(project, gitWt);
                }
                else
                {
                    _workspaceState.AddWorktree(new WorktreeCreateRequest(
                        project.Id,
                        wtName,
                        branchName,
                        Purpose: normalizedTitle,
                        TicketId: ticket.Id,
                        Path: project.RootPath,
                        TaskSummary: normalizedTitle));
                }
            }
            else
            {
                _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    project.Id,
                    wtName,
                    branchName,
                    Purpose: normalizedTitle,
                    TicketId: ticket.Id,
                    TaskSummary: normalizedTitle));
            }
        }

        await ApplyScopeAsync(new TicketScopeOption(ticket.Id, ticket.Title, false, ticket.Id));
        return ticket;
    }

    [RelayCommand]
    public async Task CloseActiveTicketAsync()
    {
        var ticketId = SelectedScope?.IsAll == false ? SelectedScope.TicketId : null;
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return;
        }

        var result = await CompleteTicketAsync(ticketId, removeWorktrees: true);
        if (result.Succeeded)
        {
            var allScope = ScopeOptions.FirstOrDefault(s => s.IsAll) ?? TicketScopeOption.All;
            await ApplyScopeAsync(allScope, autoOpenFirstWorktree: false, autoOpenDefaultTerminal: false);
            _dispatcher.Invoke(() => StatusMessage = result.Message);
        }
    }

    [RelayCommand]
    public async Task<IReadOnlyList<WorktreeVerifyResultItem>> VerifyActiveTicketAllAsync()
    {
        var ticketId = SelectedScope?.IsAll == false ? SelectedScope.TicketId : null;
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            StatusMessage = "티켓을 선택한 뒤 전체 검증을 실행할 수 있습니다.";
            return [];
        }

        var worktrees = _workspaceState.GetWorktreesForTicket(ticketId);
        if (worktrees.Count == 0)
        {
            StatusMessage = "검증할 워크트리가 없습니다.";
            return [];
        }

        Inspector.IsVerifyingTicketAll = true;
        StatusMessage = $"전체 검증 실행 중... ({worktrees.Count}개 워크트리)";

        try
        {
            var tasks = worktrees.Select(async wt =>
            {
                var project = _workspaceState.GetProject(wt.ProjectId);
                var projectName = project?.Name ?? wt.ProjectId;
                var cmd = DetectVerifyCommand(project, wt.Path);
                if (string.IsNullOrWhiteSpace(cmd))
                {
                    return new WorktreeVerifyResultItem(
                        wt.Id,
                        projectName,
                        wt.Name,
                        "(자동 감지 없음)",
                        Passed: true,
                        ElapsedSeconds: 0,
                        Output: "검증 커맨드가 감지되지 않았습니다.");
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = await _verifyCommandRunner(wt.Path, cmd, CancellationToken.None);
                sw.Stop();

                return new WorktreeVerifyResultItem(
                    wt.Id,
                    projectName,
                    wt.Name,
                    cmd,
                    Passed: result.Succeeded,
                    ElapsedSeconds: sw.Elapsed.TotalSeconds,
                    Output: result.Output);
            }).ToList();

            var results = await Task.WhenAll(tasks);
            _dispatcher.Invoke(() =>
            {
                Inspector.SetVerifyResults(results);
                var passCount = results.Count(r => r.Passed);
                var failCount = results.Length - passCount;
                StatusMessage = failCount == 0
                    ? $"전체 검증 통과 ({passCount}/{results.Length})"
                    : $"전체 검증 완료 — 통과 {passCount}, 실패 {failCount}";
            });

            return results;
        }
        finally
        {
            _dispatcher.Invoke(() => Inspector.IsVerifyingTicketAll = false);
        }
    }

    public static string DetectVerifyCommand(ProjectModel? project, string worktreePath)
    {
        if (project is not null && !string.IsNullOrWhiteSpace(project.VerifyCommand))
        {
            return project.VerifyCommand.Trim();
        }

        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
        {
            return string.Empty;
        }

        try
        {
            if (Directory.EnumerateFiles(worktreePath, "*.sln").Any() ||
                Directory.EnumerateFiles(worktreePath, "*.csproj").Any())
            {
                return "dotnet test";
            }

            if (File.Exists(Path.Combine(worktreePath, "package.json")))
            {
                return "npm test";
            }
        }
        catch
        {
            // Best-effort auto-detection.
        }

        return string.Empty;
    }

    private void OnVerifyFailureSendToTerminalRequested(object? sender, WorktreeVerifyResultItem item)
    {
        var wt = _workspaceState.GetWorktree(item.WorktreeId);
        if (wt is null)
        {
            return;
        }

        ResumeWorktreeInTerminal(wt.Id);
        var tab = Workspace.ActiveTab as TerminalTabViewModel;
        if (tab is not null)
        {
            var brief = item.Output.Replace("\r", " ").Replace("\n", " ").Trim();
            if (brief.Length > 300)
            {
                brief = brief[..300] + "...";
            }

            _ = tab.SendCommandAsync($"# [{item.ProjectName}] '{item.Command}' 실패: {brief}");
        }

        StatusMessage = $"실패 로그를 '{wt.Name}' 터미널로 전달했습니다.";
    }

    [RelayCommand]
    public void OpenActiveTicketGraph()
    {
        var ticketId = SelectedScope?.IsAll == false ? SelectedScope.TicketId : null;
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            StatusMessage = "티켓 스코프를 선택한 뒤 티켓 그래프를 열 수 있습니다.";
            return;
        }

        var snapshot = _workspaceState.BuildTicketGraph(ticketId);
        if (snapshot is not null)
        {
            Workspace.OpenOrFocusTicketGraph(
                snapshot,
                ApproveTicketFromGraph,
                SelectWorktreeFromGraph,
                OpenAgentTerminalById,
                OpenPowerShellForPath,
                ResumeWorktreeInTerminal);
            StatusMessage = $"티켓 그래프 열기: {snapshot.TicketTitle}";
        }
    }

    [RelayCommand]
    public void OpenGroupChat()
    {
        var activeTicketId = SelectedScope?.IsAll == false ? SelectedScope.TicketId : null;
        if (!string.IsNullOrWhiteSpace(activeTicketId))
        {
            OpenTicketGroupChat(activeTicketId);
            return;
        }

        Workspace.OpenOrFocusGroupChat(
            "general",
            "그룹챗 · #일반",
            "메인 비서 · /ticket @작업공간 로 티켓방 생성",
            _workspaceState,
            CreateTicketRoomFromChatAsync,
            InviteProjectsToTicketRoomAsync,
            MentionWorktreeInTicketRoomAsync,
            SendToOrchestratorFromChatAsync);
        StatusMessage = "그룹챗(#일반) 열기";
    }

    public GroupChatTabViewModel OpenTicketGroupChat(string ticketId)
    {
        var ticket = _workspaceState.GetTicket(ticketId);
        var title = ticket is not null ? $"그룹챗 · {ticket.Title}" : $"그룹챗 · {ticketId}";
        var subtitle = ticket is not null
            ? $"{ticket.StatusText} · 참여 작업공간 {ticket.RelatedProjectIds.Count}"
            : "티켓 그룹챗";

        var tab = Workspace.OpenOrFocusGroupChat(
            ticketId,
            title,
            subtitle,
            _workspaceState,
            CreateTicketRoomFromChatAsync,
            InviteProjectsToTicketRoomAsync,
            MentionWorktreeInTicketRoomAsync,
            SendToOrchestratorFromChatAsync);
        StatusMessage = $"티켓 그룹챗 열기: {ticket?.Title ?? ticketId}";
        return tab;
    }

    public async Task<TicketModel?> CreateTicketRoomFromChatAsync(IReadOnlyList<string> projectNames, string prompt)
    {
        var allProjects = _workspaceState.GetAllProjects();
        var matchedProjects = new List<ProjectModel>();
        var missingNames = new List<string>();

        foreach (var rawName in projectNames)
        {
            var found = allProjects.FirstOrDefault(p =>
                string.Equals(p.Name, rawName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Id, rawName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                if (!matchedProjects.Any(x => string.Equals(x.Id, found.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedProjects.Add(found);
                }
            }
            else
            {
                missingNames.Add(rawName);
            }
        }

        if (matchedProjects.Count == 0)
        {
            _workspaceState.AppendChatMessage(new ChatMessageModel(
                $"msg-{Guid.NewGuid():N}",
                "general",
                ChatMessageSenderKind.System,
                "시스템",
                $"등록된 작업공간을 찾지 못했습니다: {string.Join(", ", missingNames)}",
                DateTimeOffset.Now,
                IsError: true));
            return null;
        }

        var trimmedPrompt = string.IsNullOrWhiteSpace(prompt) ? "작업공간 조사 및 작업" : prompt.Trim();
        var title = trimmedPrompt.Length > 48 ? trimmedPrompt[..48] + "..." : trimmedPrompt;
        var ticket = _workspaceState.AddTicket(new TicketCreateRequest(
            Title: title,
            Summary: trimmedPrompt,
            Status: WorkStatus.InProgress,
            RelatedProjectIds: matchedProjects.Select(p => p.Id).ToList(),
            ParticipantBotIds: [_workspaceState.GetChiefBot().Id],
            IsApprovalPending: false));

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            ticket.Id,
            ChatMessageSenderKind.System,
            "시스템",
            $"티켓방이 생성되었습니다. 참여 작업공간: {string.Join(", ", matchedProjects.Select(p => "@" + p.Name))}\r\n업무: {trimmedPrompt}",
            DateTimeOffset.Now));

        await CreateAndDispatchWorktreesAsync(ticket.Id, matchedProjects, trimmedPrompt);

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            "general",
            ChatMessageSenderKind.Orchestrator,
            _workspaceState.GetChiefBot().Name,
            $"'{ticket.Title}' 티켓방을 생성하고 {string.Join(", ", matchedProjects.Select(p => "@" + p.Name))} 워크트리에 작업을 시작했습니다.",
            DateTimeOffset.Now));

        var scopeOption = new TicketScopeOption(ticket.Id, ticket.Title, false, ticket.Id);
        await ApplyScopeAsync(scopeOption);

        OpenTicketGroupChat(ticket.Id);
        return ticket;
    }

    public async Task InviteProjectsToTicketRoomAsync(string ticketId, IReadOnlyList<string> projectNames, string prompt)
    {
        var ticket = _workspaceState.GetTicket(ticketId);
        if (ticket is null)
        {
            return;
        }

        var allProjects = _workspaceState.GetAllProjects();
        var matchedProjects = new List<ProjectModel>();
        foreach (var rawName in projectNames)
        {
            var found = allProjects.FirstOrDefault(p =>
                string.Equals(p.Name, rawName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Id, rawName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (found is not null && !matchedProjects.Any(x => string.Equals(x.Id, found.Id, StringComparison.OrdinalIgnoreCase)))
            {
                matchedProjects.Add(found);
            }
        }

        if (matchedProjects.Count == 0)
        {
            _workspaceState.AppendChatMessage(new ChatMessageModel(
                $"msg-{Guid.NewGuid():N}",
                ticketId,
                ChatMessageSenderKind.System,
                "시스템",
                $"초대할 작업공간을 찾지 못했습니다: {string.Join(", ", projectNames)}",
                DateTimeOffset.Now,
                IsError: true));
            return;
        }

        _workspaceState.UpdateTicket(ticketId, new TicketUpdateRequest(
            AddProjectIds: matchedProjects.Select(p => p.Id).ToList()));

        var trimmedPrompt = string.IsNullOrWhiteSpace(prompt) ? "연관 작업공간 추가 조사" : prompt.Trim();
        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            ticketId,
            ChatMessageSenderKind.System,
            "시스템",
            $"{string.Join(", ", matchedProjects.Select(p => "@" + p.Name))} 작업공간이 티켓방에 초대되었습니다. ({trimmedPrompt})",
            DateTimeOffset.Now));

        await CreateAndDispatchWorktreesAsync(ticketId, matchedProjects, trimmedPrompt);
    }

    private async Task CreateAndDispatchWorktreesAsync(string ticketId, IReadOnlyList<ProjectModel> projects, string prompt)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("MMddHHmm");
        foreach (var project in projects)
        {
            var slug = string.Join('-', project.Name.Trim().ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-')
                .Aggregate(string.Empty, (a, b) => a + b)
                .Split('-', StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrWhiteSpace(slug))
            {
                slug = "work";
            }

            var wtName = $"{slug}-{stamp}";
            var branchName = $"agent/{slug}-{stamp}";
            WorktreeModel? createdWt;

            if (project.IsRealPath && Directory.Exists(project.RootPath))
            {
                var (gitWt, _) = await _workspaceState.CreateGitWorktreeAsync(
                    project.Id,
                    wtName,
                    branchName,
                    createNewBranch: true,
                    baseBranch: null,
                    targetPath: null,
                    purpose: prompt,
                    ticketId: ticketId);
                createdWt = gitWt ?? _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    project.Id,
                    wtName,
                    branchName,
                    Purpose: prompt,
                    TicketId: ticketId,
                    Path: project.RootPath,
                    TaskSummary: prompt));
            }
            else
            {
                createdWt = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    project.Id,
                    wtName,
                    branchName,
                    Purpose: prompt,
                    TicketId: ticketId,
                    TaskSummary: prompt));
            }

            if (createdWt is not null)
            {
                ResumeWorktreeInTerminal(createdWt.Id);
            }
        }
    }

    private Task MentionWorktreeInTicketRoomAsync(string ticketId, string projectName, string prompt)
    {
        var allProjects = _workspaceState.GetAllProjects();
        var project = allProjects.FirstOrDefault(p =>
            string.Equals(p.Name, projectName.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Id, projectName.Trim(), StringComparison.OrdinalIgnoreCase));

        var wt = _workspaceState.GetWorktreesForTicket(ticketId)
            .FirstOrDefault(w =>
                (project is not null && string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(w.Name, projectName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (wt is null)
        {
            _workspaceState.AppendChatMessage(new ChatMessageModel(
                $"msg-{Guid.NewGuid():N}",
                ticketId,
                ChatMessageSenderKind.System,
                "시스템",
                $"'@{projectName}' 워크트리가 이 작업방에 없습니다. `/invite @{projectName} {prompt}`로 먼저 초대해 주세요.",
                DateTimeOffset.Now,
                IsError: true));
            return Task.CompletedTask;
        }

        ResumeWorktreeInTerminal(wt.Id);
        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            ticketId,
            ChatMessageSenderKind.System,
            "시스템",
            $"'{wt.Name}' 인터랙티브 터미널을 열었습니다. ({prompt})",
            DateTimeOffset.Now,
            WorktreeId: wt.Id,
            ProjectId: wt.ProjectId));

        return Task.CompletedTask;
    }

    private Task SendToOrchestratorFromChatAsync(string roomId, string prompt)
    {
        var chief = _workspaceState.GetChiefBot();
        var normalizedRoom = string.IsNullOrWhiteSpace(roomId) ? "general" : roomId.Trim();

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            normalizedRoom,
            ChatMessageSenderKind.System,
            chief.Name,
            "비대화형(-p/exec) 백그라운드 실행기는 제거되었습니다. 워크트리 또는 에이전트 터미널을 열어 인터랙티브 세션으로 작업해 주세요.",
            DateTimeOffset.Now));

        _dispatcher.Invoke(() => StatusMessage = "인터랙티브 터미널에서 에이전트를 실행해 주세요.");
        return Task.CompletedTask;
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

    public async Task InitializeAsync(
        string? initialTicketId = null,
        bool restoreOpenTabs = true,
        bool autoOpenInitialTab = true)
    {
        RebuildScopeOptions();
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
            await ApplyScopeAsync(target, autoOpenFirstWorktree: autoOpenInitialTab, autoOpenDefaultTerminal: autoOpenInitialTab);
        }

        if (restoreOpenTabs && savedUi is not null && savedUi.OpenTabs.Count > 0)
        {
            RestoreOpenTabs(savedUi);
        }

        if (RestoreLastViewedWorkspaceOnStart && restoreOpenTabs && initialTicketId is null)
        {
            await RestoreLastViewedWorkspaceAsync();
        }

        if (autoOpenInitialTab && SelectedScope?.IsAll == true && Workspace.Tabs.Count == 0)
        {
            var chief = _workspaceState.GetChiefBot();
            OpenAgentTerminal(chief);
            StatusMessage = $"CLI 터미널 준비 완료 ({chief.AgentBadge})";
        }

        _isInitialized = true;
        PersistAppState();
        _gitHeadWatcher.SyncWatchedTargets(_workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
        _ = RefreshAllProjectsRemoteSyncAsync();
        if (_autoRefreshQuotasOnInit)
        {
            _ = Task.Run(() => _agentQuotaService.RefreshAllAsync(includeCliCommands: true));
        }
    }

    /// <summary>
    /// Reopens the workspace last viewed in this app or the `grove` TUI, exactly as if it was clicked:
    /// its existing tabs come to the front (a terminal is opened only when it has none).
    /// </summary>
    private async Task RestoreLastViewedWorkspaceAsync()
    {
        var last = LastViewStore.Read();
        if (last is null)
        {
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(last.WorktreeId) && _workspaceState.GetWorktree(last.WorktreeId) is { } wt)
            {
                await HandleWorktreeClickedAsync(wt);
                StatusMessage = $"마지막으로 보던 작업공간: {wt.Name}";
                return;
            }

            if (_workspaceState.GetProject(last.ProjectId) is { } project)
            {
                var hasTabs = Workspace.Tabs.Any(t => string.Equals(t.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase));
                if (hasTabs)
                {
                    Sidebar.SelectedBotId = null;
                    Sidebar.SelectedProjectId = project.Id;
                    Sidebar.SelectedWorktreeId = null;
                    Workspace.SwitchProjectScope(project.Id);
                    _ = Inspector.LoadProjectAsync(project);
                }
                else
                {
                    OnProjectClicked(this, project);
                }

                StatusMessage = $"마지막으로 보던 작업공간: {project.Name}";
            }
        }
        catch
        {
            // A stale hint must never block startup.
        }
    }

    public async Task RefreshAllProjectsRemoteSyncAsync(bool fetchFirst = false)
    {
        var realProjects = _workspaceState.GetAllProjects()
            .Where(p => p.IsRealPath &&
                        !string.IsNullOrWhiteSpace(p.RootPath) &&
                        Directory.Exists(p.RootPath) &&
                        (Directory.Exists(Path.Combine(p.RootPath, ".git")) || File.Exists(Path.Combine(p.RootPath, ".git"))))
            .ToList();
        if (realProjects.Count == 0)
        {
            return;
        }

        var tasks = realProjects.Select(async proj =>
        {
            try
            {
                var branchTask = Task.Run(() => _gitService.GetCurrentBranchAsync(proj.RootPath));
                var syncTask = Task.Run(() => _gitService.GetRemoteSyncStatusAsync(proj.RootPath, fetchFirst));
                await Task.WhenAll(branchTask, syncTask);

                var liveBranch = branchTask.Result;
                if (!string.IsNullOrWhiteSpace(liveBranch))
                {
                    _workspaceState.UpdateProjectCurrentBranch(proj.Id, liveBranch);
                }

                var sync = syncTask.Result;
                _workspaceState.UpdateProjectRemoteSync(proj.Id, sync.AheadCount, sync.BehindCount);
            }
            catch
            {
                // Best-effort background remote sync & branch check.
            }
        });

        await Task.WhenAll(tasks);
    }

    partial void OnSelectedScopeChanged(TicketScopeOption? value)
    {
        if (_suppressScopeChange || value is null)
        {
            return;
        }

        _ = ApplyScopeAsync(value);
    }

    public async Task ApplyScopeAsync(
        TicketScopeOption scope,
        bool autoOpenFirstWorktree = true,
        bool autoOpenDefaultTerminal = true)
    {
        _suppressScopeChange = true;
        SelectedScope = scope;
        _suppressScopeChange = false;

        lock (_stateChangeUiSync)
        {
            Sidebar.RefreshForScope(scope.TicketId);
            RefreshActiveTicketOpenProjects(scope.TicketId);
        }
        await Inspector.SetScopeAsync(scope.TicketId);

        if (!scope.IsAll && !string.IsNullOrWhiteSpace(scope.TicketId))
        {
            var firstWorktree = _workspaceState.GetWorktreesForTicket(scope.TicketId).FirstOrDefault();
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedWorktreeId = firstWorktree?.Id;
            if (autoOpenFirstWorktree && firstWorktree is not null)
            {
                ResumeWorktreeInTerminal(firstWorktree.Id);
            }

            StatusMessage = $"티켓 전환: {scope.DisplayName} ({ActiveTicketOpenProjectsSummary})";
            PersistAppState();
            return;
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = null;
        if (autoOpenDefaultTerminal && Workspace.Tabs.Count == 0)
        {
            OpenAgentTerminal(_workspaceState.GetChiefBot());
        }

        StatusMessage = "전체 스코프 — 작업공간 · 전체 티켓 현황";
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
        _daemonAgentPollCts.Cancel();
        _gitHeadWatcher.BranchChanged -= OnGitHeadBranchChanged;
        _gitHeadWatcher.Dispose();
        Workspace.PersistAllBotSessions();
        PersistAppState(force: true);
        // Never kill the daemon immediately on UI shutdown: detach cleanly so the daemon
        // only auto-exits after 3 minutes of zero clients + all agents idle/completed.
        Workspace.CloseAll(detachOnly: true);
        Inspector.CancelPendingOperations(InspectorShutdownWaitTimeoutMs);
    }

    public bool HasActiveAgentSessions()
    {
        if (Workspace.Tabs.OfType<TerminalTabViewModel>().Any(t => t.HasActiveAgentInAnyPane()))
        {
            return true;
        }

        foreach (var project in _workspaceState.GetAllProjects())
        {
            if (project.RunStatus == WorktreeRunStatus.Running)
            {
                return true;
            }
        }

        foreach (var wt in _workspaceState.GetAllWorktrees())
        {
            if (wt.RunStatus == WorktreeRunStatus.Running)
            {
                return true;
            }
        }

        return false;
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
                Workspace.ActiveTab?.TabKey,
                Workspace.HasSplitTab ? Workspace.SplitTab?.TabKey : null,
                Workspace.HasSplitTab ? Workspace.SplitOrientation.ToString() : null);

            _workspaceState.PersistState(uiState);
        }
        catch
        {
            // Keep UI resilient even if persistence encounters a transient I/O error.
        }
    }

    private void RestoreOpenTabs(AppUiState savedUi)
    {
        var splitTabKeys = new List<string>();

        foreach (var entry in savedUi.OpenTabs)
        {
            TerminalTabViewModel? restoredTerminal = null;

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
                        restoredTerminal = Workspace.Tabs
                            .OfType<TerminalTabViewModel>()
                            .FirstOrDefault(t => string.Equals(t.TabKey, entry.TabKey, StringComparison.OrdinalIgnoreCase));
                    }

                    break;

                case PersistedTabKind.PowerShellTerminal when !string.IsNullOrWhiteSpace(entry.WorkingDirectory):
                    if (Directory.Exists(entry.WorkingDirectory))
                    {
                        var (resumeCmd, resumeSessionId) = ResolveResumeCommandForDirectory(entry.WorkingDirectory);
                        var restoredDir = ResolveEffectivePowerShellPath(entry.WorkingDirectory);
                        restoredTerminal = Workspace.OpenOrFocusPowerShell(
                            restoredDir,
                            entry.Label ?? entry.Title,
                            resumeCmd,
                            resumeSessionId,
                            ResolveProjectIdForPath(restoredDir));
                    }

                    break;

                case PersistedTabKind.WorkflowProcess:
                    OpenWorkflowProcess();
                    break;
            }

            if (restoredTerminal is not null && entry.HasTerminalSplit)
            {
                var termSplitOrientation = Enum.TryParse<WorkspaceSplitOrientation>(
                    entry.TerminalSplitOrientation,
                    ignoreCase: true,
                    out var parsedTermOrientation)
                    ? parsedTermOrientation
                    : WorkspaceSplitOrientation.Horizontal;

                string? splitResumeCmd = null;
                string? splitResumeSessionId = null;
                if (!string.IsNullOrWhiteSpace(entry.TerminalSplitWorkingDirectory) &&
                    Directory.Exists(entry.TerminalSplitWorkingDirectory) &&
                    !string.Equals(
                        entry.TerminalSplitWorkingDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        restoredTerminal.WorkingDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    (splitResumeCmd, splitResumeSessionId) = ResolveResumeCommandForDirectory(entry.TerminalSplitWorkingDirectory);
                }

                restoredTerminal.RestoreSplitPane(
                    termSplitOrientation,
                    entry.TerminalSplitWorkingDirectory,
                    splitResumeCmd,
                    splitResumeSessionId);
            }

            if (entry.IsInSplitPane)
            {
                splitTabKeys.Add(restoredTerminal?.TabKey ?? entry.TabKey);
            }
        }

        if (splitTabKeys.Count > 0)
        {
            var splitOrientation = Enum.TryParse<WorkspaceSplitOrientation>(
                savedUi.SplitOrientation,
                ignoreCase: true,
                out var parsedSplitOrientation)
                ? parsedSplitOrientation
                : WorkspaceSplitOrientation.Horizontal;
            Workspace.RestoreSplitLayout(splitTabKeys, savedUi.SplitTabKey, splitOrientation);
        }

        Workspace.FocusTabByKey(savedUi.ActiveTabKey);

        var initialProjectId = Workspace.ActiveTab?.ProjectId
            ?? Sidebar.SelectedProjectId
            ?? (Sidebar.SelectedWorktreeId is { } wtId ? _workspaceState.GetWorktree(wtId)?.ProjectId : null);
        if (!string.IsNullOrWhiteSpace(initialProjectId))
        {
            Workspace.SwitchProjectScope(initialProjectId, Workspace.ActiveTab?.AreaWorktreeId ?? Sidebar.SelectedWorktreeId);
            Workspace.FocusTabByKey(savedUi.ActiveTabKey);
        }
    }

    private void RebuildScopeOptions()
    {
        var currentTicketId = SelectedScope?.TicketId;
        ScopeOptions.Clear();
        ScopeOptions.Add(TicketScopeOption.All);

        foreach (var ticket in _workspaceState.GetTickets())
        {
            var hasRemainingWorktrees = _workspaceState.GetWorktreesForTicket(ticket.Id).Count > 0;
            if (ticket.Status == WorkStatus.Completed &&
                !hasRemainingWorktrees &&
                !string.Equals(ticket.Id, currentTicketId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var displayTitle = ticket.Status == WorkStatus.Completed
                ? $"{ticket.Title} (종료됨)"
                : ticket.Title;
            ScopeOptions.Add(new TicketScopeOption(ticket.Id, displayTitle, false, ticket.Id));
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
        Sidebar.SelectedProjectId = project.Id;
        Sidebar.SelectedWorktreeId = null;
        Sidebar.MarkAgentActivityReviewed($"proj:{project.Id}");
        Sidebar.ClearDetachedAgent($"proj:{project.Id}");
        Workspace.SwitchProjectScope(project.Id);
        LastViewStore.Write(project.Id, null, "app");
        _ = Inspector.LoadProjectAsync(project);
        var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(project.RootPath);
        OpenPowerShellForPath(project.RootPath, project.Name, resumeCmd, resumeId, project.Id);
        StatusMessage = !string.IsNullOrWhiteSpace(resumeCmd)
            ? $"작업공간 에이전트 복구: {project.Name}"
            : $"작업공간 터미널 열기: {project.Name}";
    }

    private void OnWorktreeClicked(object? sender, WorktreeModel worktree)
    {
        _ = HandleWorktreeClickedAsync(worktree);
    }

    private async Task HandleWorktreeClickedAsync(WorktreeModel worktree)
    {
        Sidebar.SelectedBotId = null;

        // If clicked from All scope (or another ticket) and this worktree belongs to a ticket, jump to that ticket scope first!
        if (!string.IsNullOrWhiteSpace(worktree.TicketId) &&
            !string.Equals(SelectedScope?.TicketId, worktree.TicketId, StringComparison.OrdinalIgnoreCase))
        {
            var ticket = _workspaceState.GetTicket(worktree.TicketId);
            if (ticket is not null)
            {
                await ApplyScopeAsync(new TicketScopeOption(ticket.Id, ticket.Title, false, ticket.Id), autoOpenFirstWorktree: false);
            }
        }
        else if (string.IsNullOrWhiteSpace(worktree.TicketId) && !string.IsNullOrWhiteSpace(SelectedScope?.TicketId))
        {
            // A worktree without a work lives under its project in the all view.
            await ApplyScopeAsync(TicketScopeOption.All, autoOpenFirstWorktree: false);
        }

        Sidebar.SelectedWorktreeId = worktree.Id;
        Sidebar.MarkAgentActivityReviewed($"wt:{worktree.Id}");
        Sidebar.ClearDetachedAgent($"wt:{worktree.Id}");
        Workspace.SwitchProjectScope(worktree.ProjectId, worktree.Id);
        LastViewStore.Write(worktree.ProjectId, worktree.Id, "app");
        _ = Inspector.LoadWorktreeAsync(worktree);
        ResumeWorktreeInTerminal(worktree.Id);
    }

    private void OnPowerShellOpenRequested(object? sender, (string Path, string Label) args)
    {
        OpenPowerShellForPath(args.Path, args.Label);
        StatusMessage = $"PowerShell 열기: {args.Label}";
    }

    private void OnProjectTerminalOpenRequested(object? sender, ProjectModel project)
    {
        Sidebar.SelectedBotId = null;
        Sidebar.SelectedProjectId = project.Id;
        Sidebar.SelectedWorktreeId = null;
        Workspace.SwitchProjectScope(project.Id);
        LastViewStore.Write(project.Id, null, "app");
        OpenPowerShellForPath(project.RootPath, project.Name, projectId: project.Id);
        StatusMessage = $"작업공간 터미널 열기: {project.Name}";
    }

    private void OnBranchCreated(object? sender, (ProjectModel Project, string BranchName, bool CheckedOut) args)
    {
        Inspector.RefreshActiveState();
        var latestProject = _workspaceState.GetProject(args.Project.Id) ?? args.Project;
        if (args.CheckedOut)
        {
            _ = Inspector.LoadProjectAsync(latestProject, forceRefresh: true);
        }
        else
        {
            _ = Inspector.RefreshCurrentTargetAsync();
        }

        StatusMessage = args.CheckedOut
            ? $"브랜치 '{args.BranchName}' 생성 및 전환 완료 ({latestProject.Name})"
            : $"브랜치 '{args.BranchName}' 생성 완료 ({latestProject.Name})";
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

    private void OnTicketApproveAndDispatchRequested(object? sender, string ticketId)
    {
        ApproveTicketFromGraph(ticketId);
    }

    private void OnTicketCompleteRequested(object? sender, (string TicketId, bool RemoveWorktrees) args)
    {
        _ = CompleteTicketAsync(args.TicketId, args.RemoveWorktrees);
    }

    public async Task<TicketCompletionResult> CompleteTicketAsync(string ticketId, bool removeWorktrees)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return new TicketCompletionResult(false, "완료할 티켓 ID가 비어 있습니다.");
        }

        var ticket = _workspaceState.GetTicket(ticketId);
        if (ticket is null)
        {
            return new TicketCompletionResult(false, $"티켓 '{ticketId}'을(를) 찾을 수 없습니다.");
        }

        var worktrees = _workspaceState.GetWorktreesForTicket(ticketId);
        var closedAnyTerminal = false;
        foreach (var wt in worktrees)
        {
            if (CloseWorktreeTabs(wt.Id))
            {
                closedAnyTerminal = true;
            }
        }

        // Give Windows ConPTY child processes a brief moment to release directory handles before git worktree remove
        if (removeWorktrees && closedAnyTerminal)
        {
            await Task.Delay(150);
        }

        var removedIds = new List<string>();
        var failedCount = 0;
        string? lastFailureMessage = null;

        if (removeWorktrees)
        {
            foreach (var wt in worktrees)
            {
                if (!wt.IsRealPath)
                {
                    removedIds.Add(wt.Id);
                    continue;
                }

                var project = _workspaceState.GetProject(wt.ProjectId);
                if (project is null || string.IsNullOrWhiteSpace(project.RootPath))
                {
                    removedIds.Add(wt.Id);
                    continue;
                }

                var normalizedRepo = Path.GetFullPath(project.RootPath.Trim()).TrimEnd('\\', '/');
                var normalizedWt = Path.GetFullPath(wt.Path.Trim()).TrimEnd('\\', '/');
                if (string.Equals(normalizedRepo, normalizedWt, StringComparison.OrdinalIgnoreCase))
                {
                    // Original project root is never removed on disk, but detach the worktree entry from this ticket.
                    removedIds.Add(wt.Id);
                    continue;
                }

                if (!Directory.Exists(wt.Path))
                {
                    removedIds.Add(wt.Id);
                    continue;
                }

                var gitResult = await _gitService.RemoveWorktreeAsync(project.RootPath, wt.Path, force: false);
                if (!gitResult.Succeeded && Directory.Exists(wt.Path))
                {
                    var confirmedForce = AskForceRemoveConfirmation(wt.Name, gitResult.Message);
                    if (confirmedForce)
                    {
                        gitResult = await _gitService.RemoveWorktreeAsync(project.RootPath, wt.Path, force: true);
                    }
                }

                if (gitResult.Succeeded)
                {
                    removedIds.Add(wt.Id);
                    if (!string.IsNullOrWhiteSpace(wt.BranchName))
                    {
                        await _gitService.DeleteLocalBranchAsync(project.RootPath, wt.BranchName, force: false);
                    }
                }
                else
                {
                    failedCount++;
                    lastFailureMessage = gitResult.Message;
                }
            }
        }

        var completed = _workspaceState.CompleteTicket(ticketId, removedIds);
        var message = !completed
            ? $"티켓 '{ticket.Title}' 완료 처리에 실패했습니다."
            : removeWorktrees
                ? (failedCount > 0
                    ? $"티켓 '{ticket.Title}' 완료 (워크트리 {removedIds.Count}개 정리, {failedCount}개 실패: {lastFailureMessage})"
                    : $"티켓 '{ticket.Title}' 완료 및 워크트리·브랜치 {removedIds.Count}개 정리 완료")
                : $"티켓 '{ticket.Title}'을(를) 완료 처리했습니다.";

        _dispatcher.Invoke(() => StatusMessage = message);
        return new TicketCompletionResult(completed, message, removedIds.Count, failedCount);
    }

    private void OnWorktreeCreated(object? sender, WorktreeModel worktree)
    {
        var project = _workspaceState.GetProject(worktree.ProjectId);
        if (project is not null)
        {
            TriggerWorktreeSetupInBackground(project, worktree);
        }
    }

    private void TriggerWorktreeSetupInBackground(ProjectModel project, WorktreeModel worktree)
    {
        if (!worktree.IsRealPath || !Directory.Exists(worktree.Path))
        {
            return;
        }

        var setupCmd = WorktreeBootstrapService.ResolveSetupCommand(project, project.RootPath);
        if (string.IsNullOrWhiteSpace(setupCmd))
        {
            return;
        }

        _dispatcher.Invoke(() => StatusMessage = $"워크트리 셋업 실행 중: {worktree.Name} ({setupCmd})");
        _ = Task.Run(async () =>
        {
            var result = await WorktreeBootstrapService.RunSetupCommandAsync(worktree.Path, setupCmd);
            _dispatcher.Invoke(() =>
            {
                StatusMessage = result.Succeeded
                    ? $"워크트리 셋업 완료: {worktree.Name}"
                    : $"워크트리 셋업 실패 ({worktree.Name}, exit {result.ExitCode})";
            });
        });
    }

    private void OnWorktreeCleanupRequested(object? sender, string worktreeId)
    {
        _ = CleanupWorktreeAsync(worktreeId);
    }

    public async Task<GitOperationResult> CleanupWorktreeAsync(string worktreeId, bool deleteLocalBranch = true)
    {
        var wt = _workspaceState.GetWorktree(worktreeId);
        if (wt is null)
        {
            return new GitOperationResult(false, "정리할 워크트리를 찾을 수 없습니다.");
        }

        if (CloseWorktreeTabs(wt.Id))
        {
            await Task.Delay(150);
        }

        var project = _workspaceState.GetProject(wt.ProjectId);
        var branchCleaned = false;
        var branchNote = string.Empty;

        if (wt.IsRealPath && project is not null && !string.IsNullOrWhiteSpace(project.RootPath))
        {
            var normalizedRepo = Path.GetFullPath(project.RootPath.Trim()).TrimEnd('\\', '/');
            var normalizedWt = Path.GetFullPath(wt.Path.Trim()).TrimEnd('\\', '/');
            if (!string.Equals(normalizedRepo, normalizedWt, StringComparison.OrdinalIgnoreCase))
            {
                var removeResult = await _gitService.RemoveWorktreeAsync(project.RootPath, wt.Path, force: false);
                if (!removeResult.Succeeded && Directory.Exists(wt.Path))
                {
                    var confirmedForce = AskForceRemoveConfirmation(wt.Name, removeResult.Message);
                    if (confirmedForce)
                    {
                        removeResult = await _gitService.RemoveWorktreeAsync(project.RootPath, wt.Path, force: true);
                    }
                }

                if (!removeResult.Succeeded)
                {
                    _dispatcher.Invoke(() => StatusMessage = removeResult.Message);
                    return removeResult;
                }

                if (deleteLocalBranch && !string.IsNullOrWhiteSpace(wt.BranchName))
                {
                    var branchResult = await _gitService.DeleteLocalBranchAsync(project.RootPath, wt.BranchName, force: false);
                    branchCleaned = branchResult.Succeeded;
                    if (!branchCleaned)
                    {
                        branchNote = $" (브랜치 '{wt.BranchName}' 유지됨)";
                    }
                }
            }
        }

        _workspaceState.DeleteWorktree(wt.Id);
        var summary = branchCleaned
            ? $"워크트리 '{wt.Name}' 및 로컬 브랜치 '{wt.BranchName}' 정리 완료"
            : $"워크트리 '{wt.Name}' 정리 완료{branchNote}";

        _dispatcher.Invoke(() =>
        {
            StatusMessage = summary;
            Inspector.ClearPostMergeCleanupBanner();
            if (project is not null)
            {
                _ = Inspector.LoadProjectAsync(project);
            }
        });

        return new GitOperationResult(true, summary, wt.BranchName, wt.Path);
    }

    private bool AskForceRemoveConfirmation(string worktreeName, string reason)
    {
        var handler = ConfirmForceRemoveWorktree;
        if (handler is null)
        {
            return false;
        }

        var confirmed = false;
        _dispatcher.Invoke(() =>
        {
            confirmed = handler(worktreeName, reason);
        });
        return confirmed;
    }

    private bool CloseWorktreeTabs(string worktreeId)
    {
        var closedAny = false;
        _dispatcher.Invoke(() =>
        {
            var matchingTabs = Workspace.Tabs
                .Where(t =>
                    string.Equals(t.TabKey, $"wt-resume:{worktreeId}", StringComparison.OrdinalIgnoreCase) ||
                    (t is TerminalTabViewModel term && string.Equals(term.WorktreeId, worktreeId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var tab in matchingTabs)
            {
                Workspace.CloseTab(tab);
                closedAny = true;
            }
        });
        return closedAny;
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

        _workspaceState.SetWorktreeStatus(worktree.Id, WorkStatus.InProgress);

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
        var (projectId, projectName) = ResolveProjectContextForFile(args.Node);
        Workspace.OpenOrFocusDocument(
            args.Node,
            args.ReadResult.Content,
            projectId,
            projectName,
            args.ReadResult.IsReadOnly,
            args.ReadResult.ReadOnlyReason);
        StatusMessage = $"문서 열기: {args.Node.RelativePath}";
    }

    private void OnDocumentFileDropRequested(
        object? sender,
        (DocumentWorkspaceTabViewModel TargetPane, FileTreeNode FileNode, WorkspaceSplitOrientation Orientation) args)
    {
        _ = HandleDocumentFileDropAsync(args.TargetPane, args.FileNode, args.Orientation);
    }

    public void OpenDroppedFileAtTile(FileTreeNode fileNode, WorkspaceTabViewModel? targetTile, TileDropZone dropZone)
    {
        _ = HandleDroppedFileAtTileAsync(fileNode, targetTile, dropZone);
    }

    private async Task HandleDroppedFileAtTileAsync(
        FileTreeNode fileNode,
        WorkspaceTabViewModel? targetTile,
        TileDropZone dropZone)
    {
        if (fileNode.IsDirectory)
        {
            return;
        }

        try
        {
            var readResult = await _fileSystem.ReadFileAsync(fileNode);
            _dispatcher.Invoke(() =>
            {
                var (projectId, projectName) = ResolveProjectContextForFile(fileNode);
                Workspace.OpenFileAsDroppedTile(
                    fileNode,
                    readResult.Content,
                    projectId,
                    projectName,
                    targetTile,
                    dropZone,
                    readResult.IsReadOnly,
                    readResult.ReadOnlyReason);
                StatusMessage = $"문서 타일 배치: {fileNode.Name}";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => StatusMessage = $"문서 열기 실패: {ex.Message}");
        }
    }

    public void OpenDroppedFileInWorkspace(FileTreeNode fileNode, WorkspaceSplitOrientation orientation, bool placeOnRight)
    {
        _ = HandleWorkspaceFileDropAsync(fileNode, orientation, placeOnRight);
    }

    private async Task HandleWorkspaceFileDropAsync(
        FileTreeNode fileNode,
        WorkspaceSplitOrientation orientation,
        bool placeOnRight)
    {
        if (fileNode.IsDirectory)
        {
            return;
        }

        try
        {
            var readResult = await _fileSystem.ReadFileAsync(fileNode);
            _dispatcher.Invoke(() =>
            {
                var (projectId, projectName) = ResolveProjectContextForFile(fileNode);
                var docTab = Workspace.OpenOrFocusDocument(
                    fileNode,
                    readResult.Content,
                    projectId,
                    projectName,
                    readResult.IsReadOnly,
                    readResult.ReadOnlyReason,
                    openInSplit: true,
                    splitOrientation: orientation);

                if (Workspace.PrimaryTabs.Count > 1 && !Workspace.HasSplitTab)
                {
                    Workspace.OpenInSplitPane(docTab, placeOnRight, orientation);
                }

                StatusMessage = $"문서 타일 열기: {fileNode.Name}";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => StatusMessage = $"문서 열기 실패: {ex.Message}");
        }
    }

    private async Task HandleDocumentFileDropAsync(
        DocumentWorkspaceTabViewModel targetPane,
        FileTreeNode fileNode,
        WorkspaceSplitOrientation orientation)
    {
        if (fileNode.IsDirectory)
        {
            return;
        }

        try
        {
            var readResult = await _fileSystem.ReadFileAsync(fileNode);
            _dispatcher.Invoke(() =>
            {
                var (projectId, projectName) = ResolveProjectContextForFile(fileNode);
                Workspace.OpenOrFocusDocument(
                    fileNode,
                    readResult.Content,
                    targetPane.ProjectId ?? projectId,
                    targetPane.ProjectName ?? projectName,
                    readResult.IsReadOnly,
                    readResult.ReadOnlyReason,
                    openInSplit: true,
                    splitOrientation: orientation,
                    targetPane: targetPane);
                StatusMessage = $"문서 분할 열기: {fileNode.Name}";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => StatusMessage = $"문서 열기 실패: {ex.Message}");
        }
    }

    private (string? ProjectId, string ProjectName) ResolveProjectContextForFile(FileTreeNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.WorktreeId) &&
            _workspaceState.GetWorktree(node.WorktreeId) is { } wt &&
            _workspaceState.GetProject(wt.ProjectId) is { } wtProj)
        {
            return (wtProj.Id, wtProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId) &&
            _workspaceState.GetProject(Sidebar.SelectedProjectId) is { } selectedProj)
        {
            return (selectedProj.Id, selectedProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) &&
            _workspaceState.GetWorktree(Sidebar.SelectedWorktreeId) is { } selectedWt &&
            _workspaceState.GetProject(selectedWt.ProjectId) is { } selectedWtProj)
        {
            return (selectedWtProj.Id, selectedWtProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(node.FullPath))
        {
            foreach (var proj in _workspaceState.GetAllProjects())
            {
                if (!string.IsNullOrWhiteSpace(proj.RootPath) &&
                    node.FullPath.StartsWith(proj.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    return (proj.Id, proj.Name);
                }
            }
        }

        return (Workspace.ActiveProjectId, "Workspace");
    }

    private void OnDiffOpenRequested(object? sender, (GitFileChange Change, DiffDocument Diff) args)
    {
        var (projectId, projectName) = ResolveProjectContextForWorktreeId(args.Change.WorktreeId);
        Workspace.OpenOrFocusDiffCard(args.Change, args.Diff, projectId, projectName);
        StatusMessage = $"Git Diff 열기: {args.Change.RelativePath}";
    }

    private (string? ProjectId, string ProjectName) ResolveProjectContextForWorktreeId(string? worktreeId)
    {
        if (!string.IsNullOrWhiteSpace(worktreeId) &&
            _workspaceState.GetWorktree(worktreeId) is { } wt &&
            _workspaceState.GetProject(wt.ProjectId) is { } wtProj)
        {
            return (wtProj.Id, wtProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId) &&
            _workspaceState.GetProject(Sidebar.SelectedProjectId) is { } selectedProj)
        {
            return (selectedProj.Id, selectedProj.Name);
        }

        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) &&
            _workspaceState.GetWorktree(Sidebar.SelectedWorktreeId) is { } selectedWt &&
            _workspaceState.GetProject(selectedWt.ProjectId) is { } selectedWtProj)
        {
            return (selectedWtProj.Id, selectedWtProj.Name);
        }

        return (Workspace.ActiveProjectId, "Workspace");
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
                StatusMessage = $"열린 작업공간 선택: {project.Name} → {firstWorktree.Name} ({firstWorktree.BranchName})";
                return;
            }
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = null;
        _ = Inspector.LoadProjectAsync(project);
        StatusMessage = $"열린 작업공간 선택: {project.Name}";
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
            ? "열린 작업공간 없음"
            : $"열린 작업공간 {ActiveTicketOpenProjects.Count} · 워크트리 {wtTotal}";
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
        if (!_workspaceState.ApproveTicket(ticketId))
        {
            return;
        }

        StatusMessage = "승인 대기 항목을 승인했습니다. 작업 그래프와 상태가 즉시 반영되었습니다.";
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
        SyncSidebarSelectionFromActiveTab();
        SyncLiveTerminalAgentsToSidebar();
        PersistAppState();
    }

    /// <summary>
    /// Keeps the sidebar's live agents in step with the terminal daemon, so agents started from the
    /// `grove` TUI show up here exactly as the TUI shows agents from WPF tabs.
    /// </summary>
    public void StartDaemonAgentPolling()
    {
        if (!Workspace.UsesTerminalDaemon || Interlocked.Exchange(ref _daemonAgentPollStarted, 1) == 1)
        {
            return;
        }

        var token = _daemonAgentPollCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var sessions = await GroveTerminalDaemonClient.ListSessionsAsync(timeoutMs: 400, cancellationToken: token).ConfigureAwait(false);
                    var map = AgentActivityBoard.MapDaemonAgents(sessions, _workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
                    _dispatcher.Invoke(() => Sidebar.SyncDaemonAgents(map));
                    await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Daemon not reachable right now: try again next tick.
                    try { await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }, CancellationToken.None);
    }

    private void SyncLiveTerminalAgentsToSidebar()
    {
        var live = new List<(string Key, AgentType AgentType)>();
        foreach (var tab in Workspace.Tabs.OfType<TerminalTabViewModel>())
        {
            var agent = tab.GetFirstActiveAgentInAnyPane();
            if (!agent.HasValue)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(tab.WorktreeId))
            {
                live.Add(($"wt:{tab.WorktreeId}", agent.Value));
            }
            else if (!string.IsNullOrWhiteSpace(tab.ProjectId))
            {
                live.Add(($"proj:{tab.ProjectId}", agent.Value));
            }
        }

        Sidebar.SyncLiveTerminalAgents(live);
    }

    private void SyncSidebarSelectionFromActiveTab()
    {
        if (Workspace.ActiveTab is not TerminalTabViewModel termTab)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(termTab.WorktreeId))
        {
            Sidebar.SelectedWorktreeId = termTab.WorktreeId;
            Sidebar.SelectedProjectId = null;
            return;
        }

        if (!termTab.IsAgentTerminal && !string.IsNullOrWhiteSpace(termTab.WorkingDirectory))
        {
            var normalizedDir = termTab.WorkingDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var matchedProject = _workspaceState.GetAllProjects().FirstOrDefault(p =>
                string.Equals(
                    ResolveEffectivePowerShellPath(p.RootPath).Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    normalizedDir,
                    StringComparison.OrdinalIgnoreCase));
            if (matchedProject is not null)
            {
                Sidebar.SelectedProjectId = matchedProject.Id;
                Sidebar.SelectedWorktreeId = null;
                Sidebar.SelectedBotId = null;
            }
        }
    }

    private void OnWorkspaceTabDetached(object? sender, TerminalTabViewModel term)
    {
        var activeAgent = term.GetFirstActiveAgentInAnyPane();
        if (activeAgent.HasValue)
        {
            var key = !string.IsNullOrWhiteSpace(term.WorktreeId)
                ? $"wt:{term.WorktreeId}"
                : (!string.IsNullOrWhiteSpace(term.ProjectId) ? $"proj:{term.ProjectId}" : null);
            if (!string.IsNullOrWhiteSpace(key))
            {
                Sidebar.RegisterDetachedAgent(key, activeAgent.Value, term.TabKey);
            }
        }

        StatusMessage = $"에이전트 백그라운드 유지(Detach): {term.Label}";
        PersistAppState();
    }

    private void OnSidebarAgentActivityKillRequested(
        object? sender,
        (SidebarAgentActivityItem Item, string? DetachedSessionKey) args)
    {
        var (item, detachedSessionKey) = args;
        var matchingTabs = Workspace.Tabs
            .OfType<TerminalTabViewModel>()
            .Where(t => (!string.IsNullOrWhiteSpace(item.WorktreeId) && string.Equals(t.WorktreeId, item.WorktreeId, StringComparison.OrdinalIgnoreCase))
                     || (string.IsNullOrWhiteSpace(item.WorktreeId) && string.Equals(t.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(t.WorktreeId)))
            .ToList();

        foreach (var tab in matchingTabs)
        {
            Workspace.CloseTab(tab);
        }

        if (!string.IsNullOrWhiteSpace(detachedSessionKey))
        {
            _ = GroveTerminalDaemonClient.KillSessionAsync(detachedSessionKey);
        }

        if (!string.IsNullOrWhiteSpace(item.WorktreeId))
        {
            _workspaceState.UpdateWorktreeRunState(item.WorktreeId, WorktreeRunStatus.Idle, persist: true);
        }
        else
        {
            _workspaceState.UpdateProjectRunState(item.ProjectId, WorktreeRunStatus.Idle, persist: true);
        }

        Sidebar.RefreshAgentActivities();
        StatusMessage = $"에이전트 세션 종료: {item.DisplayText}";
    }

    /// <summary>
    /// "워크트리 정리..." from the sidebar: same safety rules as closing the last card, but the user asked
    /// explicitly, so its terminals are closed first (refused while an agent is still working there).
    /// </summary>
    public async Task CleanupWorktreeFromMenuAsync(WorktreeModel worktree)
    {
        if (ConfirmWorkspaceCleanup is null)
        {
            return;
        }

        try
        {
            var project = _workspaceState.GetProject(worktree.ProjectId);
            if (project is null)
            {
                return;
            }

            var title = $"워크트리 '{worktree.Name}' 정리";
            if (WorkspaceCleanupService.IsMainCheckout(worktree, project))
            {
                NotifyWorkspaceCleanup?.Invoke(title, "main 저장소는 정리하지 않습니다.");
                return;
            }

            var agentBusy = Sidebar.AgentActivityGroups.SelectMany(g => g.Items).Any(i =>
                string.Equals(i.WorktreeId, worktree.Id, StringComparison.OrdinalIgnoreCase) &&
                i.Bucket is AgentActivityBucket.Running or AgentActivityBucket.WaitingForUser);
            if (agentBusy)
            {
                NotifyWorkspaceCleanup?.Invoke(title, $"'{worktree.Name}'에서 에이전트가 아직 작업 중이라 정리하지 않았습니다.");
                return;
            }

            var cleanup = new WorkspaceCleanupService(_gitService);
            var check = await cleanup.CheckWorktreeAsync(worktree, project);
            if (!check.CanProceed)
            {
                NotifyWorkspaceCleanup?.Invoke(check.Title, check.Message);
                return;
            }

            var message = check.Message.Replace("의 카드를 모두 닫았습니다. ", "의 ", StringComparison.Ordinal);
            if (!ConfirmWorkspaceCleanup(check.Title, message + "\n\n열려 있는 이 워크트리의 터미널은 닫힙니다."))
            {
                return;
            }

            if (CloseWorktreeTabs(worktree.Id))
            {
                await Task.Delay(300); // let ConPTY children release the directory
            }

            var result = await cleanup.RemoveWorktreeAsync(worktree, project);
            if (result.Succeeded)
            {
                _workspaceState.DeleteWorktree(worktree.Id);
                Sidebar.RefreshForScope(SelectedScope?.TicketId);
            }
            else
            {
                NotifyWorkspaceCleanup?.Invoke(check.Title, result.Message);
            }

            StatusMessage = result.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"워크트리 정리 중 오류: {ex.Message}";
        }
    }

    /// <summary>
    /// After the user closes the last card of a workspace: offer to remove a (non-main) worktree —
    /// refused while there are uncommitted changes or unpushed commits, branch deleted only if merged —
    /// or to drop a main repository from the list (files untouched).
    /// </summary>
    private async Task OfferCleanupAfterLastCardClosedAsync(WorkspaceTabViewModel closed)
    {
        if (_isShuttingDown || ConfirmWorkspaceCleanup is null)
        {
            return;
        }

        try
        {
            var worktreeId = (closed as TerminalTabViewModel)?.WorktreeId;
            var worktree = string.IsNullOrWhiteSpace(worktreeId) ? null : _workspaceState.GetWorktree(worktreeId);
            var project = _workspaceState.GetProject(worktree?.ProjectId ?? closed.ProjectId ?? string.Empty);
            if (project is null)
            {
                return;
            }

            var cleanup = new WorkspaceCleanupService(_gitService);
            if (worktree is not null && WorkspaceCleanupService.IsMainCheckout(worktree, project))
            {
                worktree = null; // the main checkout is handled as the project itself
            }

            // Still open somewhere (another tab, or an agent kept running detached)? Then it's not the last card.
            var stillOpen = worktree is not null
                ? Workspace.Tabs.OfType<TerminalTabViewModel>().Any(t => string.Equals(t.WorktreeId, worktree.Id, StringComparison.OrdinalIgnoreCase))
                  || Sidebar.AgentActivityGroups.SelectMany(g => g.Items).Any(i => string.Equals(i.WorktreeId, worktree.Id, StringComparison.OrdinalIgnoreCase) && i.Bucket != AgentActivityBucket.NeedsReview && i.Bucket != AgentActivityBucket.IdleOrReviewed)
                : Workspace.Tabs.Any(t => string.Equals(t.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase));
            if (stillOpen)
            {
                return;
            }

            WorkspaceCleanupCheck check;
            if (worktree is not null)
            {
                check = await cleanup.CheckWorktreeAsync(worktree, project);
            }
            else
            {
                var wtCount = _workspaceState.GetAllWorktrees().Count(w =>
                    string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                    !WorkspaceCleanupService.IsMainCheckout(w, project));
                check = WorkspaceCleanupService.CheckProject(project, wtCount);
            }

            if (!check.CanProceed)
            {
                // Uncommitted/unpushed work: say why nothing was removed. (Project with worktrees: stay quiet.)
                if (check.Kind == WorkspaceCleanupKind.RemoveWorktree)
                {
                    _dispatcher.Invoke(() => NotifyWorkspaceCleanup?.Invoke(check.Title, check.Message));
                }
                return;
            }

            var confirmed = false;
            _dispatcher.Invoke(() => confirmed = ConfirmWorkspaceCleanup(check.Title, check.Message));
            if (!confirmed)
            {
                return;
            }

            string message;
            if (worktree is not null)
            {
                var result = await cleanup.RemoveWorktreeAsync(worktree, project);
                if (result.Succeeded)
                {
                    _workspaceState.DeleteWorktree(worktree.Id);
                }
                else
                {
                    _dispatcher.Invoke(() => NotifyWorkspaceCleanup?.Invoke(check.Title, result.Message));
                }
                message = result.Message;
            }
            else
            {
                message = _workspaceState.DeleteProject(project.Id)
                    ? $"작업공간 '{project.Name}'을(를) 목록에서 제거했습니다. (파일은 그대로)"
                    : $"작업공간 '{project.Name}'을(를) 제거하지 못했습니다.";
            }

            _dispatcher.Invoke(() =>
            {
                if (_lastClosedAgentInfo is { } info &&
                    (worktree is not null
                        ? info.WorkingDirectory.StartsWith(worktree.Path, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(info.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    _lastClosedAgentInfo = null;
                    LastClosedAgentLabel = null;
                    OnPropertyChanged(nameof(HasLastClosedAgentSession));
                }

                Sidebar.RefreshForScope(SelectedScope?.TicketId);
                StatusMessage = message;
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => StatusMessage = $"작업공간 정리 중 오류: {ex.Message}");
        }
    }

    private void OnWorkspaceTabClosed(object? sender, WorkspaceTabViewModel tab)
    {
        if (tab is TerminalTabViewModel term)
        {
            if (!string.IsNullOrWhiteSpace(term.WorktreeId))
            {
                _workspaceState.SetWorktreeStatus(term.WorktreeId, WorkStatus.Planned);
            }

            var activeAgent = term.GetFirstActiveAgentInAnyPane();
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(term.WorkingDirectory);
            if (activeAgent.HasValue || !string.IsNullOrWhiteSpace(resumeCmd) || !string.IsNullOrWhiteSpace(term.AgentLaunchCommand))
            {
                var effectiveSessionId = resumeId ?? term.LastAgentSessionId;
                var sessionResumeCmd = activeAgent.HasValue && !string.IsNullOrWhiteSpace(effectiveSessionId)
                    ? AgentTypeMetadata.GetWorktreeInteractiveLaunchCommand(activeAgent.Value, effectiveSessionId)
                    : null;
                var fallbackCmd = activeAgent switch
                {
                    // No Grove-recorded session: start fresh. `--continue` / `--last` would pick up
                    // whatever ran last in this folder, including agents started outside Grove.
                    AgentType.Claude => "claude",
                    AgentType.Codex => "codex",
                    AgentType.Agy => "agy",
                    _ => term.AgentLaunchCommand
                };
                _lastClosedAgentInfo = (
                    term.WorkingDirectory,
                    term.Label,
                    term.ProjectId,
                    resumeCmd ?? sessionResumeCmd ?? fallbackCmd,
                    effectiveSessionId);
                LastClosedAgentLabel = activeAgent.HasValue
                    ? $"{activeAgent.Value} ({term.Label})"
                    : term.Label;
                OnPropertyChanged(nameof(HasLastClosedAgentSession));
            }
        }
    }

    private void OnBotWorkingDirectoryChanged(object? sender, (string BotId, string WorkingDirectory) args)
    {
        _workspaceState.UpdateBotLastWorkingDirectory(args.BotId, args.WorkingDirectory);
    }

    private void OnWorktreeSessionTitleChanged(object? sender, (string WorktreeId, string SessionTitle) args)
    {
        _workspaceState.UpdateWorktreeSessionTitle(args.WorktreeId, args.SessionTitle);
    }

    private string ResolveEffectivePowerShellPath(string path)
    {
        return Directory.Exists(path)
            ? path
            : _workspaceState.GetAllProjects().FirstOrDefault(p => p.IsRealPath)?.RootPath
              ?? Directory.GetCurrentDirectory();
    }

    private (string? LaunchCommand, string? SessionId) ResolveResumeCommandForDirectory(string workingDirectory)
    {
        var normalized = workingDirectory.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var matchedWt = _workspaceState.GetAllWorktrees().FirstOrDefault(w =>
            !string.IsNullOrWhiteSpace(w.Path) &&
            !string.IsNullOrWhiteSpace(w.RunSessionId) &&
            string.Equals(w.Path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalized, StringComparison.OrdinalIgnoreCase));
        if (matchedWt is not null)
        {
            var agent = matchedWt.RunAgentType ?? AgentType.Claude;
            var sessionId = ResolveLiveSessionId(agent, matchedWt.RunSessionId, matchedWt.Id);
            return (AgentTypeMetadata.GetWorktreeInteractiveLaunchCommand(agent, sessionId), sessionId);
        }

        var matchedProj = _workspaceState.GetAllProjects().FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.RootPath) &&
            p.ResumableSessionId is not null &&
            string.Equals(p.RootPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalized, StringComparison.OrdinalIgnoreCase));
        if (matchedProj is not null)
        {
            var agent = matchedProj.RunAgentType ?? AgentType.Claude;
            var sessionId = ResolveLiveSessionId(agent, matchedProj.ResumableSessionId, $"proj-{matchedProj.Id}");
            return (AgentTypeMetadata.GetWorktreeInteractiveLaunchCommand(agent, sessionId), sessionId);
        }

        return (null, null);
    }

    private string? ResolveLiveSessionId(AgentType agent, string? recordedSessionId, string contextKey) =>
        AgentSessionLocator.ResolveResumable(agent, recordedSessionId, contextKey, _worktreeContextService);

    private void OpenPowerShellForPath(string path, string label)
        => OpenPowerShellForPath(path, label, null, null, null);

    private void OpenPowerShellForPath(string path, string label, string? projectId)
        => OpenPowerShellForPath(path, label, null, null, projectId);

    private void OpenPowerShellForPath(string path, string label, string? startupCommand, string? initialSessionId, string? projectId = null)
    {
        var effectiveProjectId = projectId ?? ResolveProjectIdForPath(path);
        // Show the area the terminal belongs to (project root or that worktree) before opening it.
        if (!string.IsNullOrWhiteSpace(effectiveProjectId))
        {
            Workspace.SwitchProjectScope(effectiveProjectId, FindWorktreeIdForPath(path));
        }

        Workspace.OpenOrFocusPowerShell(ResolveEffectivePowerShellPath(path), label, startupCommand, initialSessionId, effectiveProjectId);
    }

    /// <summary>The Grove worktree whose folder contains <paramref name="path"/> (null for project roots).</summary>
    private string? FindWorktreeIdForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return _workspaceState.GetAllWorktrees()
            .Where(w => !string.IsNullOrWhiteSpace(w.Path))
            .Select(w => (w.Id, Root: w.Path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            .Where(w => string.Equals(normalized, w.Root, StringComparison.OrdinalIgnoreCase) ||
                        normalized.StartsWith(w.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.Root.Length)
            .Select(w => w.Id)
            .FirstOrDefault();
    }

    private string? ResolveProjectIdForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Workspace.ActiveProjectId;
        }

        foreach (var wt in _workspaceState.GetAllWorktrees())
        {
            if (!string.IsNullOrWhiteSpace(wt.Path) &&
                path.StartsWith(wt.Path, StringComparison.OrdinalIgnoreCase))
            {
                return wt.ProjectId;
            }
        }

        foreach (var proj in _workspaceState.GetAllProjects())
        {
            if (!string.IsNullOrWhiteSpace(proj.RootPath) &&
                path.StartsWith(proj.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                return proj.Id;
            }
        }

        return Workspace.ActiveProjectId;
    }

    private void OnWorkspaceStateChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            lock (_stateChangeUiSync)
            {
                var currentTicketId = SelectedScope?.TicketId;
                RebuildScopeOptions();
                Sidebar.RefreshForScope(currentTicketId);
                RefreshActiveTicketOpenProjects(currentTicketId);
                Inspector.RefreshTicketsList();
                Inspector.RefreshActiveState();
                Workspace.RefreshOpenTicketGraphs(id => _workspaceState.BuildTicketGraph(id));
                Workspace.RefreshOpenWorkflowTabs();
                Workspace.RefreshOpenGroupChats();
                _gitHeadWatcher.SyncWatchedTargets(_workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
                PersistAppState();
            }
        });
    }

    private void OnGitHeadBranchChanged(object? sender, (string TargetId, bool IsProject, string BranchName) args)
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (args.IsProject)
        {
            _workspaceState.UpdateProjectCurrentBranch(args.TargetId, args.BranchName);
        }
        else
        {
            _workspaceState.UpdateWorktreeBranch(args.TargetId, args.BranchName);
        }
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
