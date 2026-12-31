using System.Collections.ObjectModel;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class QuickWorkProjectOption : ObservableObject
{
    public string ProjectId { get; }
    public string ProjectName { get; }
    public string RootPath { get; }

    [ObservableProperty]
    private bool _isSelected;

    public QuickWorkProjectOption(string projectId, string projectName, string rootPath)
    {
        ProjectId = projectId;
        ProjectName = projectName;
        RootPath = rootPath;
    }
}

public sealed partial class MainShellViewModel : ObservableObject, Pylon.Core.Plugins.AgentStart.IAgentTerminalOpener
{
    private const int InspectorShutdownWaitTimeoutMs = 1500;

    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private readonly SharedTerminalLayoutSync? _layoutSync;
    private readonly BotAutomationService? _automationService;
    private readonly IThemeService _themeService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IFileSystemService _fileSystem;
    private readonly IGitService _gitService;
    private readonly IDiffService _diffService;
    private readonly IWorktreeContextService _worktreeContextService;
    private readonly IPylonPluginInstallerService _pluginInstaller;
    private readonly IAgentExtensionsService _agentExtensionsService;
    private readonly IAgentQuotaService _agentQuotaService;
    private readonly IGitHeadWatcherService _gitHeadWatcher;
    private readonly IWorkspaceFileWatcherService _workspaceFileWatcher;
    private readonly object _watcherRefreshSync = new();
    private bool _isWatcherRefreshRunning;
    private string? _pendingWatcherRefreshPath;
    private readonly bool _autoRefreshQuotasOnInit;
    private readonly IShellLauncherService _shellLauncher;
    private readonly Func<string, string, CancellationToken, Task<WorktreeSetupRunResult>> _verifyCommandRunner;
    private readonly Func<string, string, CancellationToken, Task<WorktreeSetupRunResult>> _setupCommandRunner;
    private readonly object _stateChangeUiSync = new();
    private bool _suppressScopeChange;
    private bool _isInitialized;
    private bool _isShuttingDown;
    private const int MaxRecentWorkspaces = 32;
    private readonly List<(string ProjectId, string? WorktreeId)> _recentWorkspaces = [];
    private readonly CancellationTokenSource _daemonAgentPollCts = new();
    private int _daemonAgentPollStarted;
    private int _daemonStatusRefreshSeq;

    public Func<string, string, bool>? ConfirmForceRemoveWorktree { get; set; }

    /// <summary>
    /// Yes/No question before running a worktree's .pylon/setup.ps1.
    /// A null handler means this host cannot ask, so an unapproved script is not run.
    /// </summary>
    public Func<WorktreeSetupPrompt, bool>? ConfirmWorktreeSetupScript { get; set; }

    /// <summary>Reopen the workspace last viewed in this app or the TUI on startup (set by the real window only).</summary>
    public bool RestoreLastViewedWorkspaceOnStart { get; set; }

    /// <summary>Yes/No question (title, message) for cleaning up a workspace whose last card was closed.</summary>
    public Func<string, string, bool>? ConfirmWorkspaceCleanup { get; set; }

    /// <summary>Yes/No question (title, message) before executing an executable file such as .exe.</summary>
    public Func<string, string, bool>? ConfirmExecutableLaunch { get; set; }

    /// <summary>
    /// Whether the plugin of a card is switched on. The summaries the core makes for the newer cards (waiting queue,
    /// usage, PR lights, instruction files, settings scan) exist only for their card, so while its plugin is off
    /// nothing is scanned and no gh / glab is called for it. Set by the app; "on" by default (tests, no plugin service).
    /// </summary>
    public Func<string, bool> IsCardPluginOn { get; set; } = _ => true;

    /// <summary>Informational notice (title, message), e.g. cleanup refused because of unsaved work.</summary>
    public Action<string, string>? NotifyWorkspaceCleanup { get; set; }

    public LeftSidebarViewModel Sidebar { get; }
    public WorkspaceTabsViewModel Workspace { get; }
    public RightInspectorViewModel Inspector { get; }

    public ObservableCollection<WorkScopeOption> ScopeOptions { get; } = [];
    public ObservableCollection<WorkOpenProjectSummary> ActiveWorkOpenProjects { get; } = [];
    public ObservableCollection<QuickWorkProjectOption> QuickNewWorkProjects { get; } = [];
    public ObservableCollection<PylonPluginTargetStatus> PluginStatuses { get; } = [];
    public bool HasPluginStatuses => PluginStatuses.Count > 0;
    public string PluginStatusesEmptyText => "이 PC에서 설치된 에이전트 CLI를 찾지 못했습니다. PATH에 claude, codex, agy, grok 실행 파일이 있으면 여기에 표시됩니다.";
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
    private bool _isQuickNewWorkDialogOpen;

    [ObservableProperty]
    private string _quickNewWorkName = string.Empty;

    [ObservableProperty]
    private string _quickNewWorkFolderName = string.Empty;

    [ObservableProperty]
    private string? _quickNewWorkError;

    [ObservableProperty]
    private bool _isCreatingQuickWork;

    [ObservableProperty]
    private WorkScopeOption? _selectedScope;

    [ObservableProperty]
    private bool _isWorkScopeActive;

    [ObservableProperty]
    private bool _hasNoActiveWorkOpenProjects;

    [ObservableProperty]
    private string _activeWorkOpenProjectsSummary = string.Empty;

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
        IPylonPluginInstallerService? pluginInstaller = null,
        IAgentQuotaService? agentQuotaService = null,
        IGitHeadWatcherService? gitHeadWatcher = null,
        Func<string, string, CancellationToken, Task<WorktreeSetupRunResult>>? setupCommandRunner = null,
        IAgentExtensionsService? agentExtensionsService = null,
        IWorkspaceFileWatcherService? workspaceFileWatcher = null,
        IDiffService? diffService = null,
        WorkspaceLayoutStore? sharedLayouts = null,
        BotAutomationService? automationService = null,
        IShellLauncherService? shellLauncher = null,
        Pylon.Core.Delegations.DelegationStore? delegationStore = null)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;
        _automationService = automationService;
        _shellLauncher = shellLauncher ?? new NoopShellLauncherService();
        _themeService = themeService ?? new ThemeService();
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _fileSystem = fileSystem ?? new FileSystemService();
        _gitService = gitService ?? new GitService();
        _diffService = diffService ?? new DiffService();
        _worktreeContextService = worktreeContextService ?? new WorktreeContextService();
        _pluginInstaller = pluginInstaller ?? new PylonPluginInstallerService();
        _agentExtensionsService = agentExtensionsService ?? new AgentExtensionsService();
        _autoRefreshQuotasOnInit = agentQuotaService is not null;
        _agentQuotaService = agentQuotaService ?? new AgentQuotaService();
        _gitHeadWatcher = gitHeadWatcher ?? new GitHeadWatcherService();
        _workspaceFileWatcher = workspaceFileWatcher ?? new WorkspaceFileWatcherService();
        _verifyCommandRunner = verifyCommandRunner ?? WorktreeBootstrapService.RunSetupCommandAsync;
        _setupCommandRunner = setupCommandRunner ?? WorktreeBootstrapService.RunSetupCommandAsync;

        Sidebar = sidebar;
        Workspace = workspace;
        Inspector = inspector;

        // A workspace's own terminal tab shares its panes with the TUI's cards (~/.pylon/layouts.json).
        if (sharedLayouts is not null)
        {
            _layoutSync = new SharedTerminalLayoutSync(
                sharedLayouts,
                dispatcher,
                workspace.Tabs,
                BoardKeyForTerminalTab,
                (tab, dir) => WorkspacePath.IsSame(dir, tab.WorkingDirectory) ? (null, null) : ResolveResumeCommandForDirectory(dir));
        }

        if (_workspaceState.InitialUiState is { } savedUi)
        {
            _themeService.SetTheme(savedUi.ThemeMode);
        }

        _isDarkTheme = _themeService.IsDarkTheme;

        Sidebar.BotClicked += OnBotClicked;
        Sidebar.ProjectClicked += OnProjectClicked;
        Sidebar.WorktreeClicked += OnWorktreeClicked;
        Workspace.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(WorkspaceTabsViewModel.ActiveTab) or nameof(WorkspaceTabsViewModel.HasActiveTiles))
            {
                OnPropertyChanged(nameof(EmptyWorkspaceActionLabel));
            }
        };
        Workspace.WorktreeIdForPath = FindWorktreeIdForPath;
        Sidebar.WorktreeCreated += OnWorktreeCreated;
        Sidebar.WorktreeCleanupRequested += (_, wt) => _ = CleanupWorktreeFromMenuAsync(wt);
        Sidebar.BranchCreated += OnBranchCreated;
        Sidebar.StatusNotice += (_, msg) => StatusMessage = msg;
        InitScratch();
        InitTeamOffice(delegationStore);
        InitAutomations();
        InitAgentOpenMode();
        InitWebLinkOpenMode();
        InitDaemonSettings();
        InitQuotaAgentOptions();

        Inspector.WorkScopeRequested += OnWorkScopeRequested;
        Inspector.WorkOpenProjectSelected += OnWorkOpenProjectSelected;
        Inspector.FileOpenRequested += OnFileOpenRequested;
        Inspector.DiffOpenRequested += OnDiffOpenRequested;
        Inspector.HistoryOpenRequested += OnHistoryOpenRequested;
        Inspector.BotHarnessDocumentRequested += OnBotHarnessFileRequested;
        Inspector.BotHarnessFileNodeOpened += OnBotHarnessFileNodeOpened;
        Inspector.BotTerminalFocusRequested += OnBotTerminalFocusRequested;
        Inspector.BotWorkSelected += OnBotWorkSelected;
        Inspector.BotWorktreeSelected += OnBotWorktreeSelected;
        Inspector.BotWorktreeLaunchRequested += OnBotWorktreeLaunchRequested;
        Inspector.WorktreeCleanupRequested += OnWorktreeCleanupRequested;
        Inspector.PowerShellOpenRequested += OnPowerShellOpenRequested;
        Inspector.StatusNotice += (_, msg) => StatusMessage = msg;
        Inspector.ConfirmExecutableLaunch = AskExecutableLaunchConfirmation;

        Workspace.FileSaved += OnWorkspaceFileSaved;
        Workspace.TerminalFileOpenRequested += OnTerminalFileOpenRequested;
        Workspace.ExternalFileOpenRequested += (_, fullPath) => OpenFileWithDefaultApp(fullPath);
        Workspace.TabsChanged += OnWorkspaceTabsChanged;
        Workspace.ProjectScopeChanged += OnWorkspaceProjectScopeChanged;
        Workspace.TabClosed += OnWorkspaceTabClosed;
        Workspace.TabClosedByUser += (_, tab) => _ = OfferCleanupAfterLastCardClosedAsync(tab);
        Workspace.TabDetached += OnWorkspaceTabDetached;
        Sidebar.AgentActivityKillRequested += OnSidebarAgentActivityKillRequested;
        Workspace.ShellActionRequested += OnWorkspaceShellActionRequested;
        Workspace.TerminalAgentsChanged += (_, _) => SyncLiveTerminalAgentsToSidebar();
        Workspace.ChatRunEvent += OnChatRunEvent;
        Workspace.DocumentFileDropRequested += OnDocumentFileDropRequested;
        Workspace.BotWorkingDirectoryChanged += OnBotWorkingDirectoryChanged;
        Workspace.WorktreeSessionTitleChanged += OnWorktreeSessionTitleChanged;

        _workspaceState.StateChanged += OnWorkspaceStateChanged;
        _workspaceState.ProjectDeleted += OnProjectDeleted;
        _workspaceState.AgentHookCompleted += OnAgentHookCompleted;
        _worktreeContextService.UsageChanged += OnUsageChanged;
        _agentQuotaService.QuotasChanged += OnQuotasChanged;
        _gitHeadWatcher.BranchChanged += OnGitHeadBranchChanged;
        _workspaceFileWatcher.FilesChanged += OnWorkspaceFilesChanged;
        Inspector.PropertyChanged += OnInspectorPropertyChanged;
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
        var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
        var ping = await PylonTerminalDaemonClient.PingAsync(pipeName: pipeName, timeoutMs: 300).ConfigureAwait(false);
        var sessions = ping is not null
            ? await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 600).ConfigureAwait(false)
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
        PublishSessionJournal();
        PublishUsageLedger();
    }

    [RelayCommand]
    public void OpenSettings()
    {
        SettingsStatusMessage = null;
        RefreshSettingsStatus();
        RefreshGlobalExtensions();
        IsSettingsDialogOpen = true;
    }

    [RelayCommand]
    public void CloseSettings()
    {
        IsSettingsDialogOpen = false;
    }

    public void RefreshSettingsStatus()
    {
        PluginStatuses.Clear();
        foreach (var status in _pluginInstaller.GetStatus())
        {
            if (!IsCliInstalled(status.Target))
            {
                continue;
            }

            PluginStatuses.Add(status);
        }

        OnPropertyChanged(nameof(HasPluginStatuses));
        OnPropertyChanged(nameof(VisibleDefaultAgentOptions));
        RebuildQuotaAgentOptions();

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
        var restarted = okCount > 0 ? Workspace.RestartAllTerminalTabs() : 0;
        if (okCount == results.Count)
        {
            SettingsStatusMessage = restarted > 0
                ? $"플러그인 설치 완료 ({string.Join(", ", results.Select(r => r.Target))}) · 열린 터미널 {restarted}개 자동 재시작됨"
                : $"플러그인 설치 완료 ({string.Join(", ", results.Select(r => r.Target))})";
        }
        else
        {
            var summary = string.Join(" / ", results.Select(r => r.Message));
            SettingsStatusMessage = restarted > 0
                ? $"{summary} · 열린 터미널 {restarted}개 자동 재시작됨"
                : summary;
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
            var matchedWt = _workspaceState.GetAllWorktrees().FirstOrDefault(w => WorkspacePath.IsSame(w.Path, term.WorkingDirectory));
            if (matchedWt is not null)
            {
                usage = _worktreeContextService.GetTargetUsage(matchedWt.Id);
            }
            else
            {
                var matchedProj = _workspaceState.GetAllProjects().FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, term.WorkingDirectory));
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

        if (usage is not null && (!string.IsNullOrWhiteSpace(usage.ModelName) || !string.IsNullOrWhiteSpace(usage.Effort)))
        {
            (term.FocusedPane ?? term).ApplyHookSessionTelemetry(null, usage.ModelName, usage.Effort);
        }
    }

    public void ApplyHookSessionTelemetry(
        string? terminalKey,
        string? worktreeId,
        string? cwd,
        AgentType? agent,
        string? permissionMode,
        string? model,
        string? effort)
    {
        if (_isShuttingDown)
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            foreach (var tab in Workspace.Tabs)
            {
                if (tab is not TerminalTabViewModel root)
                {
                    continue;
                }

                foreach (var pane in root.AllPanes)
                {
                    var matched =
                        (!string.IsNullOrWhiteSpace(terminalKey) &&
                         string.Equals(pane.TabKey, terminalKey.Trim(), StringComparison.OrdinalIgnoreCase))
                        || (string.IsNullOrWhiteSpace(terminalKey) &&
                            !string.IsNullOrWhiteSpace(worktreeId) &&
                            string.Equals(pane.WorktreeId, worktreeId.Trim(), StringComparison.OrdinalIgnoreCase))
                        || (string.IsNullOrWhiteSpace(terminalKey) &&
                            string.IsNullOrWhiteSpace(worktreeId) &&
                            !string.IsNullOrWhiteSpace(cwd) &&
                            WorkspacePath.IsSame(pane.WorkingDirectory, cwd));

                    if (!matched)
                    {
                        continue;
                    }

                    if (agent.HasValue && !pane.ActiveAgentType.HasValue)
                    {
                        pane.UpdateDetectedAgent(agent.Value);
                    }

                    pane.ApplyHookSessionTelemetry(permissionMode, model, effort);
                }
            }
        });
    }

    /// <summary>The project a worktree-less "open" in the empty workspace card acts on: the selected one, else the active scope's, else the first.</summary>
    private ProjectModel? ResolveCurrentProject() =>
        !string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId)
            ? _workspaceState.GetProject(Sidebar.SelectedProjectId)
            : (!string.IsNullOrWhiteSpace(Workspace.ActiveProjectId)
                ? _workspaceState.GetProject(Workspace.ActiveProjectId)
                : _workspaceState.GetAllProjects().FirstOrDefault());

    public string EmptyWorkspaceActionLabel => IsChatOpenMode ? "시작하기" : "터미널 열기";

    [RelayCommand]
    public void OpenCurrentWorkspaceTerminal()
    {
        if (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) &&
            _workspaceState.GetWorktree(Sidebar.SelectedWorktreeId) is { } wt)
        {
            _ = OpenWorkspaceInCurrentModeAsync(wt.Path, wt.Name, wt.ProjectId, wt.Id);
            return;
        }

        var project = ResolveCurrentProject();
        if (project is not null)
        {
            _ = OpenWorkspaceInCurrentModeAsync(project.RootPath, project.Name, project.Id, worktreeId: null, autoOpened: true);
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

        _ = OpenWorkspaceTerminalAsync(info.WorkingDirectory, info.Label, info.ProjectId, FindWorktreeIdForPath(info.WorkingDirectory), openNew: () =>
        {
            var (resumeCmd, resumeId) = ResolveResumeCommandForDirectory(info.WorkingDirectory);
            var effectiveCmd = resumeCmd ?? info.ResumeCommand;
            var effectiveSessionId = resumeId ?? info.SessionId;
            if (!string.IsNullOrWhiteSpace(info.ProjectId))
            {
                Workspace.SwitchProjectScope(info.ProjectId, FindWorktreeIdForPath(info.WorkingDirectory));
            }

            OpenPowerShellForPath(info.WorkingDirectory, info.Label, effectiveCmd, effectiveSessionId, info.ProjectId);
        });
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

    /// <summary>
    /// Ctrl+B w / a: the arrow keys move a mark through the sidebar's workspaces / agents (the window takes the
    /// keyboard meanwhile). Enter switches to the marked one; Esc or any other key leaves everything as it was.
    /// Nothing is opened on the way: passing over a workspace must not start its terminal, resume its agent or
    /// mark a finished run as seen. The `pylon` TUI works the same way.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKeyboardNavActive))]
    [NotifyPropertyChangedFor(nameof(KeyboardNavHint))]
    private KeyboardNavMode _keyboardNav;

    // The list as it was when the mode started, so a refresh in between cannot move the mark.
    private IReadOnlyList<(ProjectModel Project, WorktreeModel? Worktree)> _workspaceNavOrder = [];
    private List<string> _agentNavKeys = [];
    private int _navIndex = -1;
    private bool _navShowedSidebar; // the sidebar was hidden and is shown only for the walk

    public bool IsKeyboardNavActive => KeyboardNav != KeyboardNavMode.None;

    public string KeyboardNavHint => KeyboardNav == KeyboardNavMode.Agents
        ? "에이전트 이동  ↑ ↓ 고르기  ·  Enter 전환  ·  Esc 취소"
        : "작업공간 이동  ↑ ↓ 고르기  ·  Enter 전환  ·  Esc 취소";

    public void StartKeyboardNav(KeyboardNavMode mode)
    {
        KeyboardNav = mode;
        bool IsSelected(string projectId, string? worktreeId) => !string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId)
            ? string.Equals(worktreeId, Sidebar.SelectedWorktreeId, StringComparison.OrdinalIgnoreCase)
            : worktreeId is null && string.Equals(projectId, Sidebar.SelectedProjectId, StringComparison.OrdinalIgnoreCase);

        if (mode == KeyboardNavMode.Workspaces)
        {
            // A collapsed or hidden section is skipped, like a collapsed group: its rows are not on screen to be marked.
            _workspaceNavOrder = KeyboardNavOrder.Workspaces(
                Sidebar.IsScratchVisible && Sidebar.IsScratchExpanded ? Sidebar.ScratchPads : [], Sidebar.GroupedProjects);
            _navIndex = _workspaceNavOrder.ToList().FindIndex(w => IsSelected(w.Project.Id, w.Worktree?.Id));
        }
        else if (mode == KeyboardNavMode.Agents)
        {
            var agents = Sidebar.AgentActivityGroups.SelectMany(g => g.Items).ToList();
            _agentNavKeys = agents.Select(a => a.Key).ToList();
            _navIndex = agents.FindIndex(a => IsSelected(a.ProjectId, a.WorktreeId));
        }

        if (mode != KeyboardNavMode.None && !IsLeftSidebarVisible)
        {
            // The walk happens in the sidebar: show it until the walk ends.
            IsLeftSidebarVisible = true;
            _navShowedSidebar = true;
        }

        ShowNavCursor();
    }

    public void StepKeyboardNav(int delta)
    {
        if (KeyboardNav == KeyboardNavMode.Workspaces)
        {
            _navIndex = KeyboardNavOrder.Step(_workspaceNavOrder.Count, _navIndex, delta);
        }
        else if (KeyboardNav == KeyboardNavMode.Agents)
        {
            _navIndex = KeyboardNavOrder.Step(_agentNavKeys.Count, _navIndex, delta);
        }

        ShowNavCursor(); // only the mark moves
    }

    private void ShowNavCursor()
    {
        if (KeyboardNav == KeyboardNavMode.Workspaces && _navIndex >= 0 && _navIndex < _workspaceNavOrder.Count)
        {
            var (project, worktree) = _workspaceNavOrder[_navIndex];
            Sidebar.SetNavCursor(projectId: worktree is null ? project.Id : null, worktreeId: worktree?.Id);
        }
        else if (KeyboardNav == KeyboardNavMode.Agents && _navIndex >= 0 && _navIndex < _agentNavKeys.Count)
        {
            Sidebar.SetNavCursor(agentKey: _agentNavKeys[_navIndex]);
        }
        else
        {
            Sidebar.SetNavCursor();
        }
    }

    /// <param name="commit">True for Enter: switch to the marked workspace / agent. False: change nothing.</param>
    public void EndKeyboardNav(bool commit = false)
    {
        if (!IsKeyboardNavActive)
        {
            return;
        }

        var mode = KeyboardNav;
        var index = _navIndex;
        Sidebar.SetNavCursor();
        // Leave the mode first: while it is on, a newly shown terminal is kept from taking the keyboard.
        KeyboardNav = KeyboardNavMode.None;
        if (_navShowedSidebar)
        {
            _navShowedSidebar = false;
            IsLeftSidebarVisible = false;
        }

        if (commit && mode == KeyboardNavMode.Workspaces && index >= 0 && index < _workspaceNavOrder.Count)
        {
            if (_workspaceNavOrder[index].Worktree is { } worktree)
            {
                Sidebar.SelectWorktreeCommand.Execute(worktree);
            }
            else
            {
                Sidebar.SelectProjectCommand.Execute(_workspaceNavOrder[index].Project);
            }
        }
        else if (commit && mode == KeyboardNavMode.Agents && index >= 0 && index < _agentNavKeys.Count)
        {
            var agent = Sidebar.AgentActivityGroups.SelectMany(g => g.Items)
                .FirstOrDefault(a => string.Equals(a.Key, _agentNavKeys[index], StringComparison.OrdinalIgnoreCase));
            if (agent is not null)
            {
                Sidebar.SelectAgentActivityCommand.Execute(agent);
            }
        }

        var terminal = Workspace.ActiveTab as TerminalTabViewModel;
        (terminal?.FocusedPane ?? terminal)?.RequestTerminalFocus();
    }

    public void ExecutePrefixCommand(string action)
    {
        SetPrefixModeActive(false);

        var activeTerm = Workspace.ActiveTab as TerminalTabViewModel;
        var focusedPane = activeTerm?.FocusedPane ?? activeTerm;
        var activeChat = Workspace.ActiveTab as DocumentWorkspaceTabViewModel;
        var focusedChatPane = activeChat?.FocusedPane ?? activeChat;
        var chatFocused = focusedChatPane?.Document is AgentChatTabViewModel;

        switch (action)
        {
            case "splitHorizontal":
                if (chatFocused && activeChat is not null)
                {
                    SplitFocusedChat(activeChat, WorkspaceSplitOrientation.Horizontal);
                }
                else
                {
                    focusedPane?.SplitHorizontalCommand.Execute(null);
                }
                break;
            case "splitVertical":
                if (chatFocused && activeChat is not null)
                {
                    SplitFocusedChat(activeChat, WorkspaceSplitOrientation.Vertical);
                }
                else
                {
                    focusedPane?.SplitVerticalCommand.Execute(null);
                }
                break;
            case "prevPane":
                if (focusedPane is not null)
                {
                    focusedPane.FocusRelativePane(-1);
                }
                else if (chatFocused && focusedChatPane is not null)
                {
                    focusedChatPane.FocusRelativePane(-1);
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
                else if (chatFocused && focusedChatPane is not null)
                {
                    focusedChatPane.FocusRelativePane(1);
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
                else if (chatFocused && focusedChatPane is not null)
                {
                    focusedChatPane.CloseCurrentPane();
                }
                else if (Workspace.ActiveTab is not null)
                {
                    Workspace.CloseTabByUser(Workspace.ActiveTab);
                }
                break;
            case "newWork":
                OpenQuickNewWork();
                break;
            case "addWorkspace":
                Sidebar.OpenAddProjectDialogCommand.Execute(null);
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
            case "navWorkspaces":
                StartKeyboardNav(KeyboardNavMode.Workspaces);
                break;
            case "navAgents":
                StartKeyboardNav(KeyboardNavMode.Agents);
                break;
            case "navPrev":
                StepKeyboardNav(-1);
                break;
            case "navNext":
                StepKeyboardNav(1);
                break;
            case "navEnd":
                EndKeyboardNav();
                break;
            case "navCommit":
                EndKeyboardNav(commit: true);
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
    public void OpenQuickNewWork()
    {
        QuickNewWorkProjects.Clear();
        foreach (var project in _workspaceState.GetAllProjects())
        {
            QuickNewWorkProjects.Add(new QuickWorkProjectOption(project.Id, project.Name, project.RootPath));
        }

        QuickNewWorkName = string.Empty;
        QuickNewWorkFolderName = string.Empty;
        QuickNewWorkError = null;
        IsQuickNewWorkDialogOpen = true;
    }

    [RelayCommand]
    public void CancelQuickNewWork()
    {
        IsQuickNewWorkDialogOpen = false;
        QuickNewWorkError = null;
    }

    [RelayCommand]
    public async Task ConfirmQuickNewWorkAsync()
    {
        var selected = QuickNewWorkProjects.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0)
        {
            QuickNewWorkError = "최소 1개 이상의 작업공간을 선택해 주세요.";
            return;
        }

        var (isValidFolder, resolvedFolder, folderError) = PylonPaths.ValidateOrGenerateWorkFolderName(QuickNewWorkFolderName);
        if (!isValidFolder)
        {
            QuickNewWorkError = folderError;
            return;
        }

        IsCreatingQuickWork = true;
        QuickNewWorkError = null;
        try
        {
            var title = string.IsNullOrWhiteSpace(QuickNewWorkName)
                ? $"work-{resolvedFolder}"
                : QuickNewWorkName.Trim();

            var work = await CreateQuickWorkAsync(
                title,
                selected.Select(p => p.ProjectId).ToList(),
                resolvedFolder);

            IsQuickNewWorkDialogOpen = false;
            if (work is not null)
            {
                StatusMessage = $"새 작업 '{work.Title}' ({work.EffectiveFolderName}) 생성 및 워크트리 {selected.Count}개 준비 완료";
            }
        }
        catch (Exception ex)
        {
            QuickNewWorkError = ex.Message;
        }
        finally
        {
            IsCreatingQuickWork = false;
        }
    }

    public async Task<WorkModel?> CreateQuickWorkAsync(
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

        var (isValidFolder, resolvedFolder, folderError) = PylonPaths.ValidateOrGenerateWorkFolderName(folderName);
        if (!isValidFolder)
        {
            throw new ArgumentException(folderError ?? "작업 폴더 이름이 올바르지 않습니다.", nameof(folderName));
        }

        var normalizedTitle = string.IsNullOrWhiteSpace(title)
            ? $"work-{resolvedFolder}"
            : title.Trim();

        var work = _workspaceState.AddWork(new WorkCreateRequest(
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
                    workId: work.Id);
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
                        WorkId: work.Id,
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
                    WorkId: work.Id,
                    TaskSummary: normalizedTitle));
            }
        }

        await ApplyScopeAsync(new WorkScopeOption(work.Id, work.Title, false, work.Id));
        return work;
    }

    [RelayCommand]
    public async Task CloseActiveWorkAsync()
    {
        var workId = SelectedScope?.IsAll == false ? SelectedScope.WorkId : null;
        if (string.IsNullOrWhiteSpace(workId))
        {
            return;
        }

        var result = await CompleteWorkAsync(workId, removeWorktrees: true);
        if (result.Succeeded)
        {
            var allScope = ScopeOptions.FirstOrDefault(s => s.IsAll) ?? WorkScopeOption.All;
            await ApplyScopeAsync(allScope, autoOpenFirstWorktree: false, autoOpenDefaultTerminal: false);
            _dispatcher.Invoke(() => StatusMessage = result.Message);
        }
    }

    public async Task<IReadOnlyList<WorktreeVerifyResultItem>> VerifyActiveWorkAllAsync()
    {
        var workId = SelectedScope?.IsAll == false ? SelectedScope.WorkId : null;
        if (string.IsNullOrWhiteSpace(workId))
        {
            StatusMessage = "작업을 선택한 뒤 전체 검증을 실행할 수 있습니다.";
            return [];
        }

        var worktrees = _workspaceState.GetWorktreesForWork(workId);
        if (worktrees.Count == 0)
        {
            StatusMessage = "검증할 워크트리가 없습니다.";
            return [];
        }

        Inspector.IsVerifyingWorkAll = true;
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
            _dispatcher.Invoke(() => Inspector.IsVerifyingWorkAll = false);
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

    public void OpenActiveWorkGraph()
    {
        var workId = SelectedScope?.IsAll == false ? SelectedScope.WorkId : null;
        if (string.IsNullOrWhiteSpace(workId))
        {
            StatusMessage = "작업 스코프를 선택한 뒤 작업 그래프를 열 수 있습니다.";
            return;
        }

        var snapshot = _workspaceState.BuildWorkGraph(workId);
        if (snapshot is not null)
        {
            Workspace.OpenOrFocusWorkGraph(
                snapshot,
                ApproveWorkFromGraph,
                SelectWorktreeFromGraph,
                OpenAgentTerminalById,
                OpenPowerShellForPath,
                ResumeWorktreeInTerminal);
            StatusMessage = $"작업 그래프 열기: {snapshot.WorkTitle}";
        }
    }

    [RelayCommand]
    public void OpenGroupChat()
    {
        var activeWorkId = SelectedScope?.IsAll == false ? SelectedScope.WorkId : null;
        if (!string.IsNullOrWhiteSpace(activeWorkId))
        {
            OpenWorkGroupChat(activeWorkId);
            return;
        }

        Workspace.OpenOrFocusGroupChat(
            "general",
            "그룹챗 · #일반",
            "메인 비서 · /work @작업공간 로 작업방 생성",
            _workspaceState,
            CreateWorkRoomFromChatAsync,
            InviteProjectsToWorkRoomAsync,
            MentionWorktreeInWorkRoomAsync,
            SendToOrchestratorFromChatAsync);
        StatusMessage = "그룹챗(#일반) 열기";
    }

    public GroupChatTabViewModel OpenWorkGroupChat(string workId)
    {
        var work = _workspaceState.GetWork(workId);
        var title = work is not null ? $"그룹챗 · {work.Title}" : $"그룹챗 · {workId}";
        var subtitle = work is not null
            ? $"{work.StatusText} · 참여 작업공간 {work.RelatedProjectIds.Count}"
            : "작업 그룹챗";

        var tab = Workspace.OpenOrFocusGroupChat(
            workId,
            title,
            subtitle,
            _workspaceState,
            CreateWorkRoomFromChatAsync,
            InviteProjectsToWorkRoomAsync,
            MentionWorktreeInWorkRoomAsync,
            SendToOrchestratorFromChatAsync);
        StatusMessage = $"작업 그룹챗 열기: {work?.Title ?? workId}";
        return tab;
    }

    public async Task<WorkModel?> CreateWorkRoomFromChatAsync(IReadOnlyList<string> projectNames, string prompt)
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
        var work = _workspaceState.AddWork(new WorkCreateRequest(
            Title: title,
            Summary: trimmedPrompt,
            Status: WorkStatus.InProgress,
            RelatedProjectIds: matchedProjects.Select(p => p.Id).ToList(),
            ParticipantBotIds: [_workspaceState.GetChiefBot().Id],
            IsApprovalPending: false));

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            work.Id,
            ChatMessageSenderKind.System,
            "시스템",
            $"작업방이 생성되었습니다. 참여 작업공간: {string.Join(", ", matchedProjects.Select(p => "@" + p.Name))}\r\n업무: {trimmedPrompt}",
            DateTimeOffset.Now));

        await CreateAndDispatchWorktreesAsync(work.Id, matchedProjects, trimmedPrompt);

        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            "general",
            ChatMessageSenderKind.Orchestrator,
            _workspaceState.GetChiefBot().Name,
            $"'{work.Title}' 작업방을 생성하고 {string.Join(", ", matchedProjects.Select(p => "@" + p.Name))} 워크트리에 작업을 시작했습니다.",
            DateTimeOffset.Now));

        var scopeOption = new WorkScopeOption(work.Id, work.Title, false, work.Id);
        await ApplyScopeAsync(scopeOption);

        OpenWorkGroupChat(work.Id);
        return work;
    }

    public async Task InviteProjectsToWorkRoomAsync(string workId, IReadOnlyList<string> projectNames, string prompt)
    {
        var work = _workspaceState.GetWork(workId);
        if (work is null)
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
                workId,
                ChatMessageSenderKind.System,
                "시스템",
                $"초대할 작업공간을 찾지 못했습니다: {string.Join(", ", projectNames)}",
                DateTimeOffset.Now,
                IsError: true));
            return;
        }

        _workspaceState.UpdateWork(workId, new WorkUpdateRequest(
            AddProjectIds: matchedProjects.Select(p => p.Id).ToList()));

        var trimmedPrompt = string.IsNullOrWhiteSpace(prompt) ? "연관 작업공간 추가 조사" : prompt.Trim();
        _workspaceState.AppendChatMessage(new ChatMessageModel(
            $"msg-{Guid.NewGuid():N}",
            workId,
            ChatMessageSenderKind.System,
            "시스템",
            $"{string.Join(", ", matchedProjects.Select(p => "@" + p.Name))} 작업공간이 작업방에 초대되었습니다. ({trimmedPrompt})",
            DateTimeOffset.Now));

        await CreateAndDispatchWorktreesAsync(workId, matchedProjects, trimmedPrompt);
    }

    private async Task CreateAndDispatchWorktreesAsync(string workId, IReadOnlyList<ProjectModel> projects, string prompt)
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
                    workId: workId);
                createdWt = gitWt ?? _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    project.Id,
                    wtName,
                    branchName,
                    Purpose: prompt,
                    WorkId: workId,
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
                    WorkId: workId,
                    TaskSummary: prompt));
            }

            if (createdWt is not null)
            {
                ResumeWorktreeInTerminal(createdWt.Id);
            }
        }
    }

    private Task MentionWorktreeInWorkRoomAsync(string workId, string projectName, string prompt)
    {
        var allProjects = _workspaceState.GetAllProjects();
        var project = allProjects.FirstOrDefault(p =>
            string.Equals(p.Name, projectName.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Id, projectName.Trim(), StringComparison.OrdinalIgnoreCase));

        var wt = _workspaceState.GetWorktreesForWork(workId)
            .FirstOrDefault(w =>
                (project is not null && string.Equals(w.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(w.Name, projectName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (wt is null)
        {
            _workspaceState.AppendChatMessage(new ChatMessageModel(
                $"msg-{Guid.NewGuid():N}",
                workId,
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
            workId,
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
    private void SelectWorkOpenProject(WorkOpenProjectSummary? summary)
    {
        if (summary is null)
        {
            return;
        }

        FocusWorkProject(summary.ProjectId);
    }

    public async Task InitializeAsync(
        string? initialWorkId = null,
        bool restoreOpenTabs = true,
        bool autoOpenInitialTab = true)
    {
        RebuildScopeOptions();
        var savedUi = initialWorkId is null ? _workspaceState.InitialUiState : null;

        WorkScopeOption? target;
        if (initialWorkId is not null)
        {
            target = ScopeOptions.FirstOrDefault(s => s.WorkId == initialWorkId)
                ?? ScopeOptions.FirstOrDefault();
        }
        else if (savedUi is not null)
        {
            target = savedUi.IsAllScope
                ? ScopeOptions.FirstOrDefault(s => s.IsAll)
                : ScopeOptions.FirstOrDefault(s => string.Equals(s.WorkId, savedUi.LastSelectedWorkId, StringComparison.OrdinalIgnoreCase))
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

        if (RestoreLastViewedWorkspaceOnStart && restoreOpenTabs && initialWorkId is null)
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
        _ = SyncScratchAsync();
        _gitHeadWatcher.SyncWatchedTargets(_workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
        _ = RefreshAllProjectsRemoteSyncAsync();
        _ = PublishWorktreeHygieneAsync();
        PublishAttentionQueue();
        PublishUsageLedger();
        _ = PublishPrTrafficAsync();
        StartPrTrafficRefresh();
        _ = PublishInstructionHealthAsync();
        _ = PublishSafetyScanAsync();
        if (_autoRefreshQuotasOnInit)
        {
            _ = Task.Run(() => _agentQuotaService.RefreshAllAsync(includeCliCommands: true));
        }
    }

    /// <summary>
    /// Reopens the workspace last viewed in this app or the `pylon` TUI, exactly as if it was clicked:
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

    partial void OnSelectedScopeChanged(WorkScopeOption? value)
    {
        if (_suppressScopeChange || value is null)
        {
            return;
        }

        _ = ApplyScopeAsync(value);
    }

    public async Task ApplyScopeAsync(
        WorkScopeOption scope,
        bool autoOpenFirstWorktree = true,
        bool autoOpenDefaultTerminal = true)
    {
        _suppressScopeChange = true;
        try
        {
            SelectedScope = scope;
        }
        finally
        {
            _suppressScopeChange = false;
        }

        lock (_stateChangeUiSync)
        {
            Sidebar.RefreshForScope(scope.WorkId);
            RefreshActiveWorkOpenProjects(scope.WorkId);
        }
        await Inspector.SetScopeAsync(scope.WorkId);

        if (!scope.IsAll && !string.IsNullOrWhiteSpace(scope.WorkId))
        {
            var firstWorktree = _workspaceState.GetWorktreesForWork(scope.WorkId).FirstOrDefault();
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedWorktreeId = firstWorktree?.Id;
            if (autoOpenFirstWorktree && firstWorktree is not null)
            {
                ResumeWorktreeInTerminal(firstWorktree.Id, autoOpened: true);
            }

            StatusMessage = $"작업 전환: {scope.DisplayName} ({ActiveWorkOpenProjectsSummary})";
            PersistAppState();
            return;
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedWorktreeId = null;
        if (autoOpenDefaultTerminal && Workspace.Tabs.Count == 0)
        {
            OpenAgentTerminal(_workspaceState.GetChiefBot());
        }

        StatusMessage = "전체 스코프 — 작업공간 · 전체 작업 현황";
        PersistAppState();
    }

    public void SwitchScopeByWorkId(string? workId)
    {
        var option = string.IsNullOrWhiteSpace(workId)
            ? ScopeOptions.FirstOrDefault(s => s.IsAll)
            : ScopeOptions.FirstOrDefault(s => string.Equals(s.WorkId, workId, StringComparison.OrdinalIgnoreCase));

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
        DisposeAutomations();
        DisposeTeamOffice();
        _layoutSync?.Dispose();
        StopPrTrafficRefresh();
        _daemonAgentPollCts.Cancel();
        _gitHeadWatcher.BranchChanged -= OnGitHeadBranchChanged;
        _gitHeadWatcher.Dispose();
        _workspaceFileWatcher.FilesChanged -= OnWorkspaceFilesChanged;
        _workspaceFileWatcher.Dispose();
        Inspector.PropertyChanged -= OnInspectorPropertyChanged;
        Workspace.PersistAllBotSessions();
        PersistAppState(force: true);
        // A-plan shutdown: kill plain shells without an active agent, keep active agent sessions
        // detached in the daemon, and stop the daemon right away when no sessions remain.
        Workspace.CloseAll(detachOnly: true, preserveActiveAgentsOnly: true);
        StopDaemonIfEmptyOnShutdown();
        Inspector.CancelPendingOperations(InspectorShutdownWaitTimeoutMs);
    }

    private void StopDaemonIfEmptyOnShutdown()
    {
        if (!Workspace.UsesTerminalDaemon)
        {
            return;
        }

        try
        {
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var remaining = PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 400)
                .GetAwaiter()
                .GetResult();
            if (remaining.Count == 0)
            {
                PylonTerminalDaemonClient.StopDaemonAsync(pipeName: pipeName, timeoutMs: 600)
                    .GetAwaiter()
                    .GetResult();
            }
        }
        catch
        {
            // Best-effort cleanup on shutdown; never block app exit.
        }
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
                SelectedScope?.WorkId,
                SelectedScope?.IsAll ?? false,
                Workspace.CapturePersistedTabs(),
                Workspace.ActiveTab?.TabKey,
                Workspace.HasSplitTab ? Workspace.SplitTab?.TabKey : null,
                Workspace.HasSplitTab ? Workspace.SplitOrientation.ToString() : null,
                _scratchRootPath,
                _defaultAgent,
                GetDisabledQuotaAgentsForPersistence(),
                _daemonOrphanIdleMinutes,
                _agentOpenMode,
                _webLinkOpenMode,
                _terminalScrollSpeed);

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

                // A worktree's tab comes back under its own key, so it reattaches to its daemon session
                // (detached when the app closed) instead of resuming the agent again in a second session.
                case PersistedTabKind.PowerShellTerminal
                    when TerminalSessionKey.TryGetWorktreeId(entry.TabKey, out var resumeWorktreeId) &&
                         _workspaceState.GetWorktree(resumeWorktreeId) is { } resumeWorktree:
                    restoredTerminal = OpenWorktreeResumeTab(resumeWorktree);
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

                case PersistedTabKind.AgentChat when !string.IsNullOrWhiteSpace(entry.WorkingDirectory):
                    if (Directory.Exists(entry.WorkingDirectory))
                    {
                        Workspace.OpenOrFocusAgentChat(
                            entry.WorkingDirectory,
                            entry.Title,
                            ResolveProjectIdForPath(entry.WorkingDirectory),
                            entry.Label,
                            agent: Pylon.Core.Chat.AgentChatAgents.Parse(entry.Agent));
                    }

                    break;
            }

            // The layout shared with the TUI is the latest one; state.json's copy is for tabs it does not cover.
            var layoutRestored = restoredTerminal is not null && _layoutSync?.ApplyShared(restoredTerminal) == true;
            layoutRestored = layoutRestored || restoredTerminal is not null && entry.TerminalLayout is { } savedLayout &&
                restoredTerminal.RestoreLayout(
                    savedLayout,
                    dir => WorkspacePath.IsSame(dir, restoredTerminal.WorkingDirectory)
                        ? (null, null)
                        : ResolveResumeCommandForDirectory(dir),
                    entry.TabKey);

            if (restoredTerminal is not null && !layoutRestored && entry.HasTerminalSplit)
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
                    !WorkspacePath.IsSame(entry.TerminalSplitWorkingDirectory, restoredTerminal.WorkingDirectory))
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
        var currentWorkId = SelectedScope?.WorkId;
        ScopeOptions.Clear();
        ScopeOptions.Add(WorkScopeOption.All);

        foreach (var work in _workspaceState.GetWorks())
        {
            var hasRemainingWorktrees = _workspaceState.GetWorktreesForWork(work.Id).Count > 0;
            if (work.Status == WorkStatus.Completed &&
                !hasRemainingWorktrees &&
                !string.Equals(work.Id, currentWorkId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var displayTitle = work.Status == WorkStatus.Completed
                ? $"{work.Title} (종료됨)"
                : work.Title;
            ScopeOptions.Add(new WorkScopeOption(work.Id, displayTitle, false, work.Id));
        }

        _suppressScopeChange = true;
        try
        {
            SelectedScope = ScopeOptions.FirstOrDefault(s => s.WorkId == currentWorkId)
                ?? ScopeOptions.FirstOrDefault();
        }
        finally
        {
            _suppressScopeChange = false;
        }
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

    // Only the latest workspace click counts: a worktree click that first waits for a scope switch
    // must not override a click made meanwhile.
    private int _workspaceSelectRequest;

    private void OnProjectClicked(object? sender, ProjectModel project)
    {
        ++_workspaceSelectRequest;
        Sidebar.SelectedBotId = null;
        Sidebar.SelectedProjectId = project.Id;
        Sidebar.SelectedWorktreeId = null;
        Sidebar.MarkAgentActivityReviewed($"proj:{project.Id}");
        Sidebar.ClearDetachedAgent($"proj:{project.Id}");
        Workspace.SwitchProjectScope(project.Id);
        LastViewStore.Write(project.Id, null, "app");
        _ = Inspector.LoadProjectAsync(project);
        var isScratch = ScratchFolder.IsScratch(project.RootPath);
        if (isScratch)
        {
            try
            {
                RefreshScratchHarness(project.RootPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusMessage = $"낙서 지침 파일을 쓰지 못했습니다: {ex.Message}";
            }
        }

        _ = OpenWorkspaceInCurrentModeAsync(project.RootPath, project.Name, project.Id, worktreeId: null, autoOpened: true);
    }

    private int _workspaceTerminalRequest;

    /// <summary>
    /// Shows the terminal of a workspace folder. One live terminal per workspace: an open tab there is
    /// focused, a session still running in the daemon (another window, the TUI) is attached as it is,
    /// and only when neither exists does <paramref name="openNew"/> open one (resuming its agent).
    /// Without this, a second process would resume the same conversation, and a closed terminal would
    /// come back on the next sidebar click.
    /// </summary>
    private async Task OpenWorkspaceTerminalAsync(string path, string label, string? projectId, string? worktreeId, Action openNew)
    {
        // Only the latest request counts: a click made while an earlier one waits on the daemon must not
        // be overtaken by it (that would open/focus the earlier workspace's terminal on top of this one).
        var request = ++_workspaceTerminalRequest;
        if (Workspace.FindTerminalForDirectory(path) is { } open)
        {
            if (!string.IsNullOrWhiteSpace(projectId))
            {
                Workspace.SwitchProjectScope(projectId, worktreeId);
            }

            if (Workspace.UsesTerminalDaemon)
            {
                var pipeNameExisting = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
                var existingSessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeNameExisting, timeoutMs: 600);
                _dispatcher.Invoke(() =>
                {
                    if (request != _workspaceTerminalRequest)
                    {
                        return;
                    }

                    AttachAutomationSessions(
                        existingSessions.Where(s => s.IsRunning && WorkspacePath.IsSame(s.WorkingDirectory, path)).ToList(),
                        path,
                        projectId,
                        worktreeId,
                        focus: false);
                    Workspace.FocusTerminal(open);
                });
                return;
            }

            Workspace.FocusTerminal(open);
            return;
        }

        if (Workspace.UsesTerminalDaemon)
        {
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 600);
            _dispatcher.Invoke(() =>
            {
                if (request != _workspaceTerminalRequest)
                {
                    return;
                }

                var liveInFolder = sessions
                    .Where(s => s.IsRunning && WorkspacePath.IsSame(s.WorkingDirectory, path))
                    .ToList();
                var liveNormal = liveInFolder
                    .Where(s => !TerminalSessionKey.IsAutomation(s.SessionKey))
                    .OrderByDescending(s => !string.IsNullOrWhiteSpace(s.ActiveAgent))
                    .FirstOrDefault();
                if (liveNormal is not null && Workspace.FindTerminalForDirectory(path) is null)
                {
                    if (!string.IsNullOrWhiteSpace(projectId))
                    {
                        Workspace.SwitchProjectScope(projectId, worktreeId);
                    }

                    Workspace.AttachToDaemonSession(liveNormal.SessionKey, liveNormal.WorkingDirectory, label, projectId, worktreeId, focus: true);
                    AttachAutomationSessions(liveInFolder, path, projectId, worktreeId, focus: false);
                    StatusMessage = $"실행 중인 터미널에 연결: {label}";
                    return;
                }

                var hasLiveAutomation = liveInFolder.Any(s => TerminalSessionKey.IsAutomation(s.SessionKey));
                if (hasLiveAutomation)
                {
                    if (!string.IsNullOrWhiteSpace(projectId))
                    {
                        Workspace.SwitchProjectScope(projectId, worktreeId);
                    }

                    AttachAutomationSessions(liveInFolder, path, projectId, worktreeId, focus: true);
                    var firstAuto = liveInFolder.First(s => TerminalSessionKey.IsAutomation(s.SessionKey));
                    var tabLabel = TerminalSessionKey.TryGetAutomationName(firstAuto.SessionKey, out var automationName)
                        ? automationName
                        : label;
                    StatusMessage = $"실행 중인 터미널에 연결: {tabLabel}";
                    return;
                }

                if (Workspace.FindTerminalForDirectory(path) is not null)
                {
                    return;
                }

                openNew();
            });
            return;
        }

        openNew();
    }

    /// <summary>Attaches automation sessions that belong to this folder but are not open as tabs yet.</summary>
    private void AttachAutomationSessions(
        IReadOnlyList<DaemonSessionInfo> sessions,
        string path,
        string? projectId,
        string? worktreeId,
        bool focus = true)
    {
        foreach (var session in sessions.Where(s => s.IsRunning && TerminalSessionKey.IsAutomation(s.SessionKey)))
        {
            if (Workspace.FindTerminalByKey(session.SessionKey) is not null)
            {
                continue;
            }

            var title = TerminalSessionKey.TryGetAutomationName(session.SessionKey, out var name)
                ? name
                : session.PaneName ?? session.DisplayName ?? Path.GetFileName(path);
            Workspace.AttachToDaemonSession(session.SessionKey, session.WorkingDirectory, title, projectId, worktreeId, focus);
        }
    }

    /// <summary>When the current workspace is on screen, pick up automation tabs the background core just opened.</summary>
    private void AttachVisibleAutomationSessions(IReadOnlyList<DaemonSessionInfo> sessions)
    {
        var path = (Workspace.ActiveTab as TerminalTabViewModel)?.InitialWorkingDirectory
            ?? _workspaceState.GetProject(Workspace.ActiveProjectId ?? string.Empty)?.RootPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        AttachAutomationSessions(
            sessions.Where(s => WorkspacePath.IsSame(s.WorkingDirectory, path)).ToList(),
            path,
            Workspace.ActiveProjectId,
            Workspace.ActiveTab?.AreaWorktreeId,
            focus: false);
    }

    private void OnWorktreeClicked(object? sender, WorktreeModel worktree)
    {
        _ = HandleWorktreeClickedAsync(worktree);
    }

    private async Task HandleWorktreeClickedAsync(WorktreeModel worktree)
    {
        var request = ++_workspaceSelectRequest;
        Sidebar.SelectedBotId = null;

        // If clicked from All scope (or another work) and this worktree belongs to a work, jump to that work scope first!
        if (!string.IsNullOrWhiteSpace(worktree.WorkId) &&
            !string.Equals(SelectedScope?.WorkId, worktree.WorkId, StringComparison.OrdinalIgnoreCase))
        {
            var work = _workspaceState.GetWork(worktree.WorkId);
            if (work is not null)
            {
                await ApplyScopeAsync(new WorkScopeOption(work.Id, work.Title, false, work.Id), autoOpenFirstWorktree: false);
            }
        }
        else if (string.IsNullOrWhiteSpace(worktree.WorkId) && !string.IsNullOrWhiteSpace(SelectedScope?.WorkId))
        {
            // A worktree without a work lives under its project in the all view.
            await ApplyScopeAsync(WorkScopeOption.All, autoOpenFirstWorktree: false);
        }

        if (request != _workspaceSelectRequest)
        {
            return; // another workspace was clicked while the scope switched
        }

        Sidebar.SelectedWorktreeId = worktree.Id;
        Sidebar.MarkAgentActivityReviewed($"wt:{worktree.Id}");
        Sidebar.ClearDetachedAgent($"wt:{worktree.Id}");
        Workspace.SwitchProjectScope(worktree.ProjectId, worktree.Id);
        LastViewStore.Write(worktree.ProjectId, worktree.Id, "app");
        _ = Inspector.LoadWorktreeAsync(worktree);
        if (IsChatOpenMode)
        {
            _workspaceState.SetWorktreeStatus(worktree.Id, WorkStatus.InProgress);
            _ = OpenWorkspaceInCurrentModeAsync(worktree.Path, worktree.Name, worktree.ProjectId, worktree.Id);
            return;
        }

        ResumeWorktreeInTerminal(worktree.Id, autoOpened: true);
    }

    private void OnPowerShellOpenRequested(object? sender, (string Path, string Label) args)
    {
        OpenPowerShellForPath(args.Path, args.Label);
        StatusMessage = $"PowerShell 열기: {args.Label}";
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

    private void OnBotWorkSelected(object? sender, WorkModel work)
    {
        SwitchScopeByWorkId(work.Id);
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

    public async Task<WorkCompletionResult> CompleteWorkAsync(string workId, bool removeWorktrees)
    {
        if (string.IsNullOrWhiteSpace(workId))
        {
            return new WorkCompletionResult(false, "완료할 작업 ID가 비어 있습니다.");
        }

        var work = _workspaceState.GetWork(workId);
        if (work is null)
        {
            return new WorkCompletionResult(false, $"작업 '{workId}'을(를) 찾을 수 없습니다.");
        }

        var worktrees = _workspaceState.GetWorktreesForWork(workId);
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
                    // Original project root is never removed on disk, but detach the worktree entry from this work.
                    removedIds.Add(wt.Id);
                    continue;
                }

                if (!Directory.Exists(wt.Path))
                {
                    removedIds.Add(wt.Id);
                    continue;
                }

                await WorkspaceCleanupService.EndDaemonSessionsInAsync(wt.Path);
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

        var completed = _workspaceState.CompleteWork(workId, removedIds);
        var message = !completed
            ? $"작업 '{work.Title}' 완료 처리에 실패했습니다."
            : removeWorktrees
                ? (failedCount > 0
                    ? $"작업 '{work.Title}' 완료 (워크트리 {removedIds.Count}개 정리, {failedCount}개 실패: {lastFailureMessage})"
                    : $"작업 '{work.Title}' 완료 및 워크트리·브랜치 {removedIds.Count}개 정리 완료")
                : $"작업 '{work.Title}'을(를) 완료 처리했습니다.";

        _dispatcher.Invoke(() => StatusMessage = message);
        return new WorkCompletionResult(completed, message, removedIds.Count, failedCount);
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

        // The script that would run is the one checked out in this worktree, not the project root.
        var script = WorktreeSetupConfirmation.ReadScript(worktree.Path);
        var decision = WorktreeSetupConfirmation.Decide(new WorktreeSetupRequest(
            project.SetupCommand,
            script,
            project.ApprovedSetupScriptHash,
            CanPrompt: ConfirmWorktreeSetupScript is not null));

        if (decision.Action == WorktreeSetupAction.NeedsConfirmation)
        {
            var prompt = WorktreeSetupConfirmation.BuildPrompt(decision, worktree.Name, worktree.BranchName);
            var accepted = prompt is not null && AskWorktreeSetupConfirmation(prompt);
            // Re-read only after a yes. The bytes can change while the dialog is open, and a decline
            // does not need another look at the file.
            var current = accepted ? WorktreeSetupConfirmation.ReadScript(worktree.Path) : null;
            decision = WorktreeSetupConfirmation.AfterAnswer(decision, accepted, current);
            if (decision.Action == WorktreeSetupAction.RunApprovedScript &&
                decision.Script is { IsReadable: true } approved)
            {
                _workspaceState.ApproveWorktreeSetupScript(project.Id, approved.ContentHash);
            }
        }

        var command = decision.Command;
        if (string.IsNullOrWhiteSpace(command))
        {
            NoteSkippedWorktreeSetup(worktree, decision);
            return;
        }

        _dispatcher.Invoke(() => StatusMessage = $"워크트리 셋업 실행 중: {worktree.Name} ({command})");
        _ = Task.Run(async () =>
        {
            var result = await _setupCommandRunner(worktree.Path, command, CancellationToken.None);
            _dispatcher.Invoke(() =>
            {
                StatusMessage = result.Succeeded
                    ? $"워크트리 셋업 완료: {worktree.Name}"
                    : $"워크트리 셋업 실패 ({worktree.Name}, exit {result.ExitCode})";
            });
        });
    }

    private void NoteSkippedWorktreeSetup(WorktreeModel worktree, WorktreeSetupDecision decision)
    {
        var message = decision.Action switch
        {
            WorktreeSetupAction.SkipUnapproved when decision.DiffersFromApprovedVersion =>
                $"워크트리 셋업을 건너뜀: {worktree.Name} (.pylon/setup.ps1이 승인한 버전과 달라 확인 없이 실행하지 않습니다)",
            WorktreeSetupAction.SkipUnapproved =>
                $"워크트리 셋업을 건너뜀: {worktree.Name} (.pylon/setup.ps1은 확인 후에만 실행됩니다)",
            WorktreeSetupAction.SkipUnreadable =>
                $"워크트리 셋업을 건너뜀: {worktree.Name} (.pylon/setup.ps1: {decision.Script?.ReadError ?? "읽지 못했습니다."})",
            WorktreeSetupAction.Declined =>
                $"워크트리 셋업을 건너뜀: {worktree.Name} (스크립트 실행을 거부했습니다)",
            WorktreeSetupAction.ChangedWhileAsking =>
                $"워크트리 셋업을 건너뜀: {worktree.Name} (확인하는 동안 .pylon/setup.ps1 내용이 바뀌었습니다)",
            _ => null
        };

        if (message is null)
        {
            return;
        }

        _dispatcher.Invoke(() => StatusMessage = message);
    }

    private bool AskWorktreeSetupConfirmation(WorktreeSetupPrompt prompt)
    {
        var handler = ConfirmWorktreeSetupScript;
        if (handler is null)
        {
            return false;
        }

        var accepted = false;
        _dispatcher.Invoke(() =>
        {
            accepted = handler(prompt);
        });
        return accepted;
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
                await WorkspaceCleanupService.EndDaemonSessionsInAsync(wt.Path);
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
                    string.Equals(t.TabKey, TerminalSessionKey.ForWorktree(worktreeId), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.AreaWorktreeId, worktreeId, StringComparison.OrdinalIgnoreCase) ||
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

    /// <summary>
    /// A workspace was removed from the list: close its terminals (and its worktrees' terminals),
    /// then end whatever is still left for it in the terminal daemon (detached agents, other windows).
    /// </summary>
    private void OnAgentHookCompleted(object? sender, AgentHookCompletedEventArgs args)
    {
        if (_isShuttingDown)
        {
            return;
        }

        // The focused real-path target is continuously monitored by _workspaceFileWatcher.
        // Invalidate cached snapshots for background targets so switching to them reloads fresh state.
        _dispatcher.Invoke(() =>
        {
            if (Inspector.IsActiveTargetRealPath)
            {
                Inspector.InvalidateCachedPath(args.TargetPath);
            }
            else
            {
                _ = Inspector.RefreshAfterAgentHookAsync(args.TargetPath);
            }

            if (!string.IsNullOrWhiteSpace(args.TargetPath) && ScratchFolder.IsScratch(args.TargetPath))
            {
                Sidebar.RefreshScratchAutomations();
                Inspector.RefreshDailyMemoryCleanupStatus();
            }
        });
    }

    private void OnProjectDeleted(object? sender, ProjectDeletedEventArgs args)
    {
        if (_isShuttingDown)
        {
            return;
        }

        var project = args.Project;
        var worktreeIds = args.Worktrees.Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedKeys = worktreeIds.Select(AgentActivityBoard.WorktreeKey)
            .Append(AgentActivityBoard.ProjectKey(project.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var closedCount = 0;
        _dispatcher.Invoke(() =>
        {
            var isViewingBot = Inspector.TargetKind == InspectorTargetKind.Bot &&
                               !string.IsNullOrWhiteSpace(Sidebar.SelectedBotId);
            var wasViewingDeleted =
                string.Equals(Sidebar.SelectedProjectId, project.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Workspace.ActiveProjectId, project.Id, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(Sidebar.SelectedWorktreeId) && worktreeIds.Contains(Sidebar.SelectedWorktreeId)) ||
                (!string.IsNullOrWhiteSpace(Workspace.ActiveWorktreeId) && worktreeIds.Contains(Workspace.ActiveWorktreeId)) ||
                (Inspector.TargetKind == InspectorTargetKind.Project &&
                 !string.IsNullOrWhiteSpace(Inspector.ActiveTargetPath) &&
                 WorkspacePath.IsSame(Inspector.ActiveTargetPath, project.RootPath));
            var preDeleteSidebarOrder = wasViewingDeleted && !isViewingBot
                ? BuildSidebarWorkspaceSnapshot()
                : [];

            var matchingTabs = Workspace.Tabs
                .Where(t =>
                    string.Equals(t.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) ||
                    (t.AreaWorktreeId is { } areaWtId && worktreeIds.Contains(areaWtId)) ||
                    (t is TerminalTabViewModel term &&
                     (string.Equals(term.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) ||
                      (term.WorktreeId is { } wtId && worktreeIds.Contains(wtId)))) ||
                    worktreeIds.Any(id => string.Equals(t.TabKey, $"wt-resume:{id}", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var tab in matchingTabs)
            {
                Workspace.CloseTab(tab);
                closedCount++;
            }

            foreach (var key in removedKeys)
            {
                Sidebar.ClearDetachedAgent(key);
            }

            ClearLastClosedAgentIfMatches(project.Id, project.RootPath, args.Worktrees);
            PruneRecentWorkspaces(project.Id, worktreeIds);

            if (wasViewingDeleted)
            {
                if (isViewingBot)
                {
                    if (string.Equals(Workspace.ActiveProjectId, project.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        Workspace.SwitchProjectScope(null);
                    }

                    LastViewStore.ClearIfMatches(project.Id);
                }
                else
                {
                    var nextTarget = ResolvePostDeleteNavigationTarget(project.Id, worktreeIds, preDeleteSidebarOrder);
                    NavigateAfterProjectDeletion(nextTarget, project.Id);
                }
            }
            else
            {
                LastViewStore.ClearIfMatches(project.Id);
            }
        });

        if (!Workspace.UsesTerminalDaemon)
        {
            return;
        }

        // Projects/worktrees still in the list stay in the lookup so a nested workspace keeps its own sessions.
        var projects = _workspaceState.GetAllProjects().Append(project).ToList();
        var worktrees = _workspaceState.GetAllWorktrees().Concat(args.Worktrees).ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300); // let the sessions closed above go first
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
                var killed = 0;
                foreach (var session in sessions)
                {
                    var key = AgentActivityBoard.ResolveBoardKeyForDirectory(session.WorkingDirectory, projects, worktrees);
                    if (key is not null && removedKeys.Contains(key) &&
                        await PylonTerminalDaemonClient.KillSessionAsync(session.SessionKey))
                    {
                        killed++;
                    }
                }

                if (closedCount + killed > 0)
                {
                    _dispatcher.Invoke(() =>
                    {
                        Sidebar.RefreshAgentActivities();
                        StatusMessage = $"작업공간 '{project.Name}'을(를) 제거하고 터미널 {closedCount + killed}개를 닫았습니다.";
                    });
                }
            }
            catch (Exception ex)
            {
                _dispatcher.Invoke(() => StatusMessage = $"작업공간 '{project.Name}' 터미널 정리 중 오류: {ex.Message}");
            }
        });
    }

    private void OnWorkspaceProjectScopeChanged(object? sender, (string? ProjectId, string? WorktreeId) scope)
    {
        RecordViewedWorkspace(scope.ProjectId, scope.WorktreeId);
    }

    private void RecordViewedWorkspace(string? projectId, string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        var normalizedProjectId = projectId.Trim();
        var normalizedWorktreeId = string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();

        _recentWorkspaces.RemoveAll(entry =>
            string.Equals(entry.ProjectId, normalizedProjectId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entry.WorktreeId, normalizedWorktreeId, StringComparison.OrdinalIgnoreCase));
        _recentWorkspaces.Add((normalizedProjectId, normalizedWorktreeId));

        while (_recentWorkspaces.Count > MaxRecentWorkspaces)
        {
            _recentWorkspaces.RemoveAt(0);
        }
    }

    private void PruneRecentWorkspaces(string deletedProjectId, IReadOnlySet<string> deletedWorktreeIds)
    {
        _recentWorkspaces.RemoveAll(entry =>
            string.Equals(entry.ProjectId, deletedProjectId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(entry.WorktreeId) && deletedWorktreeIds.Contains(entry.WorktreeId)));
    }

    private void ClearLastClosedAgentIfMatches(string projectId, string projectRootPath, IReadOnlyList<WorktreeModel> worktrees)
    {
        if (_lastClosedAgentInfo is not { } info)
        {
            return;
        }

        var matches = string.Equals(info.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) ||
                      (!string.IsNullOrWhiteSpace(projectRootPath) && WorkspacePath.IsSameOrUnder(info.WorkingDirectory, projectRootPath)) ||
                      worktrees.Any(w => !string.IsNullOrWhiteSpace(w.Path) && WorkspacePath.IsSameOrUnder(info.WorkingDirectory, w.Path));
        if (!matches)
        {
            return;
        }

        _lastClosedAgentInfo = null;
        LastClosedAgentLabel = null;
        OnPropertyChanged(nameof(HasLastClosedAgentSession));
    }

    private IReadOnlyList<(ProjectModel Project, WorktreeModel? Worktree)> BuildSidebarWorkspaceSnapshot()
    {
        var items = new List<(ProjectModel Project, WorktreeModel? Worktree)>();
        foreach (var pad in Sidebar.ScratchPads)
        {
            items.Add((pad.Project, null));
        }

        foreach (var group in Sidebar.GroupedProjects)
        {
            foreach (var projectGroup in group.Projects)
            {
                items.Add((projectGroup.Project, null));
                if (projectGroup.ShowWorktrees)
                {
                    foreach (var wt in projectGroup.Worktrees)
                    {
                        items.Add((projectGroup.Project, wt));
                    }
                }
            }
        }

        return items;
    }

    private (ProjectModel Project, WorktreeModel? Worktree)? ResolvePostDeleteNavigationTarget(
        string deletedProjectId,
        IReadOnlySet<string> deletedWorktreeIds,
        IReadOnlyList<(ProjectModel Project, WorktreeModel? Worktree)> preDeleteSidebarOrder)
    {
        // 1) Most recently viewed workspace that still exists.
        for (var i = _recentWorkspaces.Count - 1; i >= 0; i--)
        {
            var entry = _recentWorkspaces[i];
            if (!string.IsNullOrWhiteSpace(entry.WorktreeId))
            {
                var wt = _workspaceState.GetWorktree(entry.WorktreeId);
                var proj = wt is not null ? _workspaceState.GetProject(wt.ProjectId) : null;
                if (wt is not null && proj is not null)
                {
                    return (proj, wt);
                }
            }
            else if (_workspaceState.GetProject(entry.ProjectId) is { } proj)
            {
                return (proj, null);
            }

            _recentWorkspaces.RemoveAt(i);
        }

        // 2) Fallback: neighbor in the sidebar list — right above, or right below when deleted from the very top.
        (ProjectModel Project, WorktreeModel? Worktree)? TryResolve((ProjectModel Project, WorktreeModel? Worktree) candidate)
        {
            if (string.Equals(candidate.Project.Id, deletedProjectId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (candidate.Worktree is { } wt)
            {
                if (deletedWorktreeIds.Contains(wt.Id))
                {
                    return null;
                }

                var liveWt = _workspaceState.GetWorktree(wt.Id);
                var liveProj = liveWt is not null ? _workspaceState.GetProject(liveWt.ProjectId) : null;
                return liveWt is not null && liveProj is not null ? (liveProj, liveWt) : null;
            }

            return _workspaceState.GetProject(candidate.Project.Id) is { } proj ? (proj, null) : null;
        }

        var deletedIndex = -1;
        for (var i = 0; i < preDeleteSidebarOrder.Count; i++)
        {
            if (string.Equals(preDeleteSidebarOrder[i].Project.Id, deletedProjectId, StringComparison.OrdinalIgnoreCase))
            {
                deletedIndex = i;
                break;
            }
        }

        if (deletedIndex > 0)
        {
            for (var i = deletedIndex - 1; i >= 0; i--)
            {
                if (TryResolve(preDeleteSidebarOrder[i]) is { } above)
                {
                    return above;
                }
            }
        }

        var startBelow = deletedIndex >= 0 ? deletedIndex + 1 : 0;
        for (var i = startBelow; i < preDeleteSidebarOrder.Count; i++)
        {
            if (TryResolve(preDeleteSidebarOrder[i]) is { } below)
            {
                return below;
            }
        }

        // 3) No other workspace exists: caller resets to the initial empty state.
        return null;
    }

    private void NavigateAfterProjectDeletion((ProjectModel Project, WorktreeModel? Worktree)? target, string deletedProjectId)
    {
        ++_workspaceSelectRequest;
        ++_workspaceTerminalRequest;

        if (target is null)
        {
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedProjectId = null;
            Sidebar.SelectedWorktreeId = null;
            Workspace.SwitchProjectScope(null);
            Inspector.ResetToEmpty();
            LastViewStore.ClearIfMatches(deletedProjectId);
            return;
        }

        var (targetProject, targetWorktree) = target.Value;
        Sidebar.SelectedBotId = null;
        if (targetWorktree is not null)
        {
            Sidebar.SelectedProjectId = null;
            Sidebar.SelectedWorktreeId = targetWorktree.Id;
            Workspace.SwitchProjectScope(targetWorktree.ProjectId, targetWorktree.Id);
            LastViewStore.Write(targetWorktree.ProjectId, targetWorktree.Id, "app");
            _ = Inspector.LoadWorktreeAsync(targetWorktree);
            return;
        }

        Sidebar.SelectedProjectId = targetProject.Id;
        Sidebar.SelectedWorktreeId = null;
        Workspace.SwitchProjectScope(targetProject.Id);
        LastViewStore.Write(targetProject.Id, null, "app");
        _ = Inspector.LoadProjectAsync(targetProject);
    }


    /// <summary>The worktree's own terminal tab ("wt-resume:&lt;id&gt;"), resuming its agent when it opens a new session.</summary>
    private TerminalTabViewModel OpenWorktreeResumeTab(WorktreeModel worktree, bool autoOpened = false)
    {
        var bot = !string.IsNullOrWhiteSpace(worktree.AssignedBotId)
            ? _workspaceState.GetBot(worktree.AssignedBotId)
            : null;
        var agentType = worktree.RunAgentType ?? bot?.AgentType ?? AgentType.Claude;
        var launch = AgentResume.For(worktree, _worktreeContextService);
        var projects = _workspaceState.GetAllProjects();
        var projectRoot = _workspaceState.GetProject(worktree.ProjectId)?.RootPath;
        var fallbackDir = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : (projects.FirstOrDefault(p => p.IsRealPath)?.RootPath ?? Directory.GetCurrentDirectory());

        return Workspace.OpenOrFocusWorktreeResumeTerminal(worktree, agentType, launch.Command, launch.SessionId, bot, projects, fallbackDir, autoOpened: autoOpened);
    }

    public void ResumeWorktreeInTerminal(string worktreeId)
        => ResumeWorktreeInTerminal(worktreeId, autoOpened: false);

    public void ResumeWorktreeInTerminal(string worktreeId, bool autoOpened)
    {
        var worktree = _workspaceState.GetWorktree(worktreeId);
        if (worktree is null)
        {
            return;
        }

        _workspaceState.SetWorktreeStatus(worktree.Id, WorkStatus.InProgress);
        _ = OpenWorkspaceTerminalAsync(worktree.Path, worktree.Name, worktree.ProjectId, worktree.Id, openNew: () =>
        {
            var tab = OpenWorktreeResumeTab(worktree, autoOpened: autoOpened);
            var sessionNote = !string.IsNullOrWhiteSpace(worktree.RunSessionId)
                ? $"세션 {worktree.RunSessionId}"
                : "최근 세션 이어하기";
            StatusMessage = $"터미널에서 이어하기: {worktree.Name} ({tab.AgentLaunchCommand ?? "PowerShell"} · {sessionNote})";
        });
    }

    /// <summary>
    /// Opens the worktree's terminal and runs <paramref name="launchCommand"/> (an agent with its first prompt) in it.
    /// Used by "start agent from a plugin card" after the user confirmed the preview.
    /// </summary>
    public void StartAgent(string worktreeId, AgentType agentType, string launchCommand) =>
        StartAgentCore(worktreeId, agentType, launchCommand, background: false);

    /// <param name="background">Open the card without taking over the view: whatever card was in front stays in front.</param>
    private void StartAgentCore(string worktreeId, AgentType agentType, string launchCommand, bool background)
    {
        var worktree = _workspaceState.GetWorktree(worktreeId)
            ?? throw new InvalidOperationException("워크트리를 찾을 수 없습니다.");
        var bot = !string.IsNullOrWhiteSpace(worktree.AssignedBotId) ? _workspaceState.GetBot(worktree.AssignedBotId) : null;
        var projects = _workspaceState.GetAllProjects();
        var projectRoot = _workspaceState.GetProject(worktree.ProjectId)?.RootPath;
        var fallbackDir = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
            ? projectRoot
            : (projects.FirstOrDefault(p => p.IsRealPath)?.RootPath ?? Directory.GetCurrentDirectory());

        var previousActive = background ? Workspace.ActiveTab : null;
        _workspaceState.SetWorktreeStatus(worktree.Id, WorkStatus.InProgress);
        _ = OpenWorkspaceTerminalAsync(worktree.Path, worktree.Name, worktree.ProjectId, worktree.Id, openNew: () =>
        {
            Workspace.OpenOrFocusWorktreeResumeTerminal(worktree, agentType, launchCommand, null, bot, projects, fallbackDir);
            if (previousActive is not null && Workspace.Tabs.Contains(previousActive))
            {
                Workspace.ActiveTab = previousActive;
            }

            StatusMessage = $"에이전트 시작: {worktree.Name} ({AgentTypeMetadata.ToBadgeText(agentType)})";
        });
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the UI thread and returns what it returned. The dispatcher's own Invoke does not
    /// wait when called from another thread (the desktop app queues it), so the result is passed back explicitly.
    /// Must not be called from the UI thread while it is blocked on this caller.
    /// </summary>
    private T OnUiThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Invoke(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// `pylon card open` from an agent: another agent card beside the caller's own card (an existing card in that
    /// direction is reused), or, with a branch, a new worktree whose agent starts in its own workspace.
    /// Called on the pipe thread; UI work goes through the dispatcher.
    /// </summary>
    public AgentHookEventResponse OpenCardFromAgent(AgentHookEventRequest request)
    {
        static AgentHookEventResponse Fail(string message) =>
            new(false, null, WorktreeRunStatus.Idle, Message: message);

        try
        {
            var handoff = request.HandoffFile?.Trim();
            if (!string.IsNullOrWhiteSpace(handoff) && !File.Exists(handoff))
            {
                return Fail($"넘길 요약 파일이 없습니다: {handoff}");
            }

            var wantsNewWorktree = !string.IsNullOrWhiteSpace(request.BranchName);
            var shellOnly = CardOpenRules.IsShell(request.AgentType);
            if (shellOnly && (wantsNewWorktree || !string.IsNullOrWhiteSpace(handoff)))
            {
                return Fail("--shell은 --dir과만 쓸 수 있고 --handoff와는 함께 쓸 수 없습니다.");
            }

            // Everything that touches cards happens on the UI thread; a new worktree (git) is made off it.
            var (response, projectId, agent) = OnUiThread<(AgentHookEventResponse? Response, string? ProjectId, AgentType Agent)>(() =>
            {
                var origin = Workspace.FindTerminalByKey(request.OriginKey);
                if (origin is null)
                {
                    // Not a card of this window: another screen (the TUI) may show it.
                    return (Fail(AgentReviewRules.OriginNotHereMessage), null, AgentType.Claude);
                }

                var resolved = ResolveCardAgent(request.AgentType, origin);
                if (!wantsNewWorktree)
                {
                    return (OpenCardBesideOrigin(request, origin, shellOnly ? null : resolved, handoff), null, resolved);
                }

                var project = origin.ProjectId;
                if (string.IsNullOrWhiteSpace(project) && !string.IsNullOrWhiteSpace(origin.WorktreeId))
                {
                    project = _workspaceState.GetWorktree(origin.WorktreeId)?.ProjectId;
                }

                return (null, project, resolved);
            });

            return response ?? OpenCardInNewWorktree(request, projectId, agent, handoff);
        }
        catch (Exception ex)
        {
            return Fail($"카드를 열지 못했습니다: {ex.Message}");
        }
    }

    private AgentType ResolveCardAgent(string? requested, TerminalTabViewModel? origin)
    {
        if (AgentTypeMetadata.TryParseAgentType(requested, out var parsed))
        {
            return parsed;
        }

        if (origin?.GetFirstActiveAgentInAnyPane() is { } running)
        {
            return running;
        }

        var worktree = string.IsNullOrWhiteSpace(origin?.WorktreeId) ? null : _workspaceState.GetWorktree(origin.WorktreeId);
        return worktree?.RunAgentType ?? AgentType.Claude;
    }

    /// <param name="agent">The agent to start in the new card; null for a plain shell card.</param>
    private AgentHookEventResponse OpenCardBesideOrigin(
        AgentHookEventRequest request, TerminalTabViewModel? origin, AgentType? agent, string? handoff)
    {
        static AgentHookEventResponse Fail(string message) =>
            new(false, null, WorktreeRunStatus.Idle, Message: message);

        if (origin is null)
        {
            return Fail(AgentReviewRules.OriginNotHereMessage);
        }

        var zone = CardOpenRules.ParseDirection(request.Direction);
        if (zone == TileDropZone.Center)
        {
            return Fail("방향은 left / right / up / down 중 하나여야 합니다.");
        }

        var neighbor = Workspace.FindNeighborTile(origin, zone);
        if (neighbor is TerminalTabViewModel existing)
        {
            return new AgentHookEventResponse(true, existing.WorktreeId, WorktreeRunStatus.Idle,
                Message: $"그 방향에 있는 카드를 재사용합니다: {existing.Label}", SessionKey: existing.TabKey);
        }

        if (neighbor is not null)
        {
            return Fail("그 방향에는 터미널이 아닌 카드가 있습니다. 다른 방향을 고르거나 먼저 그 카드를 닫아 주세요.");
        }

        string? launch = null;
        string? badge = null;
        if (agent is { } wanted)
        {
            launch = CardOpenRules.BuildLaunchCommand(wanted, handoff);
            if (launch is null)
            {
                return Fail(CardOpenRules.UnsupportedAgentMessage(wanted));
            }

            badge = AgentTypeMetadata.ToBadgeText(wanted);
        }

        var tab = Workspace.OpenAgentCardBeside(origin, zone, badge is null ? $"{origin.Label} · shell" : $"{origin.Label} · {badge}", launch, badge);
        StatusMessage = $"카드 열기: {tab.Label}";
        return new AgentHookEventResponse(true, tab.WorktreeId, WorktreeRunStatus.Idle,
            Message: $"새 카드를 열었습니다 ({badge ?? "shell"}, {request.Direction}).", SessionKey: tab.TabKey);
    }

    private AgentHookEventResponse OpenCardInNewWorktree(
        AgentHookEventRequest request, string? projectId, AgentType agent, string? handoff)
    {
        static AgentHookEventResponse Fail(string message) =>
            new(false, null, WorktreeRunStatus.Idle, Message: message);

        if (string.IsNullOrWhiteSpace(projectId))
        {
            return Fail("새 작업을 만들 프로젝트를 알 수 없습니다. 프로젝트나 워크트리 터미널 안에서 실행해 주세요.");
        }

        var launch = CardOpenRules.BuildLaunchCommand(agent, handoff);
        if (launch is null)
        {
            return Fail(CardOpenRules.UnsupportedAgentMessage(agent));
        }

        var created = AgentHookProcessor.CreateWorktree(_workspaceState, projectId, request.BranchName);
        if (!created.Matched || string.IsNullOrWhiteSpace(created.WorktreeId))
        {
            return created;
        }

        var worktreeId = created.WorktreeId;
        OnUiThread(() =>
        {
            StartAgentCore(worktreeId, agent, launch, background: true);
            return true;
        });
        return new AgentHookEventResponse(true, worktreeId, WorktreeRunStatus.Idle,
            Message: $"{created.Message}. {AgentTypeMetadata.ToBadgeText(agent)}를 시작했습니다.",
            ProjectId: projectId,
            SessionKey: TerminalSessionKey.ForWorktree(worktreeId));
    }

    private void OnWorkScopeRequested(object? sender, string workId)
    {
        SwitchScopeByWorkId(workId);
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

    private async void OnTerminalFileOpenRequested(object? sender, string fullPath)
    {
        try
        {
            var fileName = Path.GetFileName(fullPath);
            var extension = Path.GetExtension(fullPath);
            if (TryHandleExternalFileOpen(fullPath, fileName, extension))
            {
                return;
            }

            var project = FindProjectContaining(fullPath);
            var relative = project is not null && !string.IsNullOrWhiteSpace(project.RootPath)
                ? Path.GetRelativePath(project.RootPath, fullPath)
                : fileName;
            var node = new FileTreeNode
            {
                Name = fileName,
                FullPath = fullPath,
                RelativePath = relative,
                IsDirectory = false,
                IsVirtual = false,
                Extension = extension
            };

            var readResult = await _fileSystem.ReadFileAsync(node);
            _dispatcher.Invoke(() => OnFileOpenRequested(this, (node, readResult)));
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => StatusMessage = $"파일을 열지 못했습니다: {ex.Message}");
        }
    }

    public bool OpenFileWithDefaultApp(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        var extension = Path.GetExtension(fullPath);
        var requiresConfirm = ExternalFileOpenPolicy.RequiresConfirmationForExplicitExternalOpen(extension);
        if (requiresConfirm)
        {
            var message = $"'{fileName}' 파일을 실행하시겠습니까?\n\n경로: {fullPath}\n\n신뢰할 수 있는 파일인지 확인한 후 실행하세요.";
            if (!AskExecutableLaunchConfirmation("파일 실행 확인", message))
            {
                _dispatcher.Invoke(() => StatusMessage = $"실행 취소됨: {fileName}");
                return false;
            }
        }

        var launched = _shellLauncher.OpenFileWithDefaultApp(fullPath);
        _dispatcher.Invoke(() => StatusMessage = launched
            ? (requiresConfirm ? $"실행됨: {fileName}" : $"기본 앱으로 열기: {fileName}")
            : (requiresConfirm ? $"실행하지 못했습니다: {fileName}" : $"기본 앱으로 열지 못했습니다: {fileName}"));
        return launched;
    }

    private bool TryHandleExternalFileOpen(string fullPath, string fileName, string? extension)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var action = ExternalFileOpenPolicy.Classify(extension);
        if (action == FileOpenAction.OpenInPylon)
        {
            return false;
        }

        if (action == FileOpenAction.ConfirmExecutableLaunch)
        {
            var message = $"'{fileName}' 파일을 실행하시겠습니까?\n\n경로: {fullPath}\n\n신뢰할 수 있는 파일인지 확인한 후 실행하세요.";
            if (!AskExecutableLaunchConfirmation("실행 파일 실행", message))
            {
                _dispatcher.Invoke(() => StatusMessage = $"실행 취소됨: {fileName}");
                return true;
            }

            var executed = _shellLauncher.OpenFileWithDefaultApp(fullPath);
            _dispatcher.Invoke(() => StatusMessage = executed
                ? $"실행됨: {fileName}"
                : $"실행하지 못했습니다: {fileName}");
            return true;
        }

        var launched = _shellLauncher.OpenFileWithDefaultApp(fullPath);
        _dispatcher.Invoke(() => StatusMessage = launched
            ? $"기본 앱으로 열기: {fileName}"
            : $"기본 앱으로 열지 못했습니다: {fileName}");
        return true;
    }

    private bool AskExecutableLaunchConfirmation(string title, string message)
    {
        var handler = ConfirmExecutableLaunch;
        if (handler is null)
        {
            return false;
        }

        var confirmed = false;
        _dispatcher.Invoke(() => confirmed = handler(title, message));
        return confirmed;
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

        if (!fileNode.IsVirtual && TryHandleExternalFileOpen(fileNode.FullPath, fileNode.Name, fileNode.Extension))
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

        if (!fileNode.IsVirtual && TryHandleExternalFileOpen(fileNode.FullPath, fileNode.Name, fileNode.Extension))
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

        if (!fileNode.IsVirtual && TryHandleExternalFileOpen(fileNode.FullPath, fileNode.Name, fileNode.Extension))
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
            if (FindProjectContaining(node.FullPath) is { } proj)
            {
                return (proj.Id, proj.Name);
            }
        }

        return (Workspace.ActiveProjectId, "Workspace");
    }

    private void OnHistoryOpenRequested(object? sender, (string Path, string Label) args)
    {
        var project = FindProjectContaining(args.Path);
        Workspace.OpenOrFocusGitHistory(args.Path, project?.Id, project?.Name ?? args.Label, () => new GitHistoryTabViewModel(
            args.Path,
            args.Label,
            _gitService,
            new DiffService(),
            (change, diff) => OnDiffOpenRequested(this, (change, diff))));
        StatusMessage = $"커밋 기록 열기: {args.Label}";
    }

    private void OnDiffOpenRequested(object? sender, (GitFileChange Change, DiffDocument Diff) args)
    {
        var (projectId, projectName) = ResolveProjectContextForWorktreeId(args.Change.WorktreeId);
        var rootPath = ResolveDiffRootPath(args.Change.WorktreeId);
        Workspace.OpenOrFocusDiffCard(args.Change, args.Diff, projectId, projectName, rootPath);
        StatusMessage = $"Git Diff 열기: {args.Change.RelativePath}";
    }

    private string? ResolveDiffRootPath(string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        if (_workspaceState.GetWorktree(worktreeId) is { } wt && !string.IsNullOrWhiteSpace(wt.Path))
        {
            return wt.Path;
        }

        if (_workspaceState.GetProject(worktreeId) is { } proj && !string.IsNullOrWhiteSpace(proj.RootPath))
        {
            return proj.RootPath;
        }

        return string.IsNullOrWhiteSpace(Inspector.ActiveTargetPath) ? null : Inspector.ActiveTargetPath;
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

    private void OnWorkOpenProjectSelected(object? sender, string projectId)
    {
        FocusWorkProject(projectId);
    }

    private void FocusWorkProject(string projectId)
    {
        var project = _workspaceState.GetProject(projectId);
        if (project is null)
        {
            return;
        }

        var currentWorkId = SelectedScope?.WorkId;
        if (!string.IsNullOrWhiteSpace(currentWorkId))
        {
            var firstWorktree = _workspaceState.GetWorktreesForWork(currentWorkId)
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

    private void RefreshActiveWorkOpenProjects(string? workId)
    {
        ActiveWorkOpenProjects.Clear();
        if (string.IsNullOrWhiteSpace(workId))
        {
            IsWorkScopeActive = false;
            HasNoActiveWorkOpenProjects = false;
            ActiveWorkOpenProjectsSummary = string.Empty;
            return;
        }

        IsWorkScopeActive = true;
        var summaries = _workspaceState.GetOpenProjectsForWork(workId);
        foreach (var summary in summaries)
        {
            ActiveWorkOpenProjects.Add(summary);
        }

        HasNoActiveWorkOpenProjects = ActiveWorkOpenProjects.Count == 0;
        var wtTotal = ActiveWorkOpenProjects.Sum(p => p.OpenWorktreeCount);
        ActiveWorkOpenProjectsSummary = ActiveWorkOpenProjects.Count == 0
            ? "열린 작업공간 없음"
            : $"열린 작업공간 {ActiveWorkOpenProjects.Count} · 워크트리 {wtTotal}";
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

    private void ApproveWorkFromGraph(string workId)
    {
        if (!_workspaceState.ApproveWork(workId))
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
        StatusMessage = $"작업 그래프에서 워크트리 선택: {wt.Name}";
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
        ScheduleDaemonStatusRefresh();
    }

    private void ScheduleDaemonStatusRefresh()
    {
        if (!Workspace.UsesTerminalDaemon || _isShuttingDown)
        {
            return;
        }

        var seq = Interlocked.Increment(ref _daemonStatusRefreshSeq);
        var token = _daemonAgentPollCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (seq != Volatile.Read(ref _daemonStatusRefreshSeq) || _isShuttingDown)
                {
                    return;
                }

                await RefreshDaemonStatusAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Non-fatal: the 3s daemon poll will reconcile status.
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Keeps the sidebar's live agents and status bar daemon count in step with the terminal daemon, so agents
    /// started/closed from WPF tabs or the `pylon` TUI show up accurately everywhere.
    /// </summary>
    public void StartDaemonAgentPolling()
    {
        if (!Workspace.UsesTerminalDaemon || Interlocked.Exchange(ref _daemonAgentPollStarted, 1) == 1)
        {
            return;
        }

        var token = _daemonAgentPollCts.Token;
        var reconciledStartupRuns = false;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var daemonPipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
                    var listed = await PylonTerminalDaemonClient.TryListSessionsAsync(daemonPipeName, timeoutMs: 400, cancellationToken: token).ConfigureAwait(false);
                    var sessions = listed ?? Array.Empty<DaemonSessionInfo>();
                    DaemonPingResult? ping = null;
                    if (sessions.Count == 0 || !IsDaemonConnected || DaemonPid == 0)
                    {
                        ping = await PylonTerminalDaemonClient.PingAsync(daemonPipeName, timeoutMs: 300, cancellationToken: token).ConfigureAwait(false);
                    }

                    if (!reconciledStartupRuns && listed is not null)
                    {
                        reconciledStartupRuns = true;
                        (_workspaceState as WorkspaceStateService)?.ReconcileLiveDaemonSessions(listed);
                    }

                    var map = AgentActivityBoard.MapDaemonAgents(sessions, _workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
                    _dispatcher.Invoke(() =>
                    {
                        Sidebar.SyncDaemonAgents(map);
                        AttachVisibleAutomationSessions(sessions);

                        if (ping is not null)
                        {
                            IsDaemonConnected = true;
                            DaemonPid = ping.Pid;
                            DaemonSessionCount = sessions.Count;
                        }
                        else if (sessions.Count > 0)
                        {
                            IsDaemonConnected = true;
                            DaemonSessionCount = sessions.Count;
                        }
                        else
                        {
                            IsDaemonConnected = false;
                            DaemonPid = 0;
                            DaemonSessionCount = 0;
                        }

                        if (IsDaemonPopupOpen)
                        {
                            DaemonSessions.Clear();
                            foreach (var session in sessions)
                            {
                                DaemonSessions.Add(session);
                            }

                            OnPropertyChanged(nameof(HasDaemonSessions));
                        }
                    });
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

    private void OnChatRunEvent(object? sender, (AgentChatTabViewModel Chat, AgentHookFacts Facts) args)
    {
        var (chat, facts) = args;
        var (worktree, project) = AgentRunRules.ResolveTarget(
            worktreeId: null,
            projectId: chat.ProjectId,
            cwd: chat.WorkingDirectory,
            _workspaceState.GetAllWorktrees(),
            _workspaceState.GetAllProjects());
        if (worktree is not null)
        {
            _workspaceState.ApplyAgentHook(worktree.Id, facts);
            return;
        }

        if (project is not null)
        {
            _workspaceState.ApplyAgentHookToProject(project.Id, facts);
        }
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

        var openChats = Workspace.ListOpenAgentChats();
        if (openChats.Count > 0)
        {
            var projects = _workspaceState.GetAllProjects();
            var worktrees = _workspaceState.GetAllWorktrees();
            foreach (var chat in openChats)
            {
                var key = AgentActivityBoard.ResolveBoardKeyForDirectory(chat.WorkingDirectory, projects, worktrees)
                    ?? (!string.IsNullOrWhiteSpace(chat.ProjectId) ? AgentActivityBoard.ProjectKey(chat.ProjectId) : null);
                if (!string.IsNullOrWhiteSpace(key))
                {
                    live.Add((key, chat.Agent));
                }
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
            var matchedProject = _workspaceState.GetAllProjects().FirstOrDefault(p =>
                WorkspacePath.IsSame(ResolveEffectivePowerShellPath(p.RootPath), termTab.WorkingDirectory));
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
        var projects = _workspaceState.GetAllProjects();
        var worktrees = _workspaceState.GetAllWorktrees();
        var targetPath = !string.IsNullOrWhiteSpace(item.WorktreeId)
            ? _workspaceState.GetWorktree(item.WorktreeId)?.Path
            : _workspaceState.GetProject(item.ProjectId)?.RootPath;

        bool MatchesItem(TerminalTabViewModel pane)
        {
            if (!string.IsNullOrWhiteSpace(item.WorktreeId))
            {
                if (string.Equals(pane.WorktreeId, item.WorktreeId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (string.IsNullOrWhiteSpace(pane.WorktreeId) &&
                     string.Equals(pane.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(pane.WorkingDirectory))
            {
                var paneBoardKey = AgentActivityBoard.ResolveBoardKeyForDirectory(pane.WorkingDirectory, projects, worktrees);
                if (string.Equals(paneBoardKey, item.Key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        var sessionKeysToKill = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(detachedSessionKey))
        {
            sessionKeysToKill.Add(detachedSessionKey);
        }

        foreach (var tab in Workspace.Tabs.OfType<TerminalTabViewModel>().ToList())
        {
            var panes = tab.AllPanes.ToList();
            var matchingPanes = panes.Where(MatchesItem).ToList();
            if (matchingPanes.Count == 0)
            {
                continue;
            }

            foreach (var pane in matchingPanes)
            {
                sessionKeysToKill.Add(pane.TabKey);
            }

            if (matchingPanes.Count == panes.Count)
            {
                Workspace.CloseTab(tab);
            }
            else
            {
                foreach (var pane in matchingPanes)
                {
                    pane.CloseCurrentPane();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(targetPath) && Workspace.FindAgentChatForDirectory(targetPath) is { } matchingChatCard)
        {
            Workspace.CloseTab(matchingChatCard);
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

        if (Workspace.UsesTerminalDaemon)
        {
            _ = KillMatchingDaemonAgentSessionsAsync(item.Key, sessionKeysToKill, projects, worktrees);
        }
    }

    private async Task KillMatchingDaemonAgentSessionsAsync(
        string boardKey,
        HashSet<string> sessionKeysToKill,
        IReadOnlyList<ProjectModel> projects,
        IReadOnlyList<WorktreeModel> worktrees)
    {
        try
        {
            var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName: pipeName, timeoutMs: 600).ConfigureAwait(false);
            foreach (var session in sessions)
            {
                if (!session.IsRunning || sessionKeysToKill.Contains(session.SessionKey))
                {
                    continue;
                }

                var key = AgentActivityBoard.ResolveBoardKeyForDirectory(session.WorkingDirectory, projects, worktrees);
                if (string.Equals(key, boardKey, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(session.ActiveAgent))
                {
                    sessionKeysToKill.Add(session.SessionKey);
                }
            }

            foreach (var sessionKey in sessionKeysToKill)
            {
                await PylonTerminalDaemonClient.KillSessionAsync(sessionKey, pipeName: pipeName, timeoutMs: 1000).ConfigureAwait(false);
            }

            await RefreshDaemonStatusAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort daemon cleanup.
        }
    }

    /// <summary>
    /// "워크트리 정리..." from the sidebar: checks safety rules (refused while an agent is busy, open elsewhere,
    /// dirty, or ahead of main/master), asks for confirmation, then closes its terminals and removes it.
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

            // This window's terminals for it are closed as part of the cleanup; anything else still open blocks it.
            var ownSessions = Workspace.Tabs.OfType<TerminalTabViewModel>()
                .Where(t => string.Equals(t.WorktreeId, worktree.Id, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.TabKey)
                .ToList();
            if (await IsWorkspaceInUseAsync(AgentActivityBoard.WorktreeKey(worktree.Id), ownSessions, openInThisWindowOnly: () => false))
            {
                NotifyWorkspaceCleanup?.Invoke(title, $"'{worktree.Name}'이(가) 아직 다른 화면에 열려 있거나 에이전트가 실행 중이라 정리하지 않았습니다.");
                return;
            }

            var cleanup = new WorkspaceCleanupService(_gitService);
            var check = await cleanup.CheckWorktreeAsync(worktree, project);
            if (!check.CanProceed)
            {
                NotifyWorkspaceCleanup?.Invoke(check.Title, check.Message);
                return;
            }

            if (check.AsksFirst && !ConfirmWorkspaceCleanup(check.Title, check.Message))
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
                Sidebar.RefreshForScope(SelectedScope?.WorkId);
            }

            NotifyWorkspaceCleanup?.Invoke(check.Title, result.Message);
            StatusMessage = result.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"워크트리 정리 중 오류: {ex.Message}";
        }
    }

    /// <summary>
    /// The shared "still open somewhere" rule (WorkspaceCleanupService.IsWorkspaceInUse) over the terminal
    /// daemon, which sees every window. Without the daemon only this window is visible.
    /// </summary>
    private async Task<bool> IsWorkspaceInUseAsync(string boardKey, IReadOnlyCollection<string> endingSessionKeys, Func<bool> openInThisWindowOnly)
    {
        if (!Workspace.UsesTerminalDaemon)
        {
            return openInThisWindowOnly();
        }

        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
        return WorkspaceCleanupService.IsWorkspaceInUse(
            sessions, boardKey, _workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees(), endingSessionKeys);
    }

    /// <summary>
    /// After the user closes the last card of a throwaway scratch workspace, offers to delete the scratch folder.
    /// Regular project workspaces and git worktrees are never auto-removed or prompted when their terminals close;
    /// users remove them explicitly from the sidebar menu.
    /// </summary>
    private async Task OfferCleanupAfterLastCardClosedAsync(WorkspaceTabViewModel closed)
    {
        if (_isShuttingDown || ConfirmWorkspaceCleanup is null)
        {
            return;
        }

        try
        {
            var project = _workspaceState.GetProject(closed.ProjectId ?? string.Empty);
            if (project is null ||
                project.GroupId != DefaultProjectGroupIds.Scratch ||
                !ScratchFolder.IsScratch(project.RootPath))
            {
                return;
            }

            // Still open somewhere (another tab here, a TUI card, an agent left running)? Then it's not the last card.
            var stillOpenHere = Workspace.Tabs.Any(t => string.Equals(t.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase));
            var boardKey = AgentActivityBoard.ProjectKey(project.Id);
            if (stillOpenHere || await IsWorkspaceInUseAsync(boardKey, [closed.TabKey], openInThisWindowOnly: () => false))
            {
                return;
            }

            await OfferScratchCleanupAsync(project);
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
                    ? AgentTypeMetadata.GetResumeLaunchCommand(activeAgent.Value, effectiveSessionId)
                    : null;
                var fallbackCmd = activeAgent switch
                {
                    // No Pylon-recorded session: start fresh. `--continue` / `--last` would pick up
                    // whatever ran last in this folder, including agents started outside Pylon.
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

    /// <summary>
    /// The board key whose workspace terminal <paramref name="tabKey"/> is: a worktree's own tab, or the plain terminal
    /// of a worktree or project folder (the session the TUI opens for that row). Null for any other terminal.
    /// </summary>
    private string? BoardKeyForTerminalTab(string tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return null;
        }

        // A promoted split child or an automation run still belongs to the same workspace.
        var baseKey = TerminalSessionKey.BaseKey(tabKey);

        if (TerminalSessionKey.TryGetWorktreeId(baseKey, out var worktreeId))
        {
            return AgentActivityBoard.WorktreeKey(worktreeId);
        }

        foreach (var worktree in _workspaceState.GetAllWorktrees())
        {
            if (!string.IsNullOrWhiteSpace(worktree.Path) &&
                string.Equals(baseKey, TerminalSessionKey.ForFolder(worktree.Path), StringComparison.OrdinalIgnoreCase))
            {
                return AgentActivityBoard.WorktreeKey(worktree.Id);
            }
        }

        foreach (var project in _workspaceState.GetAllProjects())
        {
            if (!string.IsNullOrWhiteSpace(project.RootPath) &&
                string.Equals(baseKey, TerminalSessionKey.ForFolder(project.RootPath), StringComparison.OrdinalIgnoreCase))
            {
                return AgentActivityBoard.ProjectKey(project.Id);
            }
        }

        return null;
    }

    private (string? LaunchCommand, string? SessionId) ResolveResumeCommandForDirectory(string workingDirectory)
    {
        var launch = _workspaceState.GetAllWorktrees().FirstOrDefault(w => WorkspacePath.IsSame(w.Path, workingDirectory)) is { } worktree
            ? AgentResume.For(worktree, _worktreeContextService)
            : _workspaceState.GetAllProjects().FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, workingDirectory)) is { } project
                ? AgentResume.For(project, _worktreeContextService)
                : AgentResume.Launch.PlainTerminal;
        return (launch.Command, launch.SessionId);
    }

    private void OpenPowerShellForPath(string path, string label)
        => OpenPowerShellForPath(path, label, null, null, null);

    private void OpenPowerShellForPath(string path, string label, string? projectId)
        => OpenPowerShellForPath(path, label, null, null, projectId);

    private void OpenPowerShellForPath(string path, string label, string? startupCommand, string? initialSessionId, string? projectId = null, bool autoOpened = false)
    {
        var effectiveProjectId = projectId ?? ResolveProjectIdForPath(path);
        // Show the area the terminal belongs to (project root or that worktree) before opening it.
        if (!string.IsNullOrWhiteSpace(effectiveProjectId))
        {
            Workspace.SwitchProjectScope(effectiveProjectId, FindWorktreeIdForPath(path));
        }

        Workspace.OpenOrFocusPowerShell(ResolveEffectivePowerShellPath(path), label, startupCommand, initialSessionId, effectiveProjectId, autoOpened: autoOpened);
    }

    /// <summary>The Pylon worktree whose folder contains <paramref name="path"/> (null for project roots).</summary>
    private string? FindWorktreeIdForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return FindWorktreeContaining(path)?.Id;
    }

    private string? ResolveProjectIdForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Workspace.ActiveProjectId;
        }

        return FindWorktreeContaining(path)?.ProjectId ?? FindProjectContaining(path)?.Id ?? Workspace.ActiveProjectId;
    }

    // The innermost workspace holding a path: a project nested in another resolves to the inner one,
    // and "C:\repo2" never counts as inside "C:\repo".
    private WorktreeModel? FindWorktreeContaining(string? path) =>
        _workspaceState.GetAllWorktrees()
            .Where(w => WorkspacePath.IsSameOrUnder(path, w.Path))
            .MaxBy(w => WorkspacePath.Normalize(w.Path).Length);

    private ProjectModel? FindProjectContaining(string? path) =>
        _workspaceState.GetAllProjects()
            .Where(p => WorkspacePath.IsSameOrUnder(path, p.RootPath))
            .MaxBy(p => WorkspacePath.Normalize(p.RootPath).Length);

    private void OnWorkspaceStateChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(() =>
        {
            lock (_stateChangeUiSync)
            {
                var currentWorkId = SelectedScope?.WorkId;
                RebuildScopeOptions();
                Sidebar.RefreshForScope(currentWorkId);
                RefreshActiveWorkOpenProjects(currentWorkId);
                Inspector.RefreshWorksList();
                Inspector.RefreshActiveState();
                Workspace.RefreshOpenWorkGraphs(id => _workspaceState.BuildWorkGraph(id));
                Workspace.RefreshOpenGroupChats();
                _gitHeadWatcher.SyncWatchedTargets(_workspaceState.GetAllProjects(), _workspaceState.GetAllWorktrees());
                PersistAppState();
                PublishAttentionQueue();
            }
        });
    }

    private void OnInspectorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (e.PropertyName is nameof(RightInspectorViewModel.ActiveTargetPath)
            or nameof(RightInspectorViewModel.TargetKind))
        {
            SyncActiveTargetFileWatcher();
        }
    }

    private void SyncActiveTargetFileWatcher()
    {
        if (_isShuttingDown)
        {
            return;
        }

        var shouldWatch = Inspector.TargetKind is InspectorTargetKind.Project or InspectorTargetKind.Worktree
            && Inspector.IsActiveTargetRealPath
            && !string.IsNullOrWhiteSpace(Inspector.ActiveTargetPath);

        _workspaceFileWatcher.Watch(shouldWatch ? Inspector.ActiveTargetPath : null);
    }

    private void OnWorkspaceFilesChanged(object? sender, string changedRootPath)
    {
        if (_isShuttingDown || string.IsNullOrWhiteSpace(changedRootPath))
        {
            return;
        }

        ScheduleWatcherRefresh(changedRootPath);
    }

    private void ScheduleWatcherRefresh(string rootPath)
    {
        lock (_watcherRefreshSync)
        {
            if (_isWatcherRefreshRunning)
            {
                _pendingWatcherRefreshPath = rootPath;
                return;
            }

            _isWatcherRefreshRunning = true;
            _pendingWatcherRefreshPath = null;
        }

        _dispatcher.Invoke(() => _ = RunWatcherRefreshLoopAsync(rootPath));
    }

    private async Task RunWatcherRefreshLoopAsync(string initialRootPath)
    {
        var currentPath = initialRootPath;
        while (!_isShuttingDown)
        {
            try
            {
                if (IsMatchingActiveTargetPath(currentPath))
                {
                    await Inspector.RefreshCurrentTargetQuietlyAsync();
                    await ReloadOpenDiffTabsForRootAsync(currentPath);
                    await ReloadOpenFileTabsForRootAsync(currentPath);
                    if (ScratchFolder.IsScratch(currentPath))
                    {
                        Sidebar.RefreshScratchAutomations();
                    }
                }
            }
            catch
            {
                // Best-effort live reload; never crash the UI dispatcher on transient I/O errors.
            }

            string? nextPath;
            lock (_watcherRefreshSync)
            {
                nextPath = _pendingWatcherRefreshPath;
                _pendingWatcherRefreshPath = null;
                if (string.IsNullOrWhiteSpace(nextPath))
                {
                    _isWatcherRefreshRunning = false;
                    return;
                }
            }

            currentPath = nextPath;
        }

        lock (_watcherRefreshSync)
        {
            _isWatcherRefreshRunning = false;
            _pendingWatcherRefreshPath = null;
        }
    }

    private bool IsMatchingActiveTargetPath(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(Inspector.ActiveTargetPath))
        {
            return false;
        }

        try
        {
            var a = Path.GetFullPath(Inspector.ActiveTargetPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(rootPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(Inspector.ActiveTargetPath.Trim(), rootPath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task ReloadOpenDiffTabsForRootAsync(string rootPath)
    {
        var openDiffs = Workspace.GetOpenLiveDiffTabs(rootPath);
        if (openDiffs.Count == 0)
        {
            return;
        }

        var currentChanges = Inspector.ChangedFiles.ToList();
        foreach (var diffTab in openDiffs)
        {
            if (_isShuttingDown || diffTab.SourceChange is not { } sourceChange)
            {
                continue;
            }

            var latestChange = currentChanges.FirstOrDefault(c =>
                string.Equals(c.RelativePath, sourceChange.RelativePath, StringComparison.OrdinalIgnoreCase) &&
                c.IsStaged == sourceChange.IsStaged)
                ?? currentChanges.FirstOrDefault(c =>
                    string.Equals(c.RelativePath, sourceChange.RelativePath, StringComparison.OrdinalIgnoreCase));

            if (latestChange is null)
            {
                diffTab.UpdateDocument(new DiffDocument(
                    diffTab.Document.FilePath,
                    "변경 없음",
                    0,
                    0,
                    [],
                    []));
                continue;
            }

            try
            {
                var pair = await Task.Run(() => _gitService.GetFileDiffContentsAsync(latestChange, rootPath));
                if (_isShuttingDown)
                {
                    return;
                }

                var updatedDoc = _diffService.BuildDiff(
                    diffTab.Document.FilePath,
                    pair.StatusLabel,
                    pair.OldContent,
                    pair.NewContent);
                diffTab.UpdateDocument(updatedDoc, latestChange);
            }
            catch
            {
                // Ignore transient file read / git errors while a file is mid-write.
            }
        }
    }

    private async Task ReloadOpenFileTabsForRootAsync(string rootPath)
    {
        var openFiles = Workspace.GetOpenFileTabs(rootPath);
        if (openFiles.Count == 0)
        {
            return;
        }

        foreach (var tab in openFiles)
        {
            if (_isShuttingDown)
            {
                return;
            }

            if (tab is CodeViewerTabViewModel codeTab)
            {
                if (codeTab.IsDirty)
                {
                    continue;
                }

                var stamp = DiskFileStamp.Capture(codeTab.FilePath);
                if (!stamp.Exists || stamp == codeTab.LastKnownDiskStamp)
                {
                    continue;
                }

                await ReloadFileTabFromDiskAsync(
                    codeTab.FilePath,
                    codeTab.SavedContent,
                    codeTab.IsReadOnly,
                    codeTab.ReadOnlyReason,
                    () => codeTab.IsDirty,
                    () => codeTab.MarkDiskStampChecked(stamp),
                    result => codeTab.ReloadFromDiskContent(result.Content, result.IsReadOnly, result.ReadOnlyReason));
            }
            else if (tab is MarkdownViewerTabViewModel mdTab)
            {
                if (mdTab.IsDirty)
                {
                    continue;
                }

                var stamp = DiskFileStamp.Capture(mdTab.FilePath);
                if (!stamp.Exists || stamp == mdTab.LastKnownDiskStamp)
                {
                    continue;
                }

                await ReloadFileTabFromDiskAsync(
                    mdTab.FilePath,
                    mdTab.SavedContent,
                    mdTab.IsReadOnly,
                    mdTab.ReadOnlyReason,
                    () => mdTab.IsDirty,
                    () => mdTab.MarkDiskStampChecked(stamp),
                    result => mdTab.ReloadFromDiskContent(result.Content, result.IsReadOnly, result.ReadOnlyReason));
            }
            else if (tab is WebBrowserTabViewModel { IsLocalFile: true, FilePath: not null } webTab)
            {
                var stamp = DiskFileStamp.Capture(webTab.FilePath);
                if (!stamp.Exists)
                {
                    continue;
                }

                var assetFingerprint = webTab.ContentKind == WebBrowserContentKind.Html
                    ? WebBrowserTabViewModel.CaptureAssetFingerprint(webTab.FilePath, webTab.ContentKind)
                    : 0L;
                var fileChanged = stamp != webTab.LastKnownDiskStamp;
                var assetsChanged = webTab.ContentKind == WebBrowserContentKind.Html &&
                                    assetFingerprint != webTab.LastKnownAssetFingerprint;
                if (!fileChanged && !assetsChanged)
                {
                    continue;
                }

                if (webTab.IsAutoReloadEnabled && !webTab.IsDirty)
                {
                    await ReloadWebTabAutomaticallyAsync(webTab, stamp, assetFingerprint);
                }
                else
                {
                    // PDF, 자동 새로고침 일시정지, 또는 미저장 로컬 편집 중에는 수동 배너만 띄운다.
                    _dispatcher.Invoke(() => webTab.MarkExternallyModified(stamp, assetFingerprint));
                }
            }
        }
    }

    private async Task ReloadWebTabAutomaticallyAsync(
        WebBrowserTabViewModel webTab,
        DiskFileStamp stamp,
        long assetFingerprint)
    {
        if (webTab.SupportsCodeEditing && !webTab.IsVirtual && !string.IsNullOrWhiteSpace(webTab.FilePath))
        {
            try
            {
                var node = new FileTreeNode
                {
                    Name = Path.GetFileName(webTab.FilePath),
                    FullPath = webTab.FilePath,
                    RelativePath = Path.GetFileName(webTab.FilePath),
                    IsDirectory = false,
                    IsVirtual = false,
                    Extension = webTab.FileExtension
                };
                var readResult = await Task.Run(() => _fileSystem.ReadFileAsync(node));
                if (_isShuttingDown)
                {
                    return;
                }

                _dispatcher.Invoke(() =>
                {
                    if (webTab.IsDirty)
                    {
                        webTab.MarkExternallyModified(stamp, assetFingerprint);
                    }
                    else
                    {
                        webTab.ApplyAutoReloadedDiskContent(
                            readResult.Content,
                            readResult.IsReadOnly,
                            readResult.ReadOnlyReason,
                            stamp,
                            assetFingerprint);
                    }
                });
                return;
            }
            catch
            {
                // Ignore transient file read errors while an external process is mid-write.
                return;
            }
        }

        _dispatcher.Invoke(() => webTab.ApplyAutoReloadedNonText(stamp, assetFingerprint));
    }

    private async Task ReloadFileTabFromDiskAsync(
        string filePath,
        string currentSavedContent,
        bool currentIsReadOnly,
        string currentReadOnlyReason,
        Func<bool> isDirty,
        Action markUnchanged,
        Action<FileReadResult> applyReload)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            var node = new FileTreeNode
            {
                Name = Path.GetFileName(filePath),
                FullPath = filePath,
                RelativePath = Path.GetFileName(filePath),
                IsDirectory = false,
                IsVirtual = false,
                Extension = Path.GetExtension(filePath)
            };

            var readResult = await Task.Run(() => _fileSystem.ReadFileAsync(node));
            if (_isShuttingDown || isDirty())
            {
                return;
            }

            var incomingReason = readResult.ReadOnlyReason ?? string.Empty;
            if (string.Equals(currentSavedContent, readResult.Content, StringComparison.Ordinal) &&
                currentIsReadOnly == readResult.IsReadOnly &&
                string.Equals(currentReadOnlyReason, incomingReason, StringComparison.Ordinal))
            {
                markUnchanged();
                return;
            }

            applyReload(readResult);
        }
        catch
        {
            // Ignore transient file read errors while an external process is mid-write.
        }
    }

    private void OnGitHeadBranchChanged(object? sender, (string TargetId, bool IsProject, string BranchName) args)
    {
        if (_isShuttingDown)
        {
            return;
        }

        string? changedPath = null;
        if (args.IsProject)
        {
            _workspaceState.UpdateProjectCurrentBranch(args.TargetId, args.BranchName);
            changedPath = _workspaceState.GetProject(args.TargetId)?.RootPath;
        }
        else
        {
            _workspaceState.UpdateWorktreeBranch(args.TargetId, args.BranchName);
            changedPath = _workspaceState.GetWorktree(args.TargetId)?.Path;
        }

        if (!string.IsNullOrWhiteSpace(changedPath) && IsMatchingActiveTargetPath(changedPath))
        {
            ScheduleWatcherRefresh(changedPath);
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
