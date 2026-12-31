using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Workspace;

public enum WorkspaceSplitOrientation
{
    Horizontal,
    Vertical
}

public sealed partial class WorkspaceTabsViewModel : ObservableObject
{
    private readonly IPowerShellSessionFactory _sessionFactory;

    /// <summary>Terminals live in the shared pylon-pty-daemon (also used by the `pylon` TUI).</summary>
    public bool UsesTerminalDaemon => _sessionFactory is DaemonPowerShellSessionFactory;
    public string? TerminalDaemonPipeName => (_sessionFactory as DaemonPowerShellSessionFactory)?.PipeName;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMarkdownRenderService _markdownRenderer;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IFileSystemService _fileSystem;
    private readonly IThemeService _themeService;
    private readonly IBotSessionStore? _botSessionStore;
    private readonly IBotHarnessService? _botHarnessService;

    public ObservableCollection<WorkspaceTabViewModel> Tabs { get; } = [];
    public ObservableCollection<WorkspaceTabViewModel> PrimaryTabs { get; } = [];
    public ObservableCollection<WorkspaceTabViewModel> SplitTabs { get; } = [];

    private readonly HashSet<WorkspaceTabViewModel> _splitAssignedTabs = [];
    private readonly Dictionary<string, WorkspaceTabViewModel> _lastActiveTabByProject = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkspaceTileTreeManager _tileTree = new();
    private bool _isRebuildingVisibleStrips;

    public string? ActiveProjectId { get; private set; }

    /// <summary>The worktree area being shown (null = the project root of <see cref="ActiveProjectId"/>).</summary>
    public string? ActiveWorktreeId { get; private set; }

    /// <summary>Maps a terminal's folder to the Pylon worktree it belongs to (null = not a worktree).</summary>
    public Func<string?, string?>? WorktreeIdForPath { get; set; }

    /// <summary>Set by the window: brings the separate window showing this tile to the front, or with <c>returnToWorkspace</c> closes it so the tile docks back here. False when the tile is not in one.</summary>
    public Func<WorkspaceTabViewModel, bool, bool>? ActivatePoppedOutTile { get; set; }

    private string? ActiveAreaKey => AreaKey(ActiveProjectId, ActiveWorktreeId);

    public string ActiveAreaScopeKey => WorkspaceTileTreeManager.NormalizeScope(ActiveAreaKey);

    public WorkspaceTileNode? GetTileRootForArea(string? areaScopeKey) =>
        _tileTree.GetRoot(string.Equals(areaScopeKey, WorkspaceTileTreeManager.GlobalScopeKey, StringComparison.OrdinalIgnoreCase)
            ? null
            : areaScopeKey);

    public event EventHandler? TileTreesChanged;
    public event EventHandler<(string? ProjectId, string? WorktreeId)>? ProjectScopeChanged;

    private static string? AreaKey(string? projectId, string? worktreeId) =>
        !string.IsNullOrWhiteSpace(worktreeId) ? $"wt:{worktreeId}" : projectId;

    private string? AreaKeyOf(WorkspaceTabViewModel tab) =>
        tab.HasArea || !string.IsNullOrWhiteSpace(tab.ProjectId)
            ? AreaKey(tab.ProjectId ?? ActiveProjectId, tab.AreaWorktreeId)
            : ActiveAreaKey;

    private string AreaKeySuffix(string? projectId) =>
        !string.IsNullOrWhiteSpace(ActiveWorktreeId) &&
        (string.IsNullOrWhiteSpace(projectId) || string.Equals(projectId, ActiveProjectId, StringComparison.OrdinalIgnoreCase))
            ? $":wt-{ActiveWorktreeId.ToLowerInvariant()}"
            : string.Empty;

    private void EnsureArea(WorkspaceTabViewModel tab)
    {
        if (tab.HasArea)
        {
            return;
        }

        if (tab is TerminalTabViewModel term)
        {
            // A terminal belongs to the folder it was opened in, so restores land in the same area.
            tab.AssignArea(term.WorktreeId ?? WorktreeIdForPath?.Invoke(term.WorkingDirectory));
            return;
        }

        if (tab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel chat })
        {
            // A chat belongs to the folder it talks about (a worktree folder, otherwise the project root).
            tab.AssignArea(WorktreeIdForPath?.Invoke(chat.WorkingDirectory));
            return;
        }

        // Files, diffs, ... belong to the area being looked at when they were opened.
        var sameProject = string.IsNullOrWhiteSpace(tab.ProjectId) ||
                          string.Equals(tab.ProjectId, ActiveProjectId, StringComparison.OrdinalIgnoreCase);
        tab.AssignArea(sameProject ? ActiveWorktreeId : null);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveTiles))]
    private WorkspaceTileNode? _activeTileRoot;

    public bool HasActiveTiles => ActiveTileRoot is not null;

    [ObservableProperty]
    private WorkspaceTabViewModel? _activeTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSplitTab))]
    private WorkspaceTabViewModel? _splitTab;

    [ObservableProperty]
    private WorkspaceSplitOrientation _splitOrientation = WorkspaceSplitOrientation.Horizontal;

    public bool HasSplitTab => SplitTab is not null && SplitTabs.Count > 0;
    public bool HasPrimaryTabs => PrimaryTabs.Count > 0;
    public bool ShowPrimaryTabStrip => PrimaryTabs.Count > 1;

    public event EventHandler<string>? FileSaved;
    public event EventHandler? TabsChanged;
    public event EventHandler<WorkspaceTabViewModel>? TabClosed;

    /// <summary>Raised only when the user closed the tab (X button, close-pane, shortcut) — not on shutdown or cleanup.</summary>
    public event EventHandler<WorkspaceTabViewModel>? TabClosedByUser;
    public event EventHandler<TerminalTabViewModel>? TabDetached;
    public event EventHandler<string>? ShellActionRequested;
    public event EventHandler? TerminalAgentsChanged;
    public event EventHandler<(AgentChatTabViewModel Chat, AgentHookFacts Facts)>? ChatRunEvent;
    public event EventHandler<string>? TerminalFileOpenRequested;
    public event EventHandler<string>? ExternalFileOpenRequested;
    public event EventHandler<(DocumentWorkspaceTabViewModel TargetPane, FileTreeNode FileNode, WorkspaceSplitOrientation Orientation)>? DocumentFileDropRequested;
    public event EventHandler<(string BotId, string WorkingDirectory)>? BotWorkingDirectoryChanged;
    public event EventHandler<(string WorktreeId, string SessionTitle)>? WorktreeSessionTitleChanged;

    public WorkspaceTabsViewModel(
        IPowerShellSessionFactory sessionFactory,
        IUiDispatcher dispatcher,
        IMarkdownRenderService markdownRenderer,
        ILocalApiInfo localApiInfo,
        IFileSystemService? fileSystem = null,
        IThemeService? themeService = null,
        IBotSessionStore? botSessionStore = null,
        IBotHarnessService? botHarnessService = null)
    {
        _sessionFactory = sessionFactory;
        _dispatcher = dispatcher;
        _markdownRenderer = markdownRenderer;
        _localApiInfo = localApiInfo;
        _fileSystem = fileSystem ?? new FileSystemService();
        _themeService = themeService ?? new ThemeService();
        _botSessionStore = botSessionStore;
        _botHarnessService = botHarnessService;

        _themeService.ThemeChanged += OnThemeChanged;
        Tabs.CollectionChanged += OnTabsCollectionChanged;
        PrimaryTabs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPrimaryTabs));
            OnPropertyChanged(nameof(ShowPrimaryTabStrip));
        };
        SplitTabs.CollectionChanged += OnSplitTabsCollectionChanged;
    }

    private void OnSplitTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isRebuildingVisibleStrips)
        {
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
        {
            foreach (WorkspaceTabViewModel item in e.NewItems)
            {
                _splitAssignedTabs.Add(item);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
        {
            foreach (WorkspaceTabViewModel item in e.OldItems)
            {
                _splitAssignedTabs.Remove(item);
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tab in Tabs.Where(MatchesActiveProject))
            {
                _splitAssignedTabs.Remove(tab);
            }
        }
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                foreach (WorkspaceTabViewModel item in e.NewItems)
                {
                    EnsureArea(item);
                    _tileTree.EnsureLeaf(AreaKeyOf(item), item);
                    if (MatchesActiveProject(item) && !PrimaryTabs.Contains(item) && !SplitTabs.Contains(item))
                    {
                        if (_splitAssignedTabs.Contains(item))
                        {
                            SplitTabs.Add(item);
                        }
                        else
                        {
                            PrimaryTabs.Add(item);
                        }
                    }
                }
                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                foreach (WorkspaceTabViewModel item in e.OldItems)
                {
                    _tileTree.DetachLeaf(AreaKeyOf(item), item);
                    _splitAssignedTabs.Remove(item);
                    RemoveFromLastActiveTabByProject(item);
                    PrimaryTabs.Remove(item);
                    SplitTabs.Remove(item);
                }
                break;

            case NotifyCollectionChangedAction.Replace when e.OldItems is not null && e.NewItems is not null:
                for (var i = 0; i < e.OldItems.Count && i < e.NewItems.Count; i++)
                {
                    if (e.OldItems[i] is WorkspaceTabViewModel oldTab && e.NewItems[i] is WorkspaceTabViewModel newTab)
                    {
                        if (!newTab.HasArea && oldTab.HasArea)
                        {
                            newTab.AssignArea(oldTab.AreaWorktreeId);
                        }

                        _tileTree.ReplaceLeaf(AreaKeyOf(oldTab), oldTab, newTab);
                        if (_splitAssignedTabs.Remove(oldTab))
                        {
                            _splitAssignedTabs.Add(newTab);
                        }

                        ReplaceInLastActiveTabByProject(oldTab, newTab);

                        var primaryIdx = PrimaryTabs.IndexOf(oldTab);
                        if (primaryIdx >= 0)
                        {
                            PrimaryTabs[primaryIdx] = newTab;
                        }

                        var splitIdx = SplitTabs.IndexOf(oldTab);
                        if (splitIdx >= 0)
                        {
                            SplitTabs[splitIdx] = newTab;
                            if (ReferenceEquals(SplitTab, oldTab))
                            {
                                SplitTab = newTab;
                            }
                        }
                    }
                }
                break;

            case NotifyCollectionChangedAction.Reset:
                _tileTree.ClearAll();
                _splitAssignedTabs.Clear();
                _lastActiveTabByProject.Clear();
                PrimaryTabs.Clear();
                SplitTabs.Clear();
                SplitTab = null;
                break;
        }

        RefreshActiveTileRoot();
        OnPropertyChanged(nameof(HasSplitTab));
    }

    private void RemoveFromLastActiveTabByProject(WorkspaceTabViewModel tab)
    {
        List<string>? keysToRemove = null;
        foreach (var pair in _lastActiveTabByProject)
        {
            if (ReferenceEquals(pair.Value, tab))
            {
                keysToRemove ??= new List<string>();
                keysToRemove.Add(pair.Key);
            }
        }

        if (keysToRemove is not null)
        {
            foreach (var key in keysToRemove)
            {
                _lastActiveTabByProject.Remove(key);
            }
        }
    }

    private void ReplaceInLastActiveTabByProject(WorkspaceTabViewModel oldTab, WorkspaceTabViewModel newTab)
    {
        List<string>? keysToUpdate = null;
        foreach (var pair in _lastActiveTabByProject)
        {
            if (ReferenceEquals(pair.Value, oldTab))
            {
                keysToUpdate ??= new List<string>();
                keysToUpdate.Add(pair.Key);
            }
        }

        if (keysToUpdate is not null)
        {
            foreach (var key in keysToUpdate)
            {
                _lastActiveTabByProject[key] = newTab;
            }
        }
    }

    public void RefreshActiveTileRoot()
    {
        ActiveTileRoot = _tileTree.GetRoot(ActiveAreaKey);
        OnPropertyChanged(nameof(HasActiveTiles));
        TileTreesChanged?.Invoke(this, EventArgs.Empty);
    }

    public TileDetachSnapshot? DetachTileForDrag(WorkspaceTabViewModel tab)
    {
        var snapshot = _tileTree.DetachLeaf(AreaKeyOf(tab), tab);
        RefreshActiveTileRoot();
        return snapshot;
    }

    public void DropTileRelativeTo(WorkspaceTabViewModel? targetTile, WorkspaceTabViewModel movingTile, TileDropZone zone)
    {
        _tileTree.InsertRelativeTo(AreaKeyOf(movingTile), targetTile, movingTile, zone);
        RefreshActiveTileRoot();
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RegisterDetachedTileTab(WorkspaceTabViewModel tile)
    {
        if (Tabs.Contains(tile))
        {
            return;
        }

        if (tile is TerminalTabViewModel term)
        {
            UnwireTerminalNavigation(term);
            term.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
            WireTerminalNavigation(term);
        }
        else if (tile is DocumentWorkspaceTabViewModel doc)
        {
            UnwireDocumentWorkspace(doc);
            WireDocumentWorkspace(doc);
        }

        Tabs.Add(tile);
    }

    public void RestoreDetachedTile(TileDetachSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        _tileTree.RestoreDetached(snapshot);
        RefreshActiveTileRoot();
    }

    private bool MatchesActiveProject(WorkspaceTabViewModel tab)
    {
        if (string.IsNullOrWhiteSpace(ActiveProjectId))
        {
            return true;
        }

        if (tab.Kind is WorkspaceTabKind.WorkGraph or WorkspaceTabKind.GroupChat or WorkspaceTabKind.TeamOffice)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(tab.ProjectId) &&
               string.Equals(tab.ProjectId, ActiveProjectId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(tab.AreaWorktreeId, ActiveWorktreeId, StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesArea(WorkspaceTabViewModel tab, string? projectId, string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        if (tab.Kind is WorkspaceTabKind.WorkGraph or WorkspaceTabKind.GroupChat or WorkspaceTabKind.TeamOffice)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(tab.ProjectId) &&
               string.Equals(tab.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(tab.AreaWorktreeId, worktreeId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Show one area: a project root (<paramref name="worktreeId"/> null) or one of its worktrees.
    /// </summary>
    public void SwitchProjectScope(string? projectId, string? worktreeId = null)
    {
        var normalized = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        var normalizedWt = normalized is null || string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();
        if (string.Equals(ActiveProjectId, normalized, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ActiveWorktreeId, normalizedWt, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var previousProjectId = ActiveProjectId;
        var previousWorktreeId = ActiveWorktreeId;
        var previousArea = ActiveAreaKey;

        if (previousArea is not null && ActiveTab is not null)
        {
            _lastActiveTabByProject[previousArea] = ActiveTab;
        }

        ActiveProjectId = normalized;
        ActiveWorktreeId = normalizedWt;
        RebuildVisibleTabStrips();
        ProjectScopeChanged?.Invoke(this, (ActiveProjectId, ActiveWorktreeId));

        if (!string.IsNullOrWhiteSpace(previousProjectId))
        {
            CleanupIdleAutoOpenedTerminalsInArea(previousProjectId, previousWorktreeId);
        }
    }

    private void CleanupIdleAutoOpenedTerminalsInArea(string projectId, string? worktreeId)
    {
        var candidates = Tabs
            .OfType<TerminalTabViewModel>()
            .Where(t => MatchesArea(t, projectId, worktreeId) && t.CanAutoCloseOnScopeLeave())
            .ToList();

        foreach (var tab in candidates)
        {
            if (!tab.UsesDaemonSession)
            {
                CloseTab(tab);
                continue;
            }

            var pipeName = tab.DaemonPipeName ?? TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
            _ = Task.Run(async () =>
            {
                var sessions = await PylonTerminalDaemonClient.TryListSessionsAsync(pipeName: pipeName, timeoutMs: 400)
                    .ConfigureAwait(false);
                if (sessions is null)
                {
                    // Daemon unreachable or timed out: keep running sessions alive rather than risking active work.
                    if (tab.IsSessionRunning)
                    {
                        return;
                    }
                }
                else
                {
                    var info = sessions.FirstOrDefault(s =>
                        string.Equals(s.SessionKey, tab.TabKey, StringComparison.OrdinalIgnoreCase));
                    if (info is not null &&
                        (info.ClientCount > 1 ||
                         !string.IsNullOrWhiteSpace(info.ActiveAgent) ||
                         info.HasActiveChildProcess))
                    {
                        return;
                    }
                }

                _dispatcher.Invoke(() =>
                {
                    if (Tabs.Contains(tab) && !MatchesActiveProject(tab) && tab.CanAutoCloseOnScopeLeave())
                    {
                        CloseTab(tab);
                    }
                });
            });
        }
    }

    private void RebuildVisibleTabStrips()
    {
        _isRebuildingVisibleStrips = true;
        try
        {
            PrimaryTabs.Clear();
            SplitTabs.Clear();

            foreach (var tab in Tabs)
            {
                if (!MatchesActiveProject(tab))
                {
                    continue;
                }

                if (_splitAssignedTabs.Contains(tab))
                {
                    SplitTabs.Add(tab);
                }
                else
                {
                    PrimaryTabs.Add(tab);
                }
            }
        }
        finally
        {
            _isRebuildingVisibleStrips = false;
        }

        SplitTab = SplitTabs.FirstOrDefault();

        WorkspaceTabViewModel? restoredActive = null;
        if (ActiveAreaKey is { } activeArea &&
            _lastActiveTabByProject.TryGetValue(activeArea, out var remembered) &&
            PrimaryTabs.Contains(remembered))
        {
            restoredActive = remembered;
        }

        ActiveTab = restoredActive ?? PrimaryTabs.FirstOrDefault();
        RefreshActiveTileRoot();
        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);
        if (ActiveTab is TerminalTabViewModel restoredTerminal)
        {
            (restoredTerminal.FocusedPane ?? restoredTerminal).RequestTerminalFocus();
        }
    }

    private bool _isRedirectingActiveTab;

    partial void OnActiveTabChanged(WorkspaceTabViewModel? value)
    {
        if (!_isRedirectingActiveTab && value is not null && SplitTabs.Contains(value))
        {
            _isRedirectingActiveTab = true;
            try
            {
                SplitTab = value;
                ActiveTab = PrimaryTabs.FirstOrDefault();
            }
            finally
            {
                _isRedirectingActiveTab = false;
            }
            return;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        if (value is TerminalTabViewModel activeTerminal)
        {
            (activeTerminal.FocusedPane ?? activeTerminal).RequestTerminalFocus();
        }
    }

    public GroupChatTabViewModel OpenOrFocusGroupChat(
        string roomId,
        string title,
        string subtitle,
        IWorkspaceStateService workspaceState,
        Func<IReadOnlyList<string>, string, Task> onCreateWork,
        Func<string, IReadOnlyList<string>, string, Task> onInviteProjects,
        Func<string, string, string, Task> onMentionWorktree,
        Func<string, string, Task> onSendToOrchestrator)
    {
        var normalizedRoomId = string.IsNullOrWhiteSpace(roomId) ? "general" : roomId.Trim();
        var key = $"chat:{normalizedRoomId}";
        if (FindTab<GroupChatTabViewModel>(key) is { } existing)
        {
            existing.RefreshFromState();
            ActiveTab = existing;
            return existing;
        }

        var tab = new GroupChatTabViewModel(
            normalizedRoomId,
            title,
            subtitle,
            workspaceState,
            onCreateWork,
            onInviteProjects,
            onMentionWorktree,
            onSendToOrchestrator);
        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public void RefreshOpenGroupChats()
    {
        foreach (var chatTab in Tabs.ToList().OfType<GroupChatTabViewModel>())
        {
            chatTab.RefreshFromState();
        }
    }

    public void SyncProjectName(ProjectModel updatedProject)
    {
        if (updatedProject is null)
        {
            return;
        }

        foreach (var tab in Tabs.ToList())
        {
            if (!string.Equals(tab.ProjectId, updatedProject.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (tab is TerminalTabViewModel term &&
                string.IsNullOrWhiteSpace(term.WorktreeId) &&
                WorkspacePath.IsSame(term.InitialWorkingDirectory, updatedProject.RootPath))
            {
                term.UpdateLabel(updatedProject.Name);
            }
            else if (tab is DocumentWorkspaceTabViewModel docContainer)
            {
                docContainer.UpdateProjectName(updatedProject.Name);
                foreach (var pane in docContainer.EnumeratePanes())
                {
                    if (pane.Document is AutomationHistoryTabViewModel history)
                    {
                        history.Refresh();
                        pane.Subtitle = history.Subtitle;
                    }
                    else if (pane.Document is AgentChatTabViewModel chat &&
                             WorkspacePath.IsSame(chat.WorkingDirectory, updatedProject.RootPath))
                    {
                        chat.Title = $"{updatedProject.Name} · {chat.AgentLabel}";
                    }
                }
            }
        }
    }

    public WorkGraphTabViewModel OpenOrFocusWorkGraph(
        WorkGraphSnapshot snapshot,
        Action<string> onApproveWork,
        Action<string> onWorktreeSelected,
        Action<string, string?> onOpenAgentTerminal,
        Action<string, string> onOpenPowerShell,
        Action<string>? onResumeWorktreeTerminal = null)
    {
        var key = $"graph:{snapshot.WorkId}";
        if (FindTab<WorkGraphTabViewModel>(key) is { } existing)
        {
            existing.UpdateSnapshot(snapshot);
            ActiveTab = existing;
            return existing;
        }

        var tab = new WorkGraphTabViewModel(
            snapshot,
            onApproveWork,
            onWorktreeSelected,
            onOpenAgentTerminal,
            onOpenPowerShell,
            onResumeWorktreeTerminal);

        Tabs.Add(tab);
        ActiveTab = tab;
        return tab;
    }

    public TeamOfficeTabViewModel OpenOrFocusTeamOffice(
        Pylon.Core.Delegations.DelegationBoardState initialBoard,
        bool isDemoMode,
        Func<TeamOfficeDecisionRequest, Task<TeamOfficeActionResult>> onDecisionAsync,
        Func<string, string, Task<TeamOfficeActionResult>> onJumpToSessionAsync,
        Action<bool> onToggleDemoMode,
        Action onRefreshRequested,
        Action<string>? onDismissDelegation = null)
    {
        if (FindOpenTeamOffice() is { } open)
        {
            open.Office.UpdateBoard(initialBoard, isDemoMode);

            if (ActivatePoppedOutTile?.Invoke(open.Root, false) == true ||
                (!ReferenceEquals(open.Pane, open.Root) && ActivatePoppedOutTile?.Invoke(open.Pane, false) == true))
            {
                return open.Office;
            }

            if (string.Equals(AreaKeyOf(open.Root), ActiveAreaKey, StringComparison.OrdinalIgnoreCase))
            {
                open.Root.SetFocusedPane(open.Pane);
                FocusExistingOrRestoreVisible(open.Root);
                TabsChanged?.Invoke(this, EventArgs.Empty);
                return open.Office;
            }

            // Team Office is open in another workspace area: bring it into the active area so the titlebar button always shows it.
            if (open.Root.HasSplitPane || open.Pane.IsSplitChild)
            {
                open.Pane.DetachSelfForPopout();
                open.Pane.ProjectId = ActiveProjectId;
                open.Pane.AssignArea(ActiveWorktreeId);
                open.Office.ProjectId = ActiveProjectId;
                open.Office.AssignArea(ActiveWorktreeId);
                WireDocumentWorkspace(open.Pane);
                Tabs.Add(open.Pane);
                ActiveTab = open.Pane;
                TabsChanged?.Invoke(this, EventArgs.Empty);
                return open.Office;
            }

            var previousArea = AreaKeyOf(open.Root);
            _tileTree.DetachLeaf(previousArea, open.Root);
            open.Root.ProjectId = ActiveProjectId;
            open.Root.AssignArea(ActiveWorktreeId);
            open.Office.ProjectId = ActiveProjectId;
            open.Office.AssignArea(ActiveWorktreeId);
            _tileTree.EnsureLeaf(AreaKeyOf(open.Root), open.Root);
            RebuildVisibleTabStrips();
            ActiveTab = open.Root;
            TabsChanged?.Invoke(this, EventArgs.Empty);
            return open.Office;
        }

        var effectiveProjectId = ActiveProjectId;
        var tab = new TeamOfficeTabViewModel(
            initialBoard,
            isDemoMode,
            onDecisionAsync,
            onJumpToSessionAsync,
            onToggleDemoMode,
            onRefreshRequested,
            onDismissDelegation,
            _themeService.CurrentTheme)
        {
            ProjectId = effectiveProjectId
        };

        var container = new DocumentWorkspaceTabViewModel(
            TeamOfficeTabViewModel.CardKey,
            tab.Title,
            effectiveProjectId,
            tab);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        ActiveTab = container;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public void RefreshOpenTeamOffice(Pylon.Core.Delegations.DelegationBoardState board, bool isDemoMode)
    {
        if (FindOpenTeamOffice() is { } open)
        {
            open.Office.UpdateBoard(board, isDemoMode);
            return;
        }

        if (FindTab<TeamOfficeTabViewModel>(TeamOfficeTabViewModel.DefaultTabKey) is { } legacy)
        {
            legacy.UpdateBoard(board, isDemoMode);
        }
    }

    private (DocumentWorkspaceTabViewModel Root, DocumentWorkspaceTabViewModel Pane, TeamOfficeTabViewModel Office)? FindOpenTeamOffice()
    {
        foreach (var doc in Tabs.OfType<DocumentWorkspaceTabViewModel>())
        {
            foreach (var pane in doc.EnumeratePanes())
            {
                if (pane.Document is TeamOfficeTabViewModel office)
                {
                    return (doc, pane, office);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Shows the commit history of <paramref name="repoPath"/> as a card (one per folder, with the card header,
    /// tiling and split like a diff card), reloading it.
    /// </summary>
    public DocumentWorkspaceTabViewModel OpenOrFocusGitHistory(string repoPath, string? projectId, string projectName, Func<GitHistoryTabViewModel> create)
    {
        var cardKey = $"history-card:{GitHistoryTabViewModel.KeyFor(repoPath)}";
        if (FindTab<DocumentWorkspaceTabViewModel>(cardKey) is { } existing)
        {
            FocusExistingOrRestoreVisible(existing);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            if (existing.Document is GitHistoryTabViewModel shown)
            {
                _ = shown.RefreshAsync();
            }

            return existing;
        }

        var history = create();
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        history.ProjectId = effectiveProjectId;
        var container = new DocumentWorkspaceTabViewModel(cardKey, projectName, effectiveProjectId, history);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        ActiveTab = container;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        _ = history.RefreshAsync();
        return container;
    }

    /// <summary>
    /// Shows the 4-week execution history of one bot automation inside its own dedicated area
    /// (switching the workspace view like a worktree rather than adding a tile to the bot's terminal area),
    /// refreshing its data.
    /// </summary>
    public DocumentWorkspaceTabViewModel OpenOrFocusAutomationHistory(
        string botFolder,
        string automationName,
        string? projectId,
        string projectName,
        Func<AutomationHistoryTabViewModel> create,
        string? areaScope = null)
    {
        var cardKey = $"automation-history-card:{AutomationHistoryTabViewModel.KeyFor(botFolder, automationName)}";
        if (FindTab<DocumentWorkspaceTabViewModel>(cardKey) is { } existing)
        {
            FocusExistingOrRestoreVisible(existing);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            if (existing.Document is AutomationHistoryTabViewModel shown)
            {
                shown.Refresh();
            }

            return existing;
        }

        var history = create();
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var effectiveArea = string.IsNullOrWhiteSpace(areaScope)
            ? AutomationHistoryTabViewModel.AreaScopeFor(automationName)
            : areaScope.Trim();
        history.ProjectId = effectiveProjectId;
        history.AssignArea(effectiveArea);
        var container = new DocumentWorkspaceTabViewModel(cardKey, projectName, effectiveProjectId, history);
        container.AssignArea(effectiveArea);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        ActiveTab = container;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return container;
    }

    /// <summary>
    /// Opens the Claude chat card for <paramref name="workingDirectory"/>, or focuses the one already open.
    /// One card per folder. Scratch pads follow the latest Claude session in that folder.
    /// </summary>
    public DocumentWorkspaceTabViewModel OpenOrFocusAgentChat(
        string workingDirectory,
        string title,
        string? projectId,
        string? projectName = null,
        bool returnToWorkspace = false,
        string? resumeSessionId = null,
        AgentType agent = AgentType.Claude)
    {
        var normalized = WorkspacePath.Normalize(workingDirectory);
        var cardKey = AgentChatTabViewModel.CardKeyFor(normalized);
        if (FindTab<DocumentWorkspaceTabViewModel>(cardKey) is { } existing)
        {
            FocusExistingOrRestoreVisible(existing, returnToWorkspace);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            return existing;
        }

        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var chat = new AgentChatTabViewModel(AgentChatTabViewModel.KeyFor(normalized), title, normalized, agent: agent)
        {
            ProjectId = effectiveProjectId
        };
        chat.RunEvent += (_, facts) => ChatRunEvent?.Invoke(this, (chat, facts));
        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            chat.LoadPreviousSession(resumeSessionId);
        }
        else if (ScratchFolder.IsScratch(normalized))
        {
            chat.FollowLatestSession();
        }

        var container = new DocumentWorkspaceTabViewModel(cardKey, projectName ?? title, effectiveProjectId, chat);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        ActiveTab = container;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return container;
    }

    public DocumentWorkspaceTabViewModel? FindAgentChatForDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var cardKey = AgentChatTabViewModel.CardKeyFor(WorkspacePath.Normalize(directory));
        return FindTab<DocumentWorkspaceTabViewModel>(cardKey);
    }

    /// <summary>열려 있는 Claude Chat 대화. 분할 칸도 각각 포함한다.</summary>
    public IReadOnlyList<AgentChatTabViewModel> ListOpenAgentChats()
    {
        var chats = new List<AgentChatTabViewModel>();
        foreach (var tab in Tabs)
        {
            if (tab is not DocumentWorkspaceTabViewModel card)
            {
                continue;
            }

            foreach (var document in card.EnumerateDocuments())
            {
                if (document is AgentChatTabViewModel chat)
                {
                    chats.Add(chat);
                }
            }
        }

        return chats;
    }

    /// <summary>
    /// Returns the most recently active open Chat pane for the exact normalized folder (project root or worktree).
    /// Prefers the card's currently focused Chat pane when multiple panes exist in the same folder.
    /// </summary>
    public AgentChatTabViewModel? FindLastActiveAgentChatForDirectory(string? directory, AgentChatTabViewModel? exclude = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var normalized = WorkspacePath.Normalize(directory);
        var candidates = new List<(AgentChatTabViewModel Chat, bool IsCardFocused)>();
        foreach (var tab in Tabs)
        {
            if (tab is not DocumentWorkspaceTabViewModel card)
            {
                continue;
            }

            foreach (var pane in card.EnumeratePanes())
            {
                if (pane.Document is AgentChatTabViewModel chat &&
                    !ReferenceEquals(chat, exclude) &&
                    WorkspacePath.IsSame(chat.WorkingDirectory, normalized))
                {
                    candidates.Add((chat, ReferenceEquals(card.RootTab.FocusedPane, pane)));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => c.Chat.LastActiveOrder)
            .ThenByDescending(c => c.IsCardFocused)
            .First()
            .Chat;
    }

    public AgentChatTabViewModel? FindAgentChatByKey(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return null;
        }

        var key = tabKey.Trim();
        return ListOpenAgentChats().FirstOrDefault(chat => string.Equals(chat.TabKey, key, StringComparison.OrdinalIgnoreCase));
    }

    public bool FocusAgentChatByKey(string? tabKey)
    {
        return FindAgentChatByKey(tabKey) is { } chat && FocusAgentChat(chat);
    }

    public bool FocusAgentChat(AgentChatTabViewModel chat)
    {
        foreach (var tab in Tabs)
        {
            if (tab is not DocumentWorkspaceTabViewModel card)
            {
                continue;
            }

            foreach (var pane in card.EnumeratePanes())
            {
                if (!ReferenceEquals(pane.Document, chat))
                {
                    continue;
                }

                FocusExistingOrRestoreVisible(card.RootTab);
                card.RootTab.SetFocusedPane(pane);
                ActiveTab = card.RootTab;
                TabsChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Adds a fresh Claude chat pane beside the focused pane of <paramref name="chatCard"/>.
    /// The new pane keeps its own saved conversation so it does not overwrite the folder's main chat.
    /// </summary>
    public DocumentWorkspaceTabViewModel OpenAgentChatSplit(
        DocumentWorkspaceTabViewModel chatCard,
        WorkspaceSplitOrientation orientation,
        AgentType? agent = null,
        string? title = null)
    {
        var root = chatCard.RootTab;
        var focused = root.FocusedPane ?? root;
        if (focused.Document is not AgentChatTabViewModel current)
        {
            return focused;
        }

        var conversationId = Guid.NewGuid().ToString("N");
        var normalized = WorkspacePath.Normalize(current.WorkingDirectory);
        var chat = new AgentChatTabViewModel(
            AgentChatTabViewModel.SplitKeyFor(normalized, conversationId),
            title ?? current.Title,
            normalized,
            conversationId: conversationId,
            agent: agent ?? current.Agent)
        {
            ProjectId = current.ProjectId ?? root.ProjectId
        };
        chat.RunEvent += (_, facts) => ChatRunEvent?.Invoke(this, (chat, facts));

        var pane = focused.OpenInSplitPane(chat, orientation);
        ActiveTab = root;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return pane;
    }

    public void RefreshOpenWorkGraphs(Func<string, WorkGraphSnapshot?> snapshotLookup)
    {
        foreach (var tab in Tabs.ToList().OfType<WorkGraphTabViewModel>())
        {
            var updated = snapshotLookup(tab.WorkId);
            if (updated is not null)
            {
                tab.UpdateSnapshot(updated);
            }
        }
    }

    public TerminalTabViewModel OpenOrFocusAgentTerminal(
        BotModel bot,
        IReadOnlyList<ProjectModel> registeredProjects,
        string workingDirectory,
        WorktreeModel? worktree = null)
    {
        var isWorktreeContext = worktree is not null;
        var key = isWorktreeContext
            ? $"agent-term:{bot.Id}@{worktree!.Id}"
            : $"agent-term:{bot.Id}";

        if (bot.IsChief && !isWorktreeContext)
        {
            try
            {
                _botHarnessService?.SyncOrchestratorInstructions(bot, registeredProjects);
            }
            catch
            {
                // Keep terminal open resilient even if disk sync fails transiently.
            }
        }
        else if (!bot.IsChief && !isWorktreeContext)
        {
            try
            {
                _botHarnessService?.MigrateLegacyGuidance(bot);
            }
            catch
            {
                // Keep terminal open resilient even if harness migration fails transiently.
            }
        }

        if (FindTab<TerminalTabViewModel>(key) is { } existing)
        {
            ActiveTab = existing;
            return existing;
        }

        var savedSession = isWorktreeContext ? null : _botSessionStore?.Load(bot);
        var effectiveWorkingDir = ResolveEffectiveAgentWorkingDirectory(
            bot,
            savedSession,
            workingDirectory,
            worktree);

        var projectSummary = string.Join(";", registeredProjects.Select(p => $"{p.Name}={p.RootPath}"));
        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;

        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = apiUrl;
        env["PYLON_BOT_ID"] = bot.Id;
        env["PYLON_BOT_NAME"] = bot.Name;
        env["PYLON_AGENT"] = bot.AgentBadge;
        env["PYLON_BOT_HARNESS"] = bot.HarnessPath;
        env["PYLON_PROJECTS"] = projectSummary;

        if (worktree is not null)
        {
            env["PYLON_WORKTREE_ID"] = worktree.Id;
            env["PYLON_WORKTREE_NAME"] = worktree.Name;
            env["PYLON_WORKTREE_PATH"] = worktree.Path;
            env["PYLON_WORKTREE_BRANCH"] = worktree.BranchName;
        }

        var title = worktree is not null
            ? $"{worktree.Name} ({bot.AgentBadge})"
            : (bot.IsChief ? $"CLI ({bot.AgentBadge})" : $"봇 · {bot.Name}");

        var label = worktree is not null
            ? $"{bot.Name} ({worktree.Name})"
            : bot.Name;

        var persistGlobalSession = !isWorktreeContext;
        var tab = new TerminalTabViewModel(
            key,
            title,
            effectiveWorkingDir,
            _sessionFactory,
            _dispatcher,
            env,
            bot,
            label: label,
            botSessionStore: persistGlobalSession ? _botSessionStore : null,
            restoredSession: savedSession,
            worktreeId: worktree?.Id,
            persistGlobalSession: persistGlobalSession);

        if (persistGlobalSession)
        {
            tab.WorkingDirectoryChanged += (_, newDir) =>
            {
                BotWorkingDirectoryChanged?.Invoke(this, (bot.Id, newDir));
            };
        }

        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public TerminalTabViewModel OpenOrFocusWorktreeResumeTerminal(
        WorktreeModel worktree,
        AgentType agentType,
        string? launchCommand,
        string? sessionId,
        BotModel? bot,
        IReadOnlyList<ProjectModel> registeredProjects,
        string fallbackWorkingDirectory,
        bool autoOpened = false)
    {
        var key = TerminalSessionKey.ForWorktree(worktree.Id);

        // A terminal already open for this worktree (whatever opened it) is where its agent lives:
        // show it instead of resuming the same conversation in a second process.
        if ((FindTab<TerminalTabViewModel>(key) ?? FindTerminalForDirectory(worktree.Path)) is { } existing)
        {
            if (!autoOpened)
            {
                existing.MarkExplicitlyOpened();
            }

            FocusExistingOrRestoreVisible(existing);
            return existing;
        }

        var effectiveWorkingDir = !string.IsNullOrWhiteSpace(worktree.Path) && Directory.Exists(worktree.Path)
            ? worktree.Path
            : (Directory.Exists(fallbackWorkingDirectory)
                ? fallbackWorkingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var projectSummary = string.Join(";", registeredProjects.Select(p => $"{p.Name}={p.RootPath}"));
        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;
        var agentBadge = AgentTypeMetadata.ToBadgeText(agentType);

        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = apiUrl;
        env["PYLON_WORKTREE_ID"] = worktree.Id;
        env["PYLON_WORKTREE_NAME"] = worktree.Name;
        env["PYLON_WORKTREE_PATH"] = worktree.Path;
        env["PYLON_WORKTREE_BRANCH"] = worktree.BranchName;
        env["PYLON_WORK_ID"] = worktree.WorkId;
        env["PYLON_AGENT"] = agentBadge;
        env["PYLON_PROJECTS"] = projectSummary;

        if (bot is not null)
        {
            env["PYLON_BOT_ID"] = bot.Id;
            env["PYLON_BOT_NAME"] = bot.Name;
            env["PYLON_BOT_HARNESS"] = bot.HarnessPath;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            env["PYLON_SESSION_ID"] = sessionId;
        }

        var title = $"{worktree.Name} ({agentBadge})";
        var tab = new TerminalTabViewModel(
            key,
            title,
            effectiveWorkingDir,
            _sessionFactory,
            _dispatcher,
            env,
            // Nothing to resume: a plain terminal, not the bot's agent.
            bot: launchCommand is null ? null : bot,
            label: $"{worktree.Name} ({agentBadge})",
            botSessionStore: null,
            restoredSession: null,
            worktreeId: worktree.Id,
            persistGlobalSession: false,
            overrideLaunchCommand: launchCommand,
            overrideAgentBadge: launchCommand is null ? null : agentBadge,
            initialSessionId: sessionId,
            isAutoOpened: autoOpened && launchCommand is null);

        tab.ProjectId = worktree.ProjectId;
        tab.SessionTitleChanged += (_, newTitle) =>
        {
            WorktreeSessionTitleChanged?.Invoke(this, (worktree.Id, newTitle));
        };
        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public int RestartAllTerminalTabs()
    {
        var terminals = Tabs.OfType<TerminalTabViewModel>().ToList();
        foreach (var tab in terminals)
        {
            tab.RestartSession();
        }

        return terminals.Count;
    }

    public TerminalTabViewModel OpenOrFocusPowerShell(
        string workingDirectory,
        string label,
        string? startupCommand = null,
        string? initialSessionId = null,
        string? projectId = null,
        bool autoOpened = false)
    {
        var normalized = WorkspacePath.Normalize(workingDirectory);
        var key = TerminalSessionKey.ForFolder(normalized);
        // Resuming an agent reuses any terminal already open in the folder; a plain shell request may add one.
        var sameFolder = string.IsNullOrWhiteSpace(startupCommand) ? null : FindTerminalForDirectory(normalized);
        if ((FindTab<TerminalTabViewModel>(key) ?? sameFolder) is { } existing)
        {
            if (!autoOpened)
            {
                existing.MarkExplicitlyOpened();
            }

            if (string.IsNullOrWhiteSpace(existing.ProjectId) && !string.IsNullOrWhiteSpace(projectId))
            {
                existing.ProjectId = projectId;
            }
            FocusExistingOrRestoreVisible(existing);
            return existing;
        }

        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;

        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = apiUrl;
        env["PYLON_WORKDIR"] = normalized;

        var worktreeId = WorktreeIdForPath?.Invoke(normalized);
        if (!string.IsNullOrWhiteSpace(worktreeId))
        {
            env["PYLON_WORKTREE_ID"] = worktreeId;
        }

        if (!string.IsNullOrWhiteSpace(initialSessionId))
        {
            env["PYLON_SESSION_ID"] = initialSessionId.Trim();
        }

        var tab = new TerminalTabViewModel(
            key,
            label,
            normalized,
            _sessionFactory,
            _dispatcher,
            env,
            bot: null,
            label: label,
            overrideLaunchCommand: startupCommand,
            initialSessionId: initialSessionId,
            isAutoOpened: autoOpened && string.IsNullOrWhiteSpace(startupCommand));

        tab.ProjectId = projectId ?? ActiveProjectId;
        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    /// <summary>
    /// Opens a new terminal tab for one automation run. Never reuses the folder's own terminal,
    /// even when that terminal is already open.
    /// </summary>
    public TerminalTabViewModel OpenAutomationTerminal(
        string workingDirectory,
        string automationName,
        string startupCommand,
        string? projectId = null)
    {
        var normalized = WorkspacePath.Normalize(workingDirectory);
        var key = TerminalSessionKey.ForAutomation(normalized, automationName, Guid.NewGuid().ToString("N")[..8]);
        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl) ? "http://127.0.0.1:0" : _localApiInfo.BaseUrl;
        env["PYLON_WORKDIR"] = normalized;

        var tab = new TerminalTabViewModel(
            key,
            automationName,
            normalized,
            _sessionFactory,
            _dispatcher,
            env,
            bot: null,
            label: automationName,
            overrideLaunchCommand: startupCommand);

        tab.ProjectId = projectId ?? ActiveProjectId;
        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    /// <summary>
    /// Opens a fresh terminal tab for an assistant-bot delegation handoff. Always creates its own session key
    /// so it never collides with the previous agent's terminal in the same repository.
    /// </summary>
    public TerminalTabViewModel OpenDelegationTerminal(
        string workingDirectory,
        string label,
        string? startupCommand,
        string? agentBadge = null,
        string? projectId = null,
        string? worktreeId = null,
        bool focus = false)
    {
        var normalized = WorkspacePath.Normalize(workingDirectory);
        var key = $"del:{Guid.NewGuid():N}";
        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl) ? "http://127.0.0.1:0" : _localApiInfo.BaseUrl;
        env["PYLON_WORKDIR"] = normalized;
        if (!string.IsNullOrWhiteSpace(agentBadge))
        {
            env["PYLON_AGENT"] = agentBadge;
        }

        var effectiveWorktreeId = string.IsNullOrWhiteSpace(worktreeId) ? WorktreeIdForPath?.Invoke(normalized) : worktreeId.Trim();
        if (!string.IsNullOrWhiteSpace(effectiveWorktreeId))
        {
            env["PYLON_WORKTREE_ID"] = effectiveWorktreeId;
        }

        var tab = new TerminalTabViewModel(
            key,
            label,
            normalized,
            _sessionFactory,
            _dispatcher,
            env,
            bot: null,
            label: label,
            worktreeId: effectiveWorktreeId,
            overrideLaunchCommand: startupCommand,
            overrideAgentBadge: agentBadge);

        tab.ProjectId = projectId ?? ActiveProjectId;
        if (!string.IsNullOrWhiteSpace(effectiveWorktreeId))
        {
            tab.AssignArea(effectiveWorktreeId);
        }

        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        if (focus)
        {
            ActiveTab = tab;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    /// <summary>
    /// The open terminal tab whose session runs in <paramref name="directory"/> (one with an agent first),
    /// so a workspace keeps one terminal however it was opened (sidebar click, resume, "open terminal").
    /// </summary>
    public TerminalTabViewModel? FindTerminalByKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : FindTab<TerminalTabViewModel>(key.Trim());

    /// <summary>
    /// Finds either a root terminal tab or a split pane inside a multi-pane terminal tab matching
    /// <paramref name="sessionId"/> (by TabKey or LastAgentSessionId).
    /// </summary>
    public (TerminalTabViewModel RootTab, TerminalTabViewModel Pane)? FindTerminalOrPaneByKey(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var target = sessionId.Trim();
        foreach (var root in Tabs.OfType<TerminalTabViewModel>())
        {
            if (string.Equals(root.TabKey, target, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root.LastAgentSessionId, target, StringComparison.OrdinalIgnoreCase))
            {
                return (root, root);
            }

            foreach (var pane in root.AllPanes)
            {
                if (string.Equals(pane.TabKey, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pane.LastAgentSessionId, target, StringComparison.OrdinalIgnoreCase))
                {
                    return (root, pane);
                }
            }
        }

        return null;
    }

    /// <summary>The card lying next to <paramref name="origin"/> in that direction within its workspace, if any.</summary>
    public WorkspaceTabViewModel? FindNeighborTile(WorkspaceTabViewModel origin, TileDropZone zone)
        => _tileTree.FindNeighbor(AreaKeyOf(origin), origin, zone);

    /// <summary>
    /// Opens one more terminal card in <paramref name="origin"/>'s workspace and docks it on the given side
    /// (a plain shell when <paramref name="startupCommand"/> is null).
    /// It is an extra card (own key), so it does not follow the "one terminal per workspace" reuse rule, and it
    /// does not take focus: the person keeps looking at what they were looking at.
    /// </summary>
    public TerminalTabViewModel OpenAgentCardBeside(
        TerminalTabViewModel origin,
        TileDropZone zone,
        string label,
        string? startupCommand,
        string? agentBadge)
        => OpenAgentCardBeside(origin, origin.InitialWorkingDirectory, zone, label, startupCommand, agentBadge, origin.WorktreeId);

    /// <summary>
    /// Opens one more terminal card beside <paramref name="origin"/> (a terminal or a Chat card)
    /// and starts <paramref name="startupCommand"/> in it.
    /// </summary>
    public TerminalTabViewModel OpenAgentCardBeside(
        WorkspaceTabViewModel origin,
        string workingDirectory,
        TileDropZone zone,
        string label,
        string? startupCommand,
        string? agentBadge,
        string? worktreeId = null)
    {
        var directory = WorkspacePath.Normalize(workingDirectory);
        var key = $"card:{Guid.NewGuid():N}";
        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;

        var env = CreateTerminalHookEnvironment();
        env["PYLON_API_URL"] = apiUrl;
        env["PYLON_WORKDIR"] = directory;
        if (!string.IsNullOrWhiteSpace(agentBadge))
        {
            env["PYLON_AGENT"] = agentBadge;
        }

        var effectiveWorktreeId = worktreeId ?? (origin as TerminalTabViewModel)?.WorktreeId ?? origin.AreaWorktreeId;
        if (!string.IsNullOrWhiteSpace(effectiveWorktreeId))
        {
            env["PYLON_WORKTREE_ID"] = effectiveWorktreeId;
        }

        var tab = new TerminalTabViewModel(
            key,
            label,
            directory,
            _sessionFactory,
            _dispatcher,
            env,
            bot: null,
            label: label,
            worktreeId: effectiveWorktreeId,
            overrideLaunchCommand: startupCommand,
            overrideAgentBadge: agentBadge);

        tab.ProjectId = origin.ProjectId ?? ActiveProjectId;
        if (origin.HasArea)
        {
            tab.AssignArea(origin.AreaWorktreeId);
        }

        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        DropTileRelativeTo(origin, tab, zone);
        return tab;
    }

    public TerminalTabViewModel? FindTerminalForDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        return Tabs.OfType<TerminalTabViewModel>()
            .Where(t => WorkspacePath.IsSame(t.InitialWorkingDirectory, directory))
            .OrderByDescending(t => t.GetFirstActiveAgentInAnyPane().HasValue)
            .FirstOrDefault();
    }

    public void FocusTerminal(TerminalTabViewModel tab)
    {
        FocusExistingOrRestoreVisible(tab);
        (tab.FocusedPane ?? tab).RequestTerminalFocus();
    }

    /// <summary>
    /// Opens a tab on a terminal session that already runs in the daemon (e.g. started from the TUI),
    /// attaching to it as it is: no startup command, so its agent isn't launched a second time.
    /// </summary>
    public TerminalTabViewModel AttachToDaemonSession(string sessionKey, string workingDirectory, string label, string? projectId, string? worktreeId, bool focus = true)
    {
        if (FindTab<TerminalTabViewModel>(sessionKey) is { } existing)
        {
            if (focus)
            {
                FocusExistingOrRestoreVisible(existing);
            }

            return existing;
        }

        var env = CreateTerminalHookEnvironment();
        if (!string.IsNullOrWhiteSpace(worktreeId))
        {
            env["PYLON_WORKTREE_ID"] = worktreeId;
        }

        var tab = new TerminalTabViewModel(
            sessionKey,
            label,
            workingDirectory,
            _sessionFactory,
            _dispatcher,
            env,
            label: label,
            worktreeId: worktreeId,
            persistGlobalSession: false);

        tab.ProjectId = projectId ?? ActiveProjectId;
        tab.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(tab);

        Tabs.Add(tab);
        if (focus)
        {
            ActiveTab = tab;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    private void FocusExistingOrRestoreVisible(WorkspaceTabViewModel tab, bool returnToWorkspace = false)
    {
        // A tile pulled out into its own window is still an open tab but is not in this window's tile tree.
        if (ActivatePoppedOutTile?.Invoke(tab, returnToWorkspace) == true)
        {
            return;
        }

        if (SplitTabs.Contains(tab))
        {
            SplitTab = tab;
        }
        else
        {
            if (MatchesActiveProject(tab) && !PrimaryTabs.Contains(tab))
            {
                PrimaryTabs.Add(tab);
            }
            ActiveTab = tab;
        }
    }

    public DocumentWorkspaceTabViewModel OpenOrFocusDocument(
        FileTreeNode node,
        string content,
        string? projectId,
        string? projectName,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null,
        bool openInSplit = false,
        WorkspaceSplitOrientation splitOrientation = WorkspaceSplitOrientation.Horizontal,
        DocumentWorkspaceTabViewModel? targetPane = null)
    {
        var innerDoc = CreateInnerDocumentViewModel(node, content, isForcedReadOnly, readOnlyReason);
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var effectiveProjectName = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        // One document card per area: a project root and each worktree keep their own.
        var containerKey = $"doc:{(effectiveProjectId ?? effectiveProjectName).ToLowerInvariant()}{AreaKeySuffix(effectiveProjectId)}";

        if (FindTab<DocumentWorkspaceTabViewModel>(containerKey) is { } existing)
        {
            if (openInSplit)
            {
                var splitTarget = targetPane ?? existing.FocusedPane ?? existing;
                splitTarget.OpenInSplitPane(innerDoc, splitOrientation);
            }
            else
            {
                existing.OpenOrReplaceInFocusedPane(innerDoc);
            }

            FocusExistingOrRestoreVisible(existing);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            return existing;
        }

        var container = new DocumentWorkspaceTabViewModel(
            containerKey,
            effectiveProjectName,
            effectiveProjectId,
            innerDoc);
        WireDocumentWorkspace(container);
        Tabs.Add(container);

        // In pure tiling mode, if a terminal is already open in the primary pane,
        // automatically place the new document tile beside it instead of hiding the terminal.
        var hasOpenPrimaryTerminal = PrimaryTabs.Any(t =>
            !ReferenceEquals(t, container) &&
            t is TerminalTabViewModel);
        if (hasOpenPrimaryTerminal && !HasSplitTab)
        {
            OpenInSplitPane(container, placeOnRight: true, splitOrientation);
        }
        else
        {
            ActiveTab = container;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        return container;
    }

    public DocumentWorkspaceTabViewModel OpenOrFocusBrowser(
        string? initialUrl,
        string? projectId,
        string? projectName,
        bool createNewCard = false)
    {
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var effectiveProjectName = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        var baseCardKey = $"browser:{(effectiveProjectId ?? effectiveProjectName).ToLowerInvariant()}{AreaKeySuffix(effectiveProjectId)}";

        if (!createNewCard && FindTab<DocumentWorkspaceTabViewModel>(baseCardKey) is { } existing)
        {
            var focusedWeb = existing.FocusedPane?.Document as WebBrowserTabViewModel
                ?? existing.Document as WebBrowserTabViewModel;
            if (focusedWeb is not null && !focusedWeb.IsLocalFile)
            {
                if (!string.IsNullOrWhiteSpace(initialUrl))
                {
                    focusedWeb.NavigateTo(initialUrl);
                }
            }
            else
            {
                var browserTab = new WebBrowserTabViewModel($"web:{Guid.NewGuid():N}", initialUrl)
                {
                    ProjectId = effectiveProjectId
                };
                existing.OpenOrReplaceInFocusedPane(browserTab);
            }

            FocusExistingOrRestoreVisible(existing);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            return existing;
        }

        var cardKey = FindTab<DocumentWorkspaceTabViewModel>(baseCardKey) is null
            ? baseCardKey
            : $"{baseCardKey}:{Guid.NewGuid():N}";
        var innerBrowser = new WebBrowserTabViewModel($"web:{Guid.NewGuid():N}", initialUrl)
        {
            ProjectId = effectiveProjectId
        };

        var container = new DocumentWorkspaceTabViewModel(
            cardKey,
            effectiveProjectName,
            effectiveProjectId,
            innerBrowser);
        WireDocumentWorkspace(container);
        Tabs.Add(container);

        var hasOpenPrimaryTerminal = PrimaryTabs.Any(t =>
            !ReferenceEquals(t, container) &&
            t is TerminalTabViewModel);
        if (hasOpenPrimaryTerminal && !HasSplitTab)
        {
            OpenInSplitPane(container, placeOnRight: true, WorkspaceSplitOrientation.Horizontal);
        }
        else
        {
            ActiveTab = container;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        return container;
    }

    public DocumentWorkspaceTabViewModel OpenFileAsDroppedTile(
        FileTreeNode node,
        string content,
        string? projectId,
        string? projectName,
        WorkspaceTabViewModel? targetTile,
        TileDropZone dropZone,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null)
    {
        var innerDoc = CreateInnerDocumentViewModel(node, content, isForcedReadOnly, readOnlyReason);
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var effectiveProjectName = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        var tileKey = $"doc-tile:{innerDoc.TabKey}:{Guid.NewGuid():N}";

        var container = new DocumentWorkspaceTabViewModel(
            tileKey,
            effectiveProjectName,
            effectiveProjectId,
            innerDoc);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        DropTileRelativeTo(targetTile, container, dropZone);
        return container;
    }

    private WorkspaceTabViewModel CreateInnerDocumentViewModel(
        FileTreeNode node,
        string content,
        bool isForcedReadOnly,
        string? readOnlyReason)
    {
        var isMarkdown = string.Equals(node.Extension, ".md", StringComparison.OrdinalIgnoreCase);
        if (isMarkdown)
        {
            var mdKey = $"md:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();
            var mdTab = new MarkdownViewerTabViewModel(
                mdKey,
                node.Name,
                node.FullPath,
                content,
                node.IsVirtual,
                _markdownRenderer,
                _fileSystem,
                _themeService.CurrentTheme,
                isForcedReadOnly,
                readOnlyReason);
            mdTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            return mdTab;
        }

        if (!node.IsVirtual && WebBrowserTabViewModel.ClassifyExtension(node.Extension) is { } webKind)
        {
            var webKey = $"webfile:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();
            var webTab = new WebBrowserTabViewModel(
                webKey,
                node.Name,
                node.FullPath,
                node.Extension,
                webKind,
                content,
                node.IsVirtual,
                _fileSystem,
                ResolveMappingRootPath(node),
                isForcedReadOnly,
                readOnlyReason);
            webTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            return webTab;
        }

        var key = $"code:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();
        var codeTab = new CodeViewerTabViewModel(
            key,
            node.Name,
            node.FullPath,
            node.Extension,
            content,
            node.IsVirtual,
            _fileSystem,
            isForcedReadOnly,
            readOnlyReason);
        codeTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
        codeTab.OpenExternalRequested += (_, path) => ExternalFileOpenRequested?.Invoke(this, path);
        return codeTab;
    }

    private static string? ResolveMappingRootPath(FileTreeNode node)
    {
        if (string.IsNullOrWhiteSpace(node.FullPath))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(node.FullPath);
            if (!string.IsNullOrWhiteSpace(node.RelativePath))
            {
                var normalizedRel = node.RelativePath
                    .Replace('/', Path.DirectorySeparatorChar)
                    .TrimStart(Path.DirectorySeparatorChar);
                var suffix = Path.DirectorySeparatorChar + normalizedRel;
                if (full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var candidateRoot = full[..^suffix.Length];
                    if (Directory.Exists(candidateRoot))
                    {
                        return candidateRoot;
                    }
                }
            }

            return Path.GetDirectoryName(full);
        }
        catch
        {
            return Path.GetDirectoryName(node.FullPath);
        }
    }

    private void WireDocumentWorkspace(DocumentWorkspaceTabViewModel tab)
    {
        tab.SplitPaneChanged += OnDocumentWorkspaceSplitChanged;
        tab.CloseTabRequested += OnDocumentWorkspaceCloseRequested;
        tab.PromoteChildToRootRequested += OnPromoteDocumentChildToRootRequested;
        tab.FileDroppedRequested += OnDocumentWorkspaceFileDropped;
    }

    private void UnwireDocumentWorkspace(DocumentWorkspaceTabViewModel tab)
    {
        tab.SplitPaneChanged -= OnDocumentWorkspaceSplitChanged;
        tab.CloseTabRequested -= OnDocumentWorkspaceCloseRequested;
        tab.PromoteChildToRootRequested -= OnPromoteDocumentChildToRootRequested;
        tab.FileDroppedRequested -= OnDocumentWorkspaceFileDropped;
    }

    private void OnDocumentWorkspaceSplitChanged(object? sender, EventArgs e)
    {
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDocumentWorkspaceCloseRequested(object? sender, EventArgs e)
    {
        if (sender is WorkspaceTabViewModel tab)
        {
            CloseTab(tab);
        }
    }

    private void OnPromoteDocumentChildToRootRequested(object? sender, DocumentWorkspaceTabViewModel newRoot)
    {
        if (sender is not DocumentWorkspaceTabViewModel oldRoot)
        {
            return;
        }

        var idx = Tabs.IndexOf(oldRoot);
        if (idx < 0)
        {
            return;
        }

        UnwireDocumentWorkspace(oldRoot);
        WireDocumentWorkspace(newRoot);

        var wasActive = ReferenceEquals(ActiveTab, oldRoot);
        Tabs[idx] = newRoot;
        if (wasActive)
        {
            ActiveTab = newRoot;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDocumentWorkspaceFileDropped(
        object? sender,
        (DocumentWorkspaceTabViewModel TargetPane, FileTreeNode FileNode, WorkspaceSplitOrientation Orientation) args)
    {
        DocumentFileDropRequested?.Invoke(this, args);
    }


    private Dictionary<string, string> CreateTerminalHookEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PYLON_SESSION"] = "1"
        };

        // For the default GUI pipe, leave PYLON_PIPE_NAME and PYLON_API_TOKEN unset so pylon-hook.ps1
        // reads the live ~/.pylon/runtime.json (avoiding stale tokens when a daemon terminal survives a GUI restart).
        // Isolated instances (--state-path / --smoke-test / tests) use a custom pipe name and do not publish runtime.json.
        var pipeName = ResolvePipeName();
        if (!string.Equals(pipeName, PylonHookPipeService.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
        {
            env["PYLON_PIPE_NAME"] = pipeName;
            if (!string.IsNullOrWhiteSpace(_localApiInfo.SessionToken))
            {
                env["PYLON_API_TOKEN"] = _localApiInfo.SessionToken;
            }
        }

        return env;
    }

    private string ResolvePipeName()
    {
        if (!string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl) &&
            _localApiInfo.BaseUrl.StartsWith("pipe://", StringComparison.OrdinalIgnoreCase))
        {
            return _localApiInfo.BaseUrl["pipe://".Length..].Trim('/');
        }

        return PylonHookPipeService.DefaultPipeName;
    }

    public WorkspaceTabViewModel OpenOrFocusFile(
        FileTreeNode node,
        string content,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null)
    {
        var isMarkdown = string.Equals(node.Extension, ".md", StringComparison.OrdinalIgnoreCase);
        var key = $"{(isMarkdown ? "md" : "code")}:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();

        if (isMarkdown)
        {
            if (FindTab<MarkdownViewerTabViewModel>(key) is { } existingMd)
            {
                existingMd.ReloadFromDiskContent(content, isForcedReadOnly, readOnlyReason);
                ActiveTab = existingMd;
                return existingMd;
            }

            var mdTab = new MarkdownViewerTabViewModel(
                key,
                node.Name,
                node.FullPath,
                content,
                node.IsVirtual,
                _markdownRenderer,
                _fileSystem,
                _themeService.CurrentTheme,
                isForcedReadOnly,
                readOnlyReason);
            mdTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            mdTab.IsPreview = true;
            InsertOrReplacePreviewDocumentTab(mdTab);
            return mdTab;
        }

        if (!node.IsVirtual && WebBrowserTabViewModel.ClassifyExtension(node.Extension) is { } webKind)
        {
            var webKey = $"webfile:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();
            if (FindTab<WebBrowserTabViewModel>(webKey) is { } existingWeb)
            {
                if (existingWeb.SupportsCodeEditing)
                {
                    existingWeb.ReloadFromDiskContent(content, isForcedReadOnly, readOnlyReason);
                }
                else
                {
                    existingWeb.NotifyExternalFileChanged();
                }

                ActiveTab = existingWeb;
                return existingWeb;
            }

            var webTab = new WebBrowserTabViewModel(
                webKey,
                node.Name,
                node.FullPath,
                node.Extension,
                webKind,
                content,
                node.IsVirtual,
                _fileSystem,
                ResolveMappingRootPath(node),
                isForcedReadOnly,
                readOnlyReason);
            webTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            webTab.IsPreview = true;
            InsertOrReplacePreviewDocumentTab(webTab);
            return webTab;
        }

        if (FindTab<CodeViewerTabViewModel>(key) is { } existingCode)
        {
            existingCode.ReloadFromDiskContent(content, isForcedReadOnly, readOnlyReason);
            ActiveTab = existingCode;
            return existingCode;
        }

        var codeTab = new CodeViewerTabViewModel(
            key,
            node.Name,
            node.FullPath,
            node.Extension,
            content,
            node.IsVirtual,
            _fileSystem,
            isForcedReadOnly,
            readOnlyReason);
        codeTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
        codeTab.OpenExternalRequested += (_, path) => ExternalFileOpenRequested?.Invoke(this, path);
        codeTab.IsPreview = true;
        InsertOrReplacePreviewDocumentTab(codeTab);
        return codeTab;
    }

    private void InsertOrReplacePreviewDocumentTab(WorkspaceTabViewModel newDocTab)
    {
        var reusable = Tabs.ToList().LastOrDefault(t =>
            t.IsPreview &&
            !ReferenceEquals(t, SplitTab) &&
            ((t is CodeViewerTabViewModel code && !code.IsDirty) ||
             (t is MarkdownViewerTabViewModel md && !md.IsDirty) ||
             (t is WebBrowserTabViewModel web && !web.IsDirty)));

        var replaceIndex = reusable is not null ? Tabs.IndexOf(reusable) : -1;
        if (reusable is not null && replaceIndex >= 0)
        {
            reusable.OnClosed();
            Tabs[replaceIndex] = newDocTab;
        }
        else
        {
            Tabs.Add(newDocTab);
        }

        ActiveTab = newDocTab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void PinTab(WorkspaceTabViewModel? tab)
    {
        if (tab is not null)
        {
            tab.IsPreview = false;
        }
    }

    public void MoveTabToPane(WorkspaceTabViewModel source, bool toSplitPane, WorkspaceTabViewModel? insertBefore = null)
    {
        if (source is null || !Tabs.Contains(source))
        {
            return;
        }

        source.IsPreview = false;
        var targetList = toSplitPane ? SplitTabs : PrimaryTabs;
        var otherList = toSplitPane ? PrimaryTabs : SplitTabs;

        // If moving the last tab out of primary into split, just merge everything back to primary instead of leaving primary empty
        if (toSplitPane && PrimaryTabs.Count <= 1 && PrimaryTabs.Contains(source) && SplitTabs.Count == 0)
        {
            ActiveTab = source;
            return;
        }

        if (otherList.Contains(source))
        {
            otherList.Remove(source);
        }

        var currentIdx = targetList.IndexOf(source);
        if (insertBefore is not null && !ReferenceEquals(insertBefore, source))
        {
            var targetIdx = targetList.IndexOf(insertBefore);
            if (targetIdx >= 0)
            {
                if (currentIdx >= 0)
                {
                    if (currentIdx != targetIdx)
                    {
                        targetList.Move(currentIdx, targetIdx);
                    }
                }
                else
                {
                    targetList.Insert(targetIdx, source);
                }
            }
            else if (currentIdx < 0)
            {
                targetList.Add(source);
            }
        }
        else if (currentIdx < 0)
        {
            targetList.Add(source);
        }

        // Sync master Tabs order too when reordering within same list
        if (insertBefore is not null)
        {
            var oldMasterIdx = Tabs.IndexOf(source);
            var newMasterIdx = Tabs.IndexOf(insertBefore);
            if (oldMasterIdx >= 0 && newMasterIdx >= 0 && oldMasterIdx != newMasterIdx)
            {
                Tabs.Move(oldMasterIdx, newMasterIdx);
            }
        }

        // Ensure neither pane is left with an orphaned selection
        if (PrimaryTabs.Count == 0 && SplitTabs.Count > 0)
        {
            var promoted = SplitTabs.ToList();
            SplitTabs.Clear();
            foreach (var t in promoted)
            {
                PrimaryTabs.Add(t);
            }

            SplitTab = null;
            ActiveTab = source;
        }
        else if (toSplitPane)
        {
            SplitTab = source;
            if (ActiveTab is null || !PrimaryTabs.Contains(ActiveTab))
            {
                ActiveTab = PrimaryTabs.FirstOrDefault();
            }
        }
        else
        {
            ActiveTab = source;
            if (SplitTabs.Count == 0)
            {
                SplitTab = null;
            }
            else if (SplitTab is null || !SplitTabs.Contains(SplitTab))
            {
                SplitTab = SplitTabs.LastOrDefault();
            }
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);

        if (ActiveTab is TerminalTabViewModel remainingTerm)
        {
            (remainingTerm.FocusedPane ?? remainingTerm).RequestTerminalFocus();
        }
    }

    public void OpenInSplitPane(
        WorkspaceTabViewModel tab,
        bool placeOnRight = true,
        WorkspaceSplitOrientation orientation = WorkspaceSplitOrientation.Horizontal)
    {
        if (tab is null || !Tabs.Contains(tab))
        {
            return;
        }

        tab.IsPreview = false;

        // If only 1 tab exists total, keep it in primary pane
        if (Tabs.Count < 2)
        {
            MoveTabToPane(tab, toSplitPane: false);
            return;
        }

        SplitOrientation = orientation;

        if (placeOnRight)
        {
            // Move dragged tab OUT of PrimaryTabs INTO SplitTabs (Right or Bottom)
            MoveTabToPane(tab, toSplitPane: true);
        }
        else
        {
            // Place dragged tab in Primary (Left or Top) and move previous primary active tab into Split (Right or Bottom)
            var previousPrimary = ActiveTab;
            if (previousPrimary is not null && !ReferenceEquals(previousPrimary, tab) && PrimaryTabs.Contains(previousPrimary))
            {
                if (SplitTabs.Contains(tab))
                {
                    SplitTabs.Remove(tab);
                }

                if (!PrimaryTabs.Contains(tab))
                {
                    PrimaryTabs.Add(tab);
                }

                PrimaryTabs.Remove(previousPrimary);
                if (!SplitTabs.Contains(previousPrimary))
                {
                    SplitTabs.Add(previousPrimary);
                }

                ActiveTab = tab;
                SplitTab = previousPrimary;
            }
            else
            {
                MoveTabToPane(tab, toSplitPane: false);
            }
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);

        if (ActiveTab is TerminalTabViewModel remainingTerm)
        {
            (remainingTerm.FocusedPane ?? remainingTerm).RequestTerminalFocus();
        }
    }

    public void CloseSplitPane()
    {
        if (SplitTabs.Count > 0)
        {
            var moved = SplitTabs.ToList();
            SplitTabs.Clear();
            foreach (var tab in moved)
            {
                if (!PrimaryTabs.Contains(tab))
                {
                    PrimaryTabs.Add(tab);
                }
            }
        }

        SplitTab = null;
        if (ActiveTab is null && PrimaryTabs.Count > 0)
        {
            ActiveTab = PrimaryTabs[0];
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);

        if (ActiveTab is TerminalTabViewModel remainingTerm)
        {
            (remainingTerm.FocusedPane ?? remainingTerm).RequestTerminalFocus();
        }
    }

    public DocumentWorkspaceTabViewModel OpenOrFocusDiffCard(
        GitFileChange change,
        DiffDocument document,
        string? projectId,
        string? projectName,
        string? rootPath = null)
    {
        var innerKey = $"diff:{change.WorktreeId}:{change.RelativePath}".ToLowerInvariant();
        var fileName = Path.GetFileName(change.RelativePath);
        var effectiveProjectId = string.IsNullOrWhiteSpace(projectId) ? ActiveProjectId : projectId.Trim();
        var effectiveProjectName = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        var cardKey = $"diff-card:{(effectiveProjectId ?? effectiveProjectName).ToLowerInvariant()}{AreaKeySuffix(effectiveProjectId)}";

        var innerDiff = new GitDiffTabViewModel(innerKey, fileName, document, change, rootPath)
        {
            ProjectId = effectiveProjectId
        };

        if (FindTab<DocumentWorkspaceTabViewModel>(cardKey) is { } existing)
        {
            if (existing.Document is GitDiffTabViewModel prevDiff)
            {
                innerDiff.IsSideBySide = prevDiff.IsSideBySide;
            }

            existing.ReplaceDocument(innerDiff);
            FocusExistingOrRestoreVisible(existing);
            TabsChanged?.Invoke(this, EventArgs.Empty);
            return existing;
        }

        var container = new DocumentWorkspaceTabViewModel(
            cardKey,
            effectiveProjectName,
            effectiveProjectId,
            innerDiff);
        WireDocumentWorkspace(container);
        Tabs.Add(container);
        ActiveTab = container;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return container;
    }

    public IReadOnlyList<GitDiffTabViewModel> GetOpenLiveDiffTabs(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return [];
        }

        var normalizedRoot = NormalizeComparablePath(rootPath);
        if (string.IsNullOrEmpty(normalizedRoot))
        {
            return [];
        }

        var matches = new List<GitDiffTabViewModel>();
        foreach (var tab in Tabs)
        {
            if (tab is GitDiffTabViewModel directDiff &&
                directDiff.IsLiveWorktreeDiff &&
                string.Equals(NormalizeComparablePath(directDiff.RootPath), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(directDiff);
            }
            else if (tab is DocumentWorkspaceTabViewModel docTab)
            {
                foreach (var inner in docTab.EnumerateDocuments())
                {
                    if (inner is GitDiffTabViewModel nestedDiff &&
                        nestedDiff.IsLiveWorktreeDiff &&
                        string.Equals(NormalizeComparablePath(nestedDiff.RootPath), normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(nestedDiff);
                    }
                }
            }
        }

        return matches;
    }

    public IReadOnlyList<WorkspaceTabViewModel> GetOpenFileTabs(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return [];
        }

        var normalizedRoot = NormalizeComparablePath(rootPath);
        if (string.IsNullOrEmpty(normalizedRoot))
        {
            return [];
        }

        var matches = new List<WorkspaceTabViewModel>();
        foreach (var tab in Tabs)
        {
            if (IsMatchingOpenFileTab(tab, normalizedRoot))
            {
                matches.Add(tab);
            }
            else if (tab is DocumentWorkspaceTabViewModel docTab)
            {
                foreach (var inner in docTab.EnumerateDocuments())
                {
                    if (IsMatchingOpenFileTab(inner, normalizedRoot))
                    {
                        matches.Add(inner);
                    }
                }
            }
        }

        return matches;
    }

    private static bool IsMatchingOpenFileTab(WorkspaceTabViewModel tab, string normalizedRoot)
    {
        string? filePath = tab switch
        {
            CodeViewerTabViewModel { IsVirtual: false } code => code.FilePath,
            MarkdownViewerTabViewModel { IsVirtual: false } md => md.FilePath,
            WebBrowserTabViewModel { IsLocalFile: true, IsVirtual: false } web => web.FilePath,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalizedFile = NormalizeComparablePath(filePath);
        if (string.IsNullOrEmpty(normalizedFile))
        {
            return false;
        }

        return string.Equals(normalizedFile, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || normalizedFile.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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

    public void DetachTab(TerminalTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        UnwireTerminalNavigation(tab);
        tab.DetachForShutdown();
        Tabs.RemoveAt(index);
        TabDetached?.Invoke(this, tab);

        if (ReferenceEquals(SplitTab, tab))
        {
            SplitTab = SplitTabs.LastOrDefault();
        }

        if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = PrimaryTabs.Count > 0
                ? PrimaryTabs[Math.Min(index, PrimaryTabs.Count - 1)]
                : null;
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CloseTabByUser(WorkspaceTabViewModel? tab)
    {
        if (tab is null || !Tabs.Contains(tab))
        {
            return;
        }

        CloseTab(tab);
        TabClosedByUser?.Invoke(this, tab);
    }

    public void CloseTab(WorkspaceTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var wasInActiveArea = MatchesActiveProject(tab);

        if (tab is TerminalTabViewModel closingTerm)
        {
            UnwireTerminalNavigation(closingTerm);
        }
        else if (tab is DocumentWorkspaceTabViewModel closingDoc)
        {
            UnwireDocumentWorkspace(closingDoc);
        }

        tab.OnClosed();
        Tabs.RemoveAt(index);
        TabClosed?.Invoke(this, tab);

        if (ReferenceEquals(SplitTab, tab))
        {
            SplitTab = SplitTabs.LastOrDefault();
        }

        if (PrimaryTabs.Count == 0 && SplitTabs.Count > 0)
        {
            var promoted = SplitTabs.ToList();
            SplitTabs.Clear();
            foreach (var item in promoted)
            {
                PrimaryTabs.Add(item);
            }

            SplitTab = null;
            ActiveTab = PrimaryTabs.FirstOrDefault();
        }
        else if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = PrimaryTabs.Count > 0
                ? PrimaryTabs[Math.Min(index, PrimaryTabs.Count - 1)]
                : null;
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);

        if (wasInActiveArea && ActiveTab is TerminalTabViewModel remainingTerm)
        {
            (remainingTerm.FocusedPane ?? remainingTerm).RequestTerminalFocus();
        }
    }

    public void FocusTabByKey(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return;
        }

        var match = Tabs.ToList().FirstOrDefault(t => string.Equals(t.TabKey, tabKey, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return;
        }

        if (SplitTabs.Contains(match))
        {
            SplitTab = match;
            return;
        }

        ActiveTab = match;
    }

    public void RestoreSplitLayout(
        IReadOnlyList<string> splitTabKeys,
        string? splitActiveTabKey,
        WorkspaceSplitOrientation orientation)
    {
        if (splitTabKeys.Count == 0 || Tabs.Count < 2)
        {
            return;
        }

        var keySet = new HashSet<string>(splitTabKeys, StringComparer.OrdinalIgnoreCase);
        var matched = Tabs.Where(t => keySet.Contains(t.TabKey)).ToList();
        if (matched.Count == 0 || matched.Count >= Tabs.Count)
        {
            return;
        }

        SplitOrientation = orientation;

        foreach (var tab in matched)
        {
            PrimaryTabs.Remove(tab);
            if (!SplitTabs.Contains(tab))
            {
                SplitTabs.Add(tab);
            }
        }

        SplitTab = !string.IsNullOrWhiteSpace(splitActiveTabKey)
            ? SplitTabs.FirstOrDefault(t => string.Equals(t.TabKey, splitActiveTabKey, StringComparison.OrdinalIgnoreCase))
              ?? SplitTabs.FirstOrDefault()
            : SplitTabs.FirstOrDefault();

        if (ActiveTab is null || !PrimaryTabs.Contains(ActiveTab))
        {
            ActiveTab = PrimaryTabs.FirstOrDefault();
        }

        OnPropertyChanged(nameof(HasSplitTab));
        TabsChanged?.Invoke(this, EventArgs.Empty);

        if (ActiveTab is TerminalTabViewModel remainingTerm)
        {
            (remainingTerm.FocusedPane ?? remainingTerm).RequestTerminalFocus();
        }
    }

    public List<PersistedTabEntry> CapturePersistedTabs()
    {
        var entries = new List<PersistedTabEntry>();
        foreach (var tab in Tabs)
        {
            var isInSplitPane = SplitTabs.Contains(tab);
            if (tab is TerminalTabViewModel termTab)
            {
                var hasTermSplit = termTab.HasSplitPane;
                var termSplitOrientation = hasTermSplit ? termTab.SplitPaneOrientation.ToString() : null;
                var termSplitWorkDir = termTab.SplitPaneTerminal?.WorkingDirectory;
                var termLayout = termTab.IsInMultiPaneTab ? termTab.CaptureLayout() : null;

                if (termTab.IsAgentTerminal && !string.IsNullOrWhiteSpace(termTab.BotId))
                {
                    entries.Add(new PersistedTabEntry(
                        termTab.TabKey,
                        PersistedTabKind.AgentTerminal,
                        termTab.Title,
                        BotId: termTab.BotId,
                        WorkingDirectory: termTab.WorkingDirectory,
                        Label: termTab.Label,
                        IsInSplitPane: isInSplitPane,
                        HasTerminalSplit: hasTermSplit,
                        TerminalSplitOrientation: termSplitOrientation,
                        TerminalSplitWorkingDirectory: termSplitWorkDir,
                        TerminalLayout: termLayout));
                }
                else
                {
                    entries.Add(new PersistedTabEntry(
                        termTab.TabKey,
                        PersistedTabKind.PowerShellTerminal,
                        termTab.Title,
                        WorkingDirectory: termTab.WorkingDirectory,
                        Label: termTab.Label,
                        IsInSplitPane: isInSplitPane,
                        HasTerminalSplit: hasTermSplit,
                        TerminalSplitOrientation: termSplitOrientation,
                        TerminalSplitWorkingDirectory: termSplitWorkDir,
                        TerminalLayout: termLayout));
                }
            }
            else if (tab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel chatDoc } chatCard)
            {
                entries.Add(new PersistedTabEntry(
                    chatCard.TabKey,
                    PersistedTabKind.AgentChat,
                    chatDoc.Title,
                    WorkingDirectory: chatDoc.WorkingDirectory,
                    Label: chatCard.ProjectName,
                    IsInSplitPane: isInSplitPane,
                    Agent: chatDoc.AgentKey));
            }
            else if (tab is WorkGraphTabViewModel graphTab)
            {
                entries.Add(new PersistedTabEntry(
                    graphTab.TabKey,
                    PersistedTabKind.WorkGraph,
                    graphTab.Title,
                    WorkId: graphTab.WorkId,
                    IsInSplitPane: isInSplitPane));
            }
        }

        return entries;
    }

    public void PersistAllBotSessions()
    {
        foreach (var termTab in Tabs.ToList().OfType<TerminalTabViewModel>())
        {
            termTab.PersistBotSession(force: true);
        }
    }

    public void CloseAll(bool detachOnly = false, bool preserveActiveAgentsOnly = false)
    {
        foreach (var tab in Tabs.ToList())
        {
            if (tab is TerminalTabViewModel termTab)
            {
                UnwireTerminalNavigation(termTab);
                if (detachOnly)
                {
                    if (preserveActiveAgentsOnly)
                    {
                        termTab.CloseForShutdown(preserveActiveAgentsOnly: true);
                    }
                    else
                    {
                        termTab.DetachForShutdown();
                    }
                }
                else
                {
                    termTab.OnClosed();
                }
            }
            else
            {
                tab.OnClosed();
            }
        }

        Tabs.Clear();
        ActiveTab = null;
        SplitTab = null;
    }

    private string ResolveEffectiveAgentWorkingDirectory(
        BotModel bot,
        BotSessionState? savedSession,
        string fallbackWorkingDirectory,
        WorktreeModel? worktree)
    {
        if (worktree is not null &&
            !string.IsNullOrWhiteSpace(worktree.Path) &&
            Directory.Exists(worktree.Path))
        {
            return worktree.Path;
        }

        return ResolveBotWorkingDirectory(bot, savedSession, fallbackWorkingDirectory);
    }

    private string ResolveBotWorkingDirectory(
        BotModel bot,
        BotSessionState? savedSession,
        string fallbackWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(savedSession?.LastWorkingDirectory) &&
            Directory.Exists(savedSession.LastWorkingDirectory))
        {
            return savedSession.LastWorkingDirectory;
        }

        if (!string.IsNullOrWhiteSpace(bot.LastWorkingDirectory) &&
            Directory.Exists(bot.LastWorkingDirectory))
        {
            return bot.LastWorkingDirectory;
        }

        if (!string.IsNullOrWhiteSpace(bot.HarnessPath))
        {
            try
            {
                if (_botHarnessService is not null)
                {
                    var scaffold = _botHarnessService.ScaffoldHarness(bot);
                    if (Directory.Exists(scaffold.HarnessPath))
                    {
                        return scaffold.HarnessPath;
                    }
                }
                else if (Directory.Exists(bot.HarnessPath))
                {
                    return bot.HarnessPath;
                }
            }
            catch
            {
                // Fall back to project directory if harness path is not writable.
            }
        }

        return Directory.Exists(fallbackWorkingDirectory)
            ? fallbackWorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void OnThemeChanged(object? sender, AppThemeMode theme)
    {
        foreach (var mdTab in Tabs.ToList().OfType<MarkdownViewerTabViewModel>())
        {
            mdTab.ApplyTheme(theme);
        }

        foreach (var docWs in Tabs.ToList().OfType<DocumentWorkspaceTabViewModel>())
        {
            docWs.ApplyTheme(theme);
        }
    }

    private void WireTerminalNavigation(TerminalTabViewModel tab)
    {
        tab.NavigationRequested += OnTerminalNavigationRequested;
        tab.OpenFileInPylonRequested += OnTerminalOpenFileInPylonRequested;
        tab.PromoteChildToRootRequested += OnPromoteChildToRootRequested;
        tab.ActiveAgentChanged += OnTerminalActiveAgentChanged;
    }

    private void UnwireTerminalNavigation(TerminalTabViewModel tab)
    {
        tab.NavigationRequested -= OnTerminalNavigationRequested;
        tab.OpenFileInPylonRequested -= OnTerminalOpenFileInPylonRequested;
        tab.PromoteChildToRootRequested -= OnPromoteChildToRootRequested;
        tab.ActiveAgentChanged -= OnTerminalActiveAgentChanged;
    }

    private void OnTerminalOpenFileInPylonRequested(object? sender, string fullPath)
    {
        TerminalFileOpenRequested?.Invoke(this, fullPath);
    }

    private void OnTerminalActiveAgentChanged(object? sender, EventArgs e)
    {
        TerminalAgentsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPromoteChildToRootRequested(object? sender, TerminalTabViewModel newRoot)
    {
        if (sender is not TerminalTabViewModel oldRoot)
        {
            return;
        }

        var idx = Tabs.IndexOf(oldRoot);
        if (idx < 0)
        {
            return;
        }

        UnwireTerminalNavigation(oldRoot);
        newRoot.SplitPaneChanged += (_, _) => TabsChanged?.Invoke(this, EventArgs.Empty);
        WireTerminalNavigation(newRoot);

        var wasActive = ReferenceEquals(ActiveTab, oldRoot);
        Tabs[idx] = newRoot;
        if (wasActive)
        {
            ActiveTab = newRoot;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
        newRoot.RequestTerminalFocus();
    }

    private void OnTerminalNavigationRequested(object? sender, string action)
    {
        switch (action)
        {
            case "prevTab":
                FocusAdjacentTab(-1);
                break;
            case "nextTab":
                FocusAdjacentTab(1);
                break;
            case "closeTab":
                if (sender is WorkspaceTabViewModel tab)
                {
                    CloseTabByUser(tab);
                }
                break;
            case "detachTab":
                if (sender is TerminalTabViewModel detachTerm)
                {
                    DetachTab(detachTerm);
                }
                break;
            case "newWork":
            case "prevWork":
            case "nextWork":
            case "toggleHelp":
            case "toggleLeftSidebar":
            case "toggleRightInspector":
            case "prefixStart":
            case "prefixCancel":
                ShellActionRequested?.Invoke(this, action);
                break;
        }
    }

    [RelayCommand]
    public void QuickSplitSideBySide()
    {
        QuickSplitPrimary(WorkspaceSplitOrientation.Horizontal);
    }

    [RelayCommand]
    public void QuickSplitTopBottom()
    {
        QuickSplitPrimary(WorkspaceSplitOrientation.Vertical);
    }

    [RelayCommand]
    public void UnsplitAllTabs()
    {
        CloseSplitPane();
    }

    private void QuickSplitPrimary(WorkspaceSplitOrientation orientation)
    {
        if (PrimaryTabs.Count < 2)
        {
            return;
        }

        var secondary = PrimaryTabs.FirstOrDefault(t => !ReferenceEquals(t, ActiveTab));
        if (secondary is null)
        {
            return;
        }

        OpenInSplitPane(secondary, placeOnRight: true, orientation);
    }

    public void FocusAdjacentTab(int delta)
    {
        var list = PrimaryTabs.Count > 0 ? PrimaryTabs : Tabs;
        if (list.Count <= 1)
        {
            return;
        }

        var current = ActiveTab is not null ? list.IndexOf(ActiveTab) : 0;
        if (current < 0)
        {
            current = 0;
        }

        var nextIndex = ((current + delta) % list.Count + list.Count) % list.Count;
        var nextTab = list[nextIndex];
        ActiveTab = nextTab;
        if (nextTab is TerminalTabViewModel termTab)
        {
            (termTab.FocusedPane ?? termTab).RequestTerminalFocus();
        }
    }

    private T? FindTab<T>(string key) where T : WorkspaceTabViewModel
    {
        return Tabs
            .OfType<T>()
            .FirstOrDefault(t => string.Equals(t.TabKey, key, StringComparison.OrdinalIgnoreCase));
    }
}
