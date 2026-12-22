using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Workspace;

// The panes of one terminal tab. The root tab (the object in the tab strip) owns the layout tree; every pane points
// at it through RootTab. A split always divides the pane it was asked on (the focused one), never another pane.
public sealed partial class TerminalTabViewModel
{
    private TerminalPaneNode _paneLayout = null!;

    /// <summary>The tab's pane layout. Meaningful on the root tab; a child pane's own value is just itself.</summary>
    public TerminalPaneNode PaneLayout => _paneLayout;

    public bool IsSplitChild => !ReferenceEquals(RootTab, this);
    public bool ShowSplitToolbar => !IsSplitChild;
    public int PaneCount => RootTab._paneLayout.Panes().Count();
    public bool IsInMultiPaneTab => PaneCount > 1;
    public bool ShowFocusedBorder => IsPaneFocused && IsInMultiPaneTab;

    /// <summary>
    /// The pane on the other side of the split this pane opened (the split where it is the first side), if any.
    /// Panes split one after another read as a chain, root first.
    /// </summary>
    public TerminalTabViewModel? SplitPaneTerminal =>
        RootTab._paneLayout.Find(this) is { Parent: { } parent } node && ReferenceEquals(parent.First, node)
            ? parent.Second!.Panes().First()
            : null;

    public bool HasSplitPane => SplitPaneTerminal is not null;

    public WorkspaceSplitOrientation SplitPaneOrientation =>
        RootTab._paneLayout.Find(this) is { Parent: { } parent } node && ReferenceEquals(parent.First, node)
            ? parent.Orientation
            : WorkspaceSplitOrientation.Horizontal;

    public IReadOnlyList<TerminalTabViewModel> AllPanes => RootTab._paneLayout.Panes().ToList();

    private IEnumerable<TerminalTabViewModel> EnumeratePanes() => _paneLayout.Panes();

    private IEnumerable<TerminalTabViewModel> OtherPanes() =>
        _paneLayout.Panes().Where(p => !ReferenceEquals(p, this)).ToList();

    /// <summary>The pane beside this one in a direction ("left", "right", "up", "down"), or null at the edge.</summary>
    public TerminalTabViewModel? FindNeighborPane(string direction) => RootTab._paneLayout.Neighbor(this, direction);

    private void RefreshAllPaneStates()
    {
        foreach (var pane in RootTab.EnumeratePanes())
        {
            pane.OnPropertyChanged(nameof(ShowFocusedBorder));
            pane.OnPropertyChanged(nameof(CanCloseSelf));
            pane.OnPropertyChanged(nameof(HasSplitPane));
            pane.OnPropertyChanged(nameof(SplitPaneTerminal));
            pane.OnPropertyChanged(nameof(SplitPaneOrientation));
            pane.OnPropertyChanged(nameof(IsSplitChild));
            pane.OnPropertyChanged(nameof(ShowSplitToolbar));
            pane.OnPropertyChanged(nameof(PaneCount));
            pane.OnPropertyChanged(nameof(IsInMultiPaneTab));
            pane.OnPropertyChanged(nameof(PaneName));
            pane.OnPropertyChanged(nameof(PaneHeaderText));
        }
    }

    private void NotifyLayoutChanged()
    {
        RootTab.RefreshAllPaneStates();
        RootTab.OnPropertyChanged(nameof(PaneLayout));
        RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
    }

    [RelayCommand]
    public void SplitHorizontal()
    {
        OpenOrSwitchSplitPane(WorkspaceSplitOrientation.Horizontal);
    }

    [RelayCommand]
    public void SplitVertical()
    {
        OpenOrSwitchSplitPane(WorkspaceSplitOrientation.Vertical);
    }

    private void OpenOrSwitchSplitPane(
        WorkspaceSplitOrientation orientation,
        string? workingDirectoryOverride = null,
        string? startupCommand = null,
        string? initialSessionId = null,
        bool notify = true)
    {
        var targetDir = !string.IsNullOrWhiteSpace(workingDirectoryOverride)
            ? workingDirectoryOverride
            : ResolveCurrentWorkingDirectory();

        var child = CreateChildPane(NextSplitKey(), targetDir, startupCommand, initialSessionId);
        RootTab._paneLayout.InsertBeside(this, orientation, TerminalPaneNode.Leaf(child));
        RootTab.SetFocusedPane(child);

        if (notify)
        {
            NotifyLayoutChanged();
        }
        else
        {
            RootTab.RefreshAllPaneStates();
        }
    }

    private TerminalTabViewModel CreateChildPane(string key, string workingDirectory, string? startupCommand, string? initialSessionId)
    {
        var root = RootTab;
        return new TerminalTabViewModel(
            key,
            $"{root.Title} (분할)",
            workingDirectory,
            _sessionFactory,
            _dispatcher,
            _environmentVariables,
            bot: null,
            label: $"{root.Label} (분할)",
            botSessionStore: null,
            restoredSession: null,
            worktreeId: root.WorktreeId,
            persistGlobalSession: false,
            overrideLaunchCommand: startupCommand,
            initialSessionId: initialSessionId,
            isSplitChild: true,
            rootTab: root);
    }

    // "<root>:split" for the first split (what earlier versions used, so their sessions still reattach), then
    // ":split2", ":split3", ... A key a pane of this tab holds is never handed out again.
    private string NextSplitKey()
    {
        var root = RootTab;
        var used = new HashSet<string>(root.EnumeratePanes().Select(p => p.TabKey), StringComparer.OrdinalIgnoreCase);
        var key = $"{root.TabKey}:split";
        for (var n = 2; used.Contains(key); n++)
        {
            key = $"{root.TabKey}:split{n}";
        }

        return key;
    }

    [RelayCommand]
    public void CloseCurrentPane()
    {
        var root = RootTab;
        if (IsSplitChild)
        {
            // Focus goes to the pane that takes the space back (the nearest one across the split), as tmux does.
            var heir = root._paneLayout.Find(this) is { Parent: { } parent } node
                ? (ReferenceEquals(parent.First, node) ? parent.Second! : parent.First!).Panes().First()
                : root;
            root._paneLayout.Remove(this);
            CloseSelfOnly();
            root.SetFocusedPane(heir);
            NotifyLayoutChanged();
            (root.FocusedPane ?? root).RequestTerminalFocus();
            return;
        }

        if (PaneCount > 1)
        {
            var nextRoot = HandOverToNextRoot();
            CloseSelfOnly();
            nextRoot.RequestTerminalFocus();
            return;
        }

        // Closing ends the session, agent included, the same as the tab's close button.
        RequestTabNavigation("closeTab");
    }

    /// <summary>
    /// Drops this root pane when another synced client (e.g. TUI) removed it from the shared layout,
    /// promoting the next surviving pane without force-killing the remote session.
    /// </summary>
    internal TerminalTabViewModel? DetachRootForExternalRemoval()
    {
        if (IsSplitChild || PaneCount <= 1)
        {
            return null;
        }

        var nextRoot = HandOverToNextRoot();
        DetachForShutdown();
        return nextRoot;
    }

    /// <summary>
    /// This root pane leaves its tab: the next pane becomes the tab (taking the layout without this pane) and the
    /// tab strip swaps it in. This pane is left alone, as a tab of its own.
    /// </summary>
    private TerminalTabViewModel HandOverToNextRoot()
    {
        var layout = _paneLayout;
        layout.Remove(this);
        var nextRoot = layout.Panes().First();
        _paneLayout = TerminalPaneNode.Leaf(this);
        nextRoot.AdoptLayout(layout);
        PromoteChildToRootRequested?.Invoke(this, nextRoot);
        RefreshAllPaneStates();
        return nextRoot;
    }

    private void AdoptLayout(TerminalPaneNode layout)
    {
        _paneLayout = layout;
        foreach (var pane in layout.Panes())
        {
            pane.RootTab = this;
            if (!ReferenceEquals(pane, this))
            {
                pane._paneLayout = TerminalPaneNode.Leaf(pane);
            }
        }

        SetFocusedPane(this);
        NotifyLayoutChanged();
        SyncRootTabHeader();
    }

    internal void PromoteToRoot() => AdoptLayout(TerminalPaneNode.Leaf(this));

    /// <summary>
    /// Takes this pane out of its tab for a window of its own. Returns the pane to put it back beside, the
    /// orientation of the split it left, and whether it was the tab itself (then <c>Parent</c> is the pane that
    /// became the tab).
    /// </summary>
    public (TerminalTabViewModel? Parent, TerminalTabViewModel? NextChild, WorkspaceSplitOrientation Orientation, bool WasRootWithChild) DetachSelfForPopout()
    {
        var root = RootTab;
        var node = root._paneLayout.Find(this);
        var orientation = node?.Parent?.Orientation ?? WorkspaceSplitOrientation.Horizontal;
        if (node?.Parent is not { } parent)
        {
            return (null, null, orientation, false);
        }

        // The pane it goes back beside: the nearest pane on the other side of the split it leaves.
        var siblingSide = ReferenceEquals(parent.First, node) ? parent.Second! : parent.First!;
        var neighbor = siblingSide.Panes().First();

        if (IsSplitChild)
        {
            root._paneLayout.Remove(this);
            RootTab = this;
            _paneLayout = TerminalPaneNode.Leaf(this);
            SetFocusedPane(this);
            root.SetFocusedPane(root._paneLayout.Find(root.FocusedPane ?? root) is not null ? root.FocusedPane ?? root : root);
            root.NotifyLayoutChanged();
            RefreshAllPaneStates();
            return (neighbor, null, orientation, false);
        }

        var nextRoot = HandOverToNextRoot();
        SetFocusedPane(this);
        return (nextRoot, null, orientation, true);
    }

    /// <summary>Puts this pane (and any panes it holds as a tab of its own) back beside <paramref name="parent"/>.</summary>
    public void ReattachToParentPane(TerminalTabViewModel parent, WorkspaceSplitOrientation orientation)
    {
        var root = parent.RootTab;
        var moving = _paneLayout;
        if (!root._paneLayout.InsertBeside(parent, orientation, moving))
        {
            return;
        }

        _paneLayout = TerminalPaneNode.Leaf(this);
        foreach (var pane in moving.Panes())
        {
            pane.RootTab = root;
            pane._paneLayout = TerminalPaneNode.Leaf(pane);
        }

        root.SetFocusedPane(this);
        root.NotifyLayoutChanged();
    }

    private void CloseSelfOnly()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        PersistBotSession(force: true);
        UnwireSessionEvents(_session);
        // Removing a split pane writes the updated layout to layouts.json so other synced clients drop it too.
        EndSessionOnClose(forceKill: true);
    }

    /// <summary>Closes the pane on the other side of the split this pane opened, if any.</summary>
    public void CloseSplitPane()
    {
        SplitPaneTerminal?.CloseCurrentPane();
    }

    /// <summary>Restores a split saved by earlier versions: one pane beside the root.</summary>
    public void RestoreSplitPane(
        WorkspaceSplitOrientation orientation,
        string? workingDirectory = null,
        string? startupCommand = null,
        string? initialSessionId = null)
    {
        if (IsSplitChild)
        {
            return;
        }

        var targetDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : WorkingDirectory;

        OpenOrSwitchSplitPane(orientation, targetDir, startupCommand, initialSessionId, notify: false);
    }

    /// <summary>The layout as saved in state.json: each slot names its pane's session key and folder.</summary>
    public LayoutNode CaptureLayout() => ToLayoutNode(RootTab._paneLayout);

    private static LayoutNode ToLayoutNode(TerminalPaneNode node)
    {
        if (node.Pane is { } pane)
        {
            return LayoutNode.Slot(pane.TabKey, pane.Title, pane.WorkingDirectory, pane.WorktreeId, paneName: pane.PaneName);
        }

        var joined = LayoutNode.Join(
            node.Orientation == WorkspaceSplitOrientation.Vertical ? LayoutNode.Column : LayoutNode.Row,
            ToLayoutNode(node.First!),
            ToLayoutNode(node.Second!));
        joined.Ratio = node.Ratio;
        return joined;
    }

    /// <summary>
    /// Lays this (root) tab out as <paramref name="saved"/>: a pane already in the tab keeps its place in the new
    /// layout, every other slot becomes a pane with its saved session key (so it rejoins the shell the daemon kept
    /// running), and panes the layout no longer holds let go of their shell without ending it. A slot's launch
    /// command, or else <paramref name="resolveLaunch"/> from its folder, starts a pane whose shell is gone. The slot
    /// keyed <paramref name="savedRootKey"/> (default: this tab's key) is this tab. A layout without that slot, or
    /// with a key twice, is not used.
    /// </summary>
    /// <summary>Updates pane aliases from a synced layout snapshot without rewriting layouts.json.</summary>
    public void SyncPaneNamesFromLayout(LayoutNode saved)
    {
        var byKey = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in saved.Slots())
        {
            if (!string.IsNullOrWhiteSpace(slot.SessionKey))
            {
                byKey[slot.SessionKey] = slot.PaneName;
            }
        }

        foreach (var pane in RootTab.EnumeratePanes())
        {
            if (byKey.TryGetValue(pane.TabKey, out var name))
            {
                pane.SetPaneName(name, syncDaemonAndLayout: false);
            }
        }
    }

    public bool RestoreLayout(
        LayoutNode saved,
        Func<string, (string? Command, string? SessionId)>? resolveLaunch = null,
        string? savedRootKey = null)
    {
        var rootKey = string.IsNullOrWhiteSpace(savedRootKey) ? TabKey : savedRootKey;
        if (IsSplitChild || !WorkspaceLayoutOps.IsValid(saved))
        {
            return false;
        }

        var keys = saved.Slots().Select(s => s.SessionKey ?? string.Empty).ToList();
        if (keys.Any(string.IsNullOrWhiteSpace) ||
            keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count ||
            !keys.Contains(rootKey, StringComparer.OrdinalIgnoreCase) ||
            keys.Any(k => !string.Equals(k, rootKey, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(k, TabKey, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var had = OtherPanes().ToList();
        var existing = new Dictionary<string, TerminalTabViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var pane in had)
        {
            existing.TryAdd(pane.TabKey, pane);
        }

        var kept = new HashSet<TerminalTabViewModel>();
        _paneLayout = Build(saved);
        foreach (var pane in _paneLayout.Panes())
        {
            pane.RootTab = this;
        }

        foreach (var gone in had.Where(p => !kept.Contains(p)))
        {
            gone.DetachForShutdown();
        }

        SetFocusedPane(FocusedPane is { } focused && _paneLayout.Find(focused) is not null ? focused : this);
        RefreshAllPaneStates();
        NotifyLayoutChanged();
        return true;

        TerminalPaneNode Build(LayoutNode node)
        {
            if (!node.IsSplit)
            {
                if (string.Equals(node.SessionKey, rootKey, StringComparison.OrdinalIgnoreCase))
                {
                    SetPaneName(node.PaneName, syncDaemonAndLayout: false);
                    return TerminalPaneNode.Leaf(this);
                }

                if (existing.TryGetValue(node.SessionKey!, out var reused))
                {
                    reused.SetPaneName(node.PaneName, syncDaemonAndLayout: false);
                    kept.Add(reused);
                    return TerminalPaneNode.Leaf(reused);
                }

                var dir = !string.IsNullOrWhiteSpace(node.WorkingDirectory) && Directory.Exists(node.WorkingDirectory)
                    ? node.WorkingDirectory
                    : WorkingDirectory;
                var (command, sessionId) = !string.IsNullOrWhiteSpace(node.LaunchCommand)
                    ? (node.LaunchCommand, null)
                    : resolveLaunch?.Invoke(dir) ?? (null, null);
                var created = CreateChildPane(node.SessionKey!, dir, command, sessionId);
                created.SetPaneName(node.PaneName, syncDaemonAndLayout: false);
                return TerminalPaneNode.Leaf(created);
            }

            return TerminalPaneNode.Split(
                node.Split == LayoutNode.Column ? WorkspaceSplitOrientation.Vertical : WorkspaceSplitOrientation.Horizontal,
                Build(node.First!),
                Build(node.Second!),
                node.Ratio ?? 0.5);
        }
    }
}
