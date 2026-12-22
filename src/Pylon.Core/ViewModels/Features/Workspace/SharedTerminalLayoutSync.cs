using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Workspace;

/// <summary>
/// Keeps the panes of a workspace's own terminal tab and the TUI's cards for that workspace one layout: both live in
/// ~/.pylon/layouts.json under the workspace's board key ("wt:&lt;id&gt;" / "proj:&lt;id&gt;"). A split or close in
/// the app writes the tab's layout there; a change to the file (the TUI, <c>pylon card open</c>, another window) is
/// drawn into the tab when the layout still holds the tab's own session. Other terminal tabs are not shared.
/// </summary>
public sealed class SharedTerminalLayoutSync : IDisposable
{
    private readonly WorkspaceLayoutStore _store;
    private readonly IUiDispatcher _dispatcher;
    private readonly ObservableCollection<WorkspaceTabViewModel> _tabs;
    private readonly Func<string, string?> _boardKeyForTab;
    private readonly Func<TerminalTabViewModel, string, (string? Command, string? SessionId)>? _resolveLaunch;
    private readonly HashSet<TerminalTabViewModel> _wired = [];
    private readonly FileSystemWatcher? _watcher;
    private readonly Timer _debounce;
    private bool _applying;
    private bool _disposed;

    /// <param name="boardKeyForTab">The board key a tab key is the workspace terminal of; null for any other tab.</param>
    /// <param name="resolveLaunch">The command (and agent session) a new pane in that folder starts with when its shell is gone.</param>
    public SharedTerminalLayoutSync(
        WorkspaceLayoutStore store,
        IUiDispatcher dispatcher,
        ObservableCollection<WorkspaceTabViewModel> tabs,
        Func<string, string?> boardKeyForTab,
        Func<TerminalTabViewModel, string, (string? Command, string? SessionId)>? resolveLaunch = null,
        bool watchFile = true)
    {
        _store = store;
        _dispatcher = dispatcher;
        _tabs = tabs;
        _boardKeyForTab = boardKeyForTab;
        _resolveLaunch = resolveLaunch;
        _debounce = new Timer(_ => _dispatcher.Invoke(ApplyAll));

        _tabs.CollectionChanged += OnTabsChanged;
        foreach (var tab in _tabs.OfType<TerminalTabViewModel>())
        {
            Wire(tab);
        }

        if (!watchFile)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_store.FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                _watcher = new FileSystemWatcher(dir, Path.GetFileName(_store.FilePath))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
                };
                _watcher.Changed += (_, _) => Schedule();
                _watcher.Created += (_, _) => Schedule();
                _watcher.Renamed += (_, _) => Schedule();
                _watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // No live updates from the TUI; splits made here are still written.
        }
    }

    /// <summary>
    /// Lays <paramref name="tab"/> out as its workspace's shared layout. True when that layout holds the tab (it is
    /// now on screen, or already was); false when the tab is not a workspace terminal or no layout names it.
    /// </summary>
    public bool ApplyShared(TerminalTabViewModel tab)
    {
        if (tab.IsSplitChild || _boardKeyForTab(tab.TabKey) is not { } board)
        {
            return false;
        }

        LayoutNode? saved;
        try
        {
            saved = _store.Load(board);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (saved is null)
        {
            return false;
        }

        if (WorkspaceLayoutOps.FindSlot(saved, tab.TabKey) is null)
        {
            // Another client (e.g. TUI) closed this tab's root pane while keeping one of its split children:
            // promote the surviving child to root and let it adopt the remaining layout cleanly.
            var survivor = tab.AllPanes.FirstOrDefault(p =>
                !ReferenceEquals(p, tab) && WorkspaceLayoutOps.FindSlot(saved, p.TabKey) is not null);
            if (survivor is null)
            {
                return false;
            }

            TerminalTabViewModel? promoted;
            _applying = true;
            try
            {
                promoted = tab.DetachRootForExternalRemoval();
            }
            finally
            {
                _applying = false;
            }

            return promoted is not null && ApplyShared(promoted);
        }

        if (WorkspaceLayoutOps.Signature(saved) == WorkspaceLayoutOps.Signature(tab.CaptureLayout()))
        {
            // Keep custom pane aliases synchronized even when the split shape itself did not change.
            _applying = true;
            try
            {
                tab.SyncPaneNamesFromLayout(saved);
            }
            finally
            {
                _applying = false;
            }
            return true;
        }

        // A layout with a session twice (written by an older TUI) keeps each session's first place.
        if (!WorkspaceLayoutOps.HasDistinctKeys(saved))
        {
            saved = WithoutRepeats(saved);
            if (saved is null)
            {
                return false;
            }
        }

        _applying = true;
        try
        {
            return tab.RestoreLayout(saved, dir => _resolveLaunch?.Invoke(tab, dir) ?? (null, null));
        }
        finally
        {
            _applying = false;
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tab in _wired.ToList())
            {
                Unwire(tab);
            }
        }

        foreach (var tab in e.OldItems?.OfType<TerminalTabViewModel>() ?? [])
        {
            Unwire(tab);
        }

        foreach (var tab in (e.Action == NotifyCollectionChangedAction.Reset ? _tabs.OfType<TerminalTabViewModel>() : e.NewItems?.OfType<TerminalTabViewModel>()) ?? [])
        {
            Wire(tab);
        }
    }

    private void Wire(TerminalTabViewModel tab)
    {
        if (tab.IsSplitChild || !_wired.Add(tab))
        {
            return;
        }

        tab.SplitPaneChanged += OnSplitPaneChanged;
        ApplyShared(tab);
    }

    private void Unwire(TerminalTabViewModel tab)
    {
        if (_wired.Remove(tab))
        {
            tab.SplitPaneChanged -= OnSplitPaneChanged;
        }
    }

    private void OnSplitPaneChanged(object? sender, EventArgs e)
    {
        if (_applying || _disposed || sender is not TerminalTabViewModel tab || tab.IsSplitChild || !_wired.Contains(tab) ||
            _boardKeyForTab(tab.TabKey) is not { } board)
        {
            return;
        }

        var layout = tab.CaptureLayout();
        try
        {
            _store.Update(board, _ => layout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another process holds the file; the next change writes it again.
        }
    }

    private void Schedule()
    {
        if (!_disposed)
        {
            _debounce.Change(150, Timeout.Infinite);
        }
    }

    private void ApplyAll()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var tab in _wired.ToList())
        {
            ApplyShared(tab);
        }
    }

    private static LayoutNode? WithoutRepeats(LayoutNode root)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Strip(root.Clone());

        LayoutNode? Strip(LayoutNode node)
        {
            if (!node.IsSplit)
            {
                return !string.IsNullOrWhiteSpace(node.SessionKey) && seen.Add(node.SessionKey) ? node : null;
            }

            var first = Strip(node.First!);
            var second = Strip(node.Second!);
            if (first is null) return second;
            if (second is null) return first;
            node.First = first;
            node.Second = second;
            return node;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tabs.CollectionChanged -= OnTabsChanged;
        foreach (var tab in _wired.ToList())
        {
            Unwire(tab);
        }

        _watcher?.Dispose();
        _debounce.Dispose();
    }
}
