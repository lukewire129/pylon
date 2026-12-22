using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.Services;

/// <summary>
/// One node of a workspace's card layout: either a split of two children or a slot. The layout says where the cards
/// are; which session sits in a slot is only a reference (<see cref="SessionKey"/>), so the same layout can be drawn
/// by the desktop app and by the TUI.
/// </summary>
public sealed class LayoutNode
{
    /// <summary>"row" = children side by side (left | right), "column" = stacked (top / bottom); null for a slot.</summary>
    public const string Row = "row";
    public const string Column = "column";

    public string? Split { get; set; }
    public LayoutNode? First { get; set; }
    public LayoutNode? Second { get; set; }

    /// <summary>A split's share of its length given to <see cref="First"/>; null means half. The desktop app keeps it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Ratio { get; set; }

    /// <summary>The terminal session shown in this slot (daemon session key). Null while the slot is empty.</summary>
    public string? SessionKey { get; set; }
    public string? Title { get; set; }
    /// <summary>Optional user-assigned pane alias within the workspace (e.g. "review", "api").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaneName { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? WorktreeId { get; set; }

    /// <summary>Started in the session the first time the slot is shown and the session does not exist yet.</summary>
    public string? LaunchCommand { get; set; }

    [JsonIgnore]
    public bool IsSplit => Split is not null && First is not null && Second is not null;

    public static LayoutNode Slot(string? sessionKey, string? title = null, string? workingDirectory = null,
        string? worktreeId = null, string? launchCommand = null, string? paneName = null) => new()
    {
        SessionKey = sessionKey,
        Title = title,
        PaneName = DaemonSessionResolver.NormalizePaneName(paneName),
        WorkingDirectory = workingDirectory,
        WorktreeId = worktreeId,
        LaunchCommand = launchCommand
    };

    public static LayoutNode Join(string split, LayoutNode first, LayoutNode second) => new()
    {
        Split = split,
        First = first,
        Second = second
    };

    private static LayoutNode WithRatio(LayoutNode node, double? ratio)
    {
        node.Ratio = ratio;
        return node;
    }

    public IEnumerable<LayoutNode> Slots()
    {
        if (IsSplit)
        {
            foreach (var s in First!.Slots()) yield return s;
            foreach (var s in Second!.Slots()) yield return s;
        }
        else
        {
            yield return this;
        }
    }

    public LayoutNode Clone() => IsSplit
        ? WithRatio(Join(Split!, First!.Clone(), Second!.Clone()), Ratio)
        : Slot(SessionKey, Title, WorkingDirectory, WorktreeId, LaunchCommand, PaneName);
}

/// <summary>Pure edits of a <see cref="LayoutNode"/> tree. Every method returns a new tree and leaves its input alone.</summary>
public static class WorkspaceLayoutOps
{
    /// <summary>
    /// The shape and session keys of a layout, not its titles, folders or sizes: two layouts with the same signature
    /// show the same sessions in the same places.
    /// </summary>
    public static string Signature(LayoutNode? node) => node is null
        ? string.Empty
        : node.IsSplit
            ? $"{node.Split![0]}({Signature(node.First)},{Signature(node.Second)})"
            : (node.SessionKey ?? "_").ToLowerInvariant();

    /// <summary>Whether no session key shows up in two slots.</summary>
    public static bool HasDistinctKeys(LayoutNode? root)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return root is null || root.Slots().All(s => string.IsNullOrWhiteSpace(s.SessionKey) || seen.Add(s.SessionKey));
    }

    public static LayoutNode? FindSlot(LayoutNode? root, string? sessionKey) =>
        root is null || string.IsNullOrWhiteSpace(sessionKey)
            ? null
            : root.Slots().FirstOrDefault(s => string.Equals(s.SessionKey, sessionKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <paramref name="added"/> next to the slot of <paramref name="originKey"/>, on the side <paramref name="zone"/>
    /// names; only that slot is split, wherever it sits in the tree. With no such slot the new one goes beside the
    /// whole layout.
    /// </summary>
    public static LayoutNode InsertBeside(LayoutNode? root, string? originKey, TileDropZone zone, LayoutNode added)
    {
        if (root is null)
        {
            return added;
        }

        var split = zone is TileDropZone.Top or TileDropZone.Bottom ? LayoutNode.Column : LayoutNode.Row;
        var addedFirst = zone is TileDropZone.Left or TileDropZone.Top;

        LayoutNode Pair(LayoutNode existing) => addedFirst
            ? LayoutNode.Join(split, added, existing)
            : LayoutNode.Join(split, existing, added);

        var copy = root.Clone();
        var target = FindSlot(copy, originKey);
        if (target is null)
        {
            return Pair(copy);
        }

        return ReplaceNode(copy, target, Pair(target.Clone()));
    }

    /// <summary>The tree without the slot of <paramref name="sessionKey"/>; its sibling takes the freed space. Null when it was the last slot.</summary>
    public static LayoutNode? Remove(LayoutNode? root, string? sessionKey)
    {
        if (root is null)
        {
            return null;
        }

        var copy = root.Clone();
        if (FindSlot(copy, sessionKey) is not { } target)
        {
            return copy;
        }

        return RemoveNode(copy, target);
    }

    /// <summary>
    /// The slot next to <paramref name="sessionKey"/> in the given direction, by tree position: across the closest
    /// split on that axis, the slot touching the origin's side. Null when nothing lies that way.
    /// </summary>
    public static LayoutNode? FindNeighbor(LayoutNode? root, string? sessionKey, TileDropZone zone)
    {
        if (root is null || zone == TileDropZone.Center)
        {
            return null;
        }

        var wanted = zone is TileDropZone.Top or TileDropZone.Bottom ? LayoutNode.Column : LayoutNode.Row;
        var towardFirst = zone is TileDropZone.Left or TileDropZone.Top;
        return Neighbor(root, sessionKey, wanted, towardFirst, out _);
    }

    /// <summary>True when the layout cannot be drawn as it stands (a split missing a child, a slot with no session twice…).</summary>
    public static bool IsValid(LayoutNode? root)
    {
        if (root is null)
        {
            return false;
        }

        if (root.Split is not null && !root.IsSplit)
        {
            return false;
        }

        if (root.IsSplit)
        {
            return root.Split is LayoutNode.Row or LayoutNode.Column && IsValid(root.First) && IsValid(root.Second);
        }

        return true;
    }

    private static LayoutNode? Neighbor(LayoutNode node, string? key, string wanted, bool towardFirst, out bool contains)
    {
        if (!node.IsSplit)
        {
            contains = string.Equals(node.SessionKey, key, StringComparison.OrdinalIgnoreCase) && key is not null;
            return null;
        }

        var inFirst = Neighbor(node.First!, key, wanted, towardFirst, out var firstHas);
        if (firstHas)
        {
            contains = true;
            if (inFirst is not null)
            {
                return inFirst;
            }

            return node.Split == wanted && !towardFirst ? Edge(node.Second!, wanted, nearFirstEdge: true) : null;
        }

        var inSecond = Neighbor(node.Second!, key, wanted, towardFirst, out var secondHas);
        contains = secondHas;
        if (!secondHas)
        {
            return null;
        }

        if (inSecond is not null)
        {
            return inSecond;
        }

        return node.Split == wanted && towardFirst ? Edge(node.First!, wanted, nearFirstEdge: false) : null;
    }

    private static LayoutNode Edge(LayoutNode node, string axis, bool nearFirstEdge)
    {
        while (node.IsSplit)
        {
            node = node.Split == axis && !nearFirstEdge ? node.Second! : node.First!;
        }

        return node;
    }

    private static LayoutNode ReplaceNode(LayoutNode root, LayoutNode target, LayoutNode replacement)
    {
        if (ReferenceEquals(root, target))
        {
            return replacement;
        }

        if (root.IsSplit)
        {
            root.First = ReplaceNode(root.First!, target, replacement);
            root.Second = ReplaceNode(root.Second!, target, replacement);
        }

        return root;
    }

    private static LayoutNode? RemoveNode(LayoutNode root, LayoutNode target)
    {
        if (ReferenceEquals(root, target))
        {
            return null;
        }

        if (!root.IsSplit)
        {
            return root;
        }

        var first = RemoveNode(root.First!, target);
        var second = RemoveNode(root.Second!, target);
        if (first is null) return second;
        if (second is null) return first;
        root.First = first;
        root.Second = second;
        return root;
    }
}

/// <summary>
/// The card layouts of every workspace, kept in ~/.pylon/layouts.json so the desktop app, the TUI and
/// `pylon card open` all read and change the same thing. A separate file (not state.json): either screen can write
/// it, and an older build that does not know it leaves it alone.
/// </summary>
public sealed class WorkspaceLayoutStore
{
    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, LayoutNode> Workspaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // The same file is opened by several processes; one machine-wide lock keeps a read-change-write whole.
    private readonly Mutex _mutex;

    public string FilePath { get; }

    public WorkspaceLayoutStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "layouts.json");
        _mutex = new Mutex(false, "Local\\PylonLayouts_" + Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(FilePath.ToLowerInvariant())))[..16]);
    }

    public LayoutNode? Load(string workspaceKey)
    {
        WithLock(() => { });
        var model = Read();
        return model.Workspaces.TryGetValue(workspaceKey, out var node) && WorkspaceLayoutOps.IsValid(node) ? node : null;
    }

    /// <summary>
    /// Reads the workspace's layout, lets <paramref name="change"/> turn it into the next one (null = no layout left)
    /// and writes the result, all under the lock. Returns what was written.
    /// </summary>
    public LayoutNode? Update(string workspaceKey, Func<LayoutNode?, LayoutNode?> change)
    {
        LayoutNode? result = null;
        WithLock(() =>
        {
            var model = Read();
            model.Workspaces.TryGetValue(workspaceKey, out var current);
            result = change(WorkspaceLayoutOps.IsValid(current) ? current : null);
            if (result is null)
            {
                model.Workspaces.Remove(workspaceKey);
            }
            else
            {
                model.Workspaces[workspaceKey] = result;
            }

            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(model, JsonOptions));
        });
        return result;
    }

    private FileModel Read()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath), JsonOptions);
                if (model is not null)
                {
                    model.Workspaces = new Dictionary<string, LayoutNode>(model.Workspaces ?? [], StringComparer.OrdinalIgnoreCase);
                    return model;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken file is treated as empty; the next Update writes a clean one.
        }

        return new FileModel();
    }

    private void WithLock(Action action)
    {
        var taken = false;
        try
        {
            try
            {
                taken = _mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                taken = true;
            }

            action();
        }
        finally
        {
            if (taken)
            {
                _mutex.ReleaseMutex();
            }
        }
    }
}
