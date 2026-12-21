using CommunityToolkit.Mvvm.ComponentModel;

namespace Pylon.Core.ViewModels.Features.Workspace;

public enum TileDropZone
{
    Center,
    Left,
    Right,
    Top,
    Bottom
}

/// <summary>
/// Unified binary tiling tree node. A node is either a Leaf hosting a single workspace card
/// (terminal or document) or a Split hosting two child nodes with Horizontal (left/right) or
/// Vertical (top/bottom) orientation.
/// </summary>
public sealed partial class WorkspaceTileNode : ObservableObject
{

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLeaf))]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    private WorkspaceTabViewModel? _content;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLeaf))]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    private WorkspaceTileNode? _first;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLeaf))]
    [NotifyPropertyChangedFor(nameof(IsSplit))]
    private WorkspaceTileNode? _second;

    [ObservableProperty]
    private WorkspaceSplitOrientation _orientation = WorkspaceSplitOrientation.Horizontal;

    public bool IsSplit => First is not null && Second is not null;
    public bool IsLeaf => !IsSplit && Content is not null;

    public static WorkspaceTileNode CreateLeaf(WorkspaceTabViewModel content) => new()
    {
        Content = content
    };

    public static WorkspaceTileNode CreateSplit(
        WorkspaceTileNode first,
        WorkspaceTileNode second,
        WorkspaceSplitOrientation orientation) => new()
    {
        First = first,
        Second = second,
        Orientation = orientation
    };

    public IEnumerable<WorkspaceTileNode> EnumerateLeaves()
    {
        if (IsSplit)
        {
            foreach (var leaf in First!.EnumerateLeaves())
            {
                yield return leaf;
            }

            foreach (var leaf in Second!.EnumerateLeaves())
            {
                yield return leaf;
            }
        }
        else if (Content is not null)
        {
            yield return this;
        }
    }

    public WorkspaceTileNode? FindLeaf(WorkspaceTabViewModel content)
    {
        if (IsLeaf && ReferenceEquals(Content, content))
        {
            return this;
        }

        if (IsSplit)
        {
            return First!.FindLeaf(content) ?? Second!.FindLeaf(content);
        }

        return null;
    }

    /// <summary>
    /// The card next to <paramref name="content"/> in the given direction, by tree position (not pixels):
    /// the nearest leaf across the closest ancestor split on that axis. Null when nothing lies that way.
    /// </summary>
    public WorkspaceTabViewModel? FindNeighbor(WorkspaceTabViewModel content, TileDropZone zone)
    {
        if (zone == TileDropZone.Center)
        {
            return null;
        }

        return FindNeighborCore(this, content, zone, out _);
    }

    private static WorkspaceTabViewModel? FindNeighborCore(
        WorkspaceTileNode node, WorkspaceTabViewModel content, TileDropZone zone, out bool contains)
    {
        if (!node.IsSplit)
        {
            contains = node.IsLeaf && ReferenceEquals(node.Content, content);
            return null;
        }

        var wanted = zone is TileDropZone.Top or TileDropZone.Bottom
            ? WorkspaceSplitOrientation.Vertical
            : WorkspaceSplitOrientation.Horizontal;
        var towardFirst = zone is TileDropZone.Left or TileDropZone.Top;

        var inFirst = FindNeighborCore(node.First!, content, zone, out var firstHas);
        if (firstHas)
        {
            contains = true;
            if (inFirst is not null)
            {
                return inFirst;
            }

            // Leaving First across this split only helps when we are looking at Second's side.
            return node.Orientation == wanted && !towardFirst ? EdgeLeaf(node.Second!, wanted, nearFirstEdge: true) : null;
        }

        var inSecond = FindNeighborCore(node.Second!, content, zone, out var secondHas);
        contains = secondHas;
        if (!secondHas)
        {
            return null;
        }

        if (inSecond is not null)
        {
            return inSecond;
        }

        return node.Orientation == wanted && towardFirst ? EdgeLeaf(node.First!, wanted, nearFirstEdge: false) : null;
    }

    /// <summary>The leaf touching one edge of a subtree along an axis (the first edge = left/top).</summary>
    private static WorkspaceTabViewModel? EdgeLeaf(WorkspaceTileNode node, WorkspaceSplitOrientation axis, bool nearFirstEdge)
    {
        while (node.IsSplit)
        {
            node = node.Orientation == axis && !nearFirstEdge ? node.Second! : node.First!;
        }

        return node.Content;
    }

    public bool ReplaceContent(WorkspaceTabViewModel oldContent, WorkspaceTabViewModel newContent)
    {
        if (IsLeaf && ReferenceEquals(Content, oldContent))
        {
            Content = newContent;
            return true;
        }

        if (IsSplit)
        {
            return First!.ReplaceContent(oldContent, newContent)
                || Second!.ReplaceContent(oldContent, newContent);
        }

        return false;
    }
}

public sealed record TileDetachSnapshot(
    string ScopeKey,
    WorkspaceTabViewModel DetachedContent,
    WorkspaceTabViewModel? SiblingAnchor,
    TileDropZone RestoreZone);

/// <summary>
/// Manages per-workspace unified binary tile trees where terminal and document cards
/// are first-class peer leaves that can be freely detached, expanded, and re-inserted.
/// </summary>
public sealed class WorkspaceTileTreeManager
{
    public const string GlobalScopeKey = "__global__";
    private readonly Dictionary<string, WorkspaceTileNode?> _roots = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeScope(string? projectId)
        => string.IsNullOrWhiteSpace(projectId) ? GlobalScopeKey : projectId.Trim();

    public WorkspaceTileNode? GetRoot(string? projectId)
    {
        var key = NormalizeScope(projectId);
        return _roots.TryGetValue(key, out var root) ? root : null;
    }

    public WorkspaceTileNode EnsureLeaf(
        string? projectId,
        WorkspaceTabViewModel content,
        WorkspaceSplitOrientation defaultOrientation = WorkspaceSplitOrientation.Horizontal,
        bool placeFirst = false)
    {
        var key = NormalizeScope(projectId);
        var root = GetRoot(projectId);
        if (root is null)
        {
            var leaf = WorkspaceTileNode.CreateLeaf(content);
            _roots[key] = leaf;
            return leaf;
        }

        if (root.FindLeaf(content) is not null)
        {
            return root;
        }

        var newLeaf = WorkspaceTileNode.CreateLeaf(content);
        var nextRoot = placeFirst
            ? WorkspaceTileNode.CreateSplit(newLeaf, root, defaultOrientation)
            : WorkspaceTileNode.CreateSplit(root, newLeaf, defaultOrientation);
        _roots[key] = nextRoot;
        return nextRoot;
    }

    public WorkspaceTabViewModel? FindNeighbor(string? projectId, WorkspaceTabViewModel content, TileDropZone zone)
        => GetRoot(projectId)?.FindNeighbor(content, zone);

    public WorkspaceTileNode? ReplaceLeaf(string? projectId, WorkspaceTabViewModel oldContent, WorkspaceTabViewModel newContent)
    {
        var root = GetRoot(projectId);
        root?.ReplaceContent(oldContent, newContent);
        return root;
    }

    public TileDetachSnapshot? DetachLeaf(string? projectId, WorkspaceTabViewModel content)
    {
        var key = NormalizeScope(projectId);
        var root = GetRoot(projectId);
        if (root is null)
        {
            return null;
        }

        if (root.IsLeaf)
        {
            if (!ReferenceEquals(root.Content, content))
            {
                return null;
            }

            _roots[key] = null;
            return new TileDetachSnapshot(key, content, null, TileDropZone.Center);
        }

        var (newRoot, snapshot) = DetachRecursive(key, root, content);
        _roots[key] = newRoot;
        return snapshot;
    }

    public WorkspaceTileNode? InsertRelativeTo(
        string? projectId,
        WorkspaceTabViewModel? targetContent,
        WorkspaceTabViewModel movingContent,
        TileDropZone zone)
    {
        var key = NormalizeScope(projectId);
        // Ensure movingContent is not duplicated anywhere in this scope tree.
        DetachLeaf(projectId, movingContent);

        var root = GetRoot(projectId);
        var movingLeaf = WorkspaceTileNode.CreateLeaf(movingContent);
        if (root is null)
        {
            _roots[key] = movingLeaf;
            return movingLeaf;
        }

        var orientation = zone is TileDropZone.Top or TileDropZone.Bottom
            ? WorkspaceSplitOrientation.Vertical
            : WorkspaceSplitOrientation.Horizontal;
        var placeFirst = zone is TileDropZone.Left or TileDropZone.Top;

        if (targetContent is null || ReferenceEquals(targetContent, movingContent))
        {
            var wrapped = placeFirst
                ? WorkspaceTileNode.CreateSplit(movingLeaf, root, orientation)
                : WorkspaceTileNode.CreateSplit(root, movingLeaf, orientation);
            _roots[key] = wrapped;
            return wrapped;
        }

        var updated = InsertRecursive(root, targetContent, movingLeaf, orientation, placeFirst, out var inserted);
        if (!inserted)
        {
            updated = placeFirst
                ? WorkspaceTileNode.CreateSplit(movingLeaf, root, orientation)
                : WorkspaceTileNode.CreateSplit(root, movingLeaf, orientation);
        }

        _roots[key] = updated;
        return updated;
    }

    public WorkspaceTileNode? RestoreDetached(TileDetachSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        var scopeId = string.Equals(snapshot.ScopeKey, GlobalScopeKey, StringComparison.OrdinalIgnoreCase)
            ? null
            : snapshot.ScopeKey;
        return InsertRelativeTo(scopeId, snapshot.SiblingAnchor, snapshot.DetachedContent, snapshot.RestoreZone);
    }

    public void ClearAll()
    {
        _roots.Clear();
    }

    private static (WorkspaceTileNode? NewNode, TileDetachSnapshot? Snapshot) DetachRecursive(
        string scopeKey,
        WorkspaceTileNode node,
        WorkspaceTabViewModel target)
    {
        if (!node.IsSplit)
        {
            return (node, null);
        }

        if (node.First!.IsLeaf && ReferenceEquals(node.First.Content, target))
        {
            var siblingAnchor = node.Second!.EnumerateLeaves().FirstOrDefault()?.Content;
            var restoreZone = node.Orientation == WorkspaceSplitOrientation.Vertical ? TileDropZone.Top : TileDropZone.Left;
            return (node.Second, new TileDetachSnapshot(scopeKey, target, siblingAnchor, restoreZone));
        }

        if (node.Second!.IsLeaf && ReferenceEquals(node.Second.Content, target))
        {
            var siblingAnchor = node.First!.EnumerateLeaves().FirstOrDefault()?.Content;
            var restoreZone = node.Orientation == WorkspaceSplitOrientation.Vertical ? TileDropZone.Bottom : TileDropZone.Right;
            return (node.First, new TileDetachSnapshot(scopeKey, target, siblingAnchor, restoreZone));
        }

        var (nextFirst, snapFirst) = DetachRecursive(scopeKey, node.First, target);
        if (snapFirst is not null)
        {
            if (nextFirst is null)
            {
                return (node.Second, snapFirst);
            }

            node.First = nextFirst;
            return (node, snapFirst);
        }

        var (nextSecond, snapSecond) = DetachRecursive(scopeKey, node.Second, target);
        if (snapSecond is not null)
        {
            if (nextSecond is null)
            {
                return (node.First, snapSecond);
            }

            node.Second = nextSecond;
            return (node, snapSecond);
        }

        return (node, null);
    }

    private static WorkspaceTileNode InsertRecursive(
        WorkspaceTileNode node,
        WorkspaceTabViewModel targetContent,
        WorkspaceTileNode movingLeaf,
        WorkspaceSplitOrientation orientation,
        bool placeFirst,
        out bool inserted)
    {
        if (node.IsLeaf && ReferenceEquals(node.Content, targetContent))
        {
            inserted = true;
            return placeFirst
                ? WorkspaceTileNode.CreateSplit(movingLeaf, node, orientation)
                : WorkspaceTileNode.CreateSplit(node, movingLeaf, orientation);
        }

        if (node.IsSplit)
        {
            var nextFirst = InsertRecursive(node.First!, targetContent, movingLeaf, orientation, placeFirst, out var inFirst);
            if (inFirst)
            {
                node.First = nextFirst;
                inserted = true;
                return node;
            }

            var nextSecond = InsertRecursive(node.Second!, targetContent, movingLeaf, orientation, placeFirst, out var inSecond);
            if (inSecond)
            {
                node.Second = nextSecond;
                inserted = true;
                return node;
            }
        }

        inserted = false;
        return node;
    }
}

/// <summary>
/// Bounded LRU tracker for per-area tile views in the WPF host. Switching projects or scratch pads
/// hides and reveals each area's live view (preserving WebView2/xterm.js buffers without reset/replay)
/// while evicting least-recently-used hidden areas beyond <see cref="MaxCachedAreas"/> and pruning
/// areas whose tile tree became empty.
/// </summary>
public sealed class AreaTileHostCache<TView> where TView : class
{
    // Keep only the active area plus a small set of recently visited background areas alive
    // so switching between projects stays instant without accumulating dozens of hidden WebView2 hosts.
    public const int DefaultMaxCachedAreas = 4;

    private readonly Dictionary<string, TView> _views = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lru = new();

    public int MaxCachedAreas { get; }
    public int Count => _views.Count;

    public AreaTileHostCache(int maxCachedAreas = DefaultMaxCachedAreas)
    {
        MaxCachedAreas = Math.Max(1, maxCachedAreas);
    }

    public IReadOnlyCollection<KeyValuePair<string, TView>> Entries => _views;

    public bool TryGetView(string areaKey, out TView view) => _views.TryGetValue(areaKey, out view!);

    /// <summary>
    /// Synchronizes cached views against current tile roots and the active area.
    /// Returns every evicted or pruned view so the caller can remove it from the visual tree and dispose it.
    /// </summary>
    public List<(string AreaKey, TView View)> Sync(
        string activeAreaKey,
        WorkspaceTileNode? activeRoot,
        Func<string, WorkspaceTileNode?> rootLookup,
        Func<string, WorkspaceTileNode, TView> createView,
        Action<TView, WorkspaceTileNode> syncViewRoot,
        Action<TView, bool> setVisible)
    {
        var normalizedActive = WorkspaceTileTreeManager.NormalizeScope(activeAreaKey);
        var removed = new List<(string AreaKey, TView View)>();

        // 1. Prune areas whose tiles were all closed (e.g. background kill/cleanup) and refresh updated roots.
        foreach (var existingKey in _views.Keys.ToList())
        {
            var root = rootLookup(existingKey);
            if (root is null)
            {
                var dead = _views[existingKey];
                _views.Remove(existingKey);
                RemoveFromLru(existingKey);
                removed.Add((existingKey, dead));
                continue;
            }

            syncViewRoot(_views[existingKey], root);
        }

        // 2. Ensure the active area has a live view and move it to the MRU front.
        if (activeRoot is not null)
        {
            if (!_views.TryGetValue(normalizedActive, out var activeView))
            {
                activeView = createView(normalizedActive, activeRoot);
                _views[normalizedActive] = activeView;
            }
            else
            {
                syncViewRoot(activeView, activeRoot);
            }

            TouchLru(normalizedActive);
        }

        // 3. Evict least-recently-used hidden areas beyond the memory cap.
        while (_lru.Count > MaxCachedAreas && _lru.Last is { } tail)
        {
            var evictKey = tail.Value;
            if (activeRoot is not null && string.Equals(evictKey, normalizedActive, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            _lru.RemoveLast();
            if (_views.Remove(evictKey, out var evicted))
            {
                removed.Add((evictKey, evicted));
            }
        }

        // 4. Only the active area stays visible; all other cached areas stay alive but collapsed.
        foreach (var (areaKey, view) in _views)
        {
            var isVisible = activeRoot is not null &&
                            string.Equals(areaKey, normalizedActive, StringComparison.OrdinalIgnoreCase);
            setVisible(view, isVisible);
        }

        return removed;
    }

    public List<TView> Clear()
    {
        var all = _views.Values.ToList();
        _views.Clear();
        _lru.Clear();
        return all;
    }

    private void TouchLru(string key)
    {
        RemoveFromLru(key);
        _lru.AddFirst(key);
    }

    private void RemoveFromLru(string key)
    {
        for (var node = _lru.First; node is not null; node = node.Next)
        {
            if (string.Equals(node.Value, key, StringComparison.OrdinalIgnoreCase))
            {
                _lru.Remove(node);
                return;
            }
        }
    }
}
