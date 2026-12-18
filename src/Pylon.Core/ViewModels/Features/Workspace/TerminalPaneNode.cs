namespace Pylon.Core.ViewModels.Features.Workspace;

/// <summary>
/// One node of a terminal tab's pane layout: a pane, or a split of two child nodes. The root tab holds the tree
/// (<see cref="TerminalTabViewModel.PaneLayout"/>). Splitting a pane turns its node into a split of that pane and the
/// new one, so it is always the pane the user split that gives up half of its space; closing a pane lets the other
/// side of its split take the space back.
/// </summary>
public sealed class TerminalPaneNode
{
    public const double MinRatio = 0.1;
    public const double MaxRatio = 0.9;

    private double _ratio = 0.5;

    private TerminalPaneNode()
    {
    }

    public TerminalTabViewModel? Pane { get; private set; }
    public WorkspaceSplitOrientation Orientation { get; private set; }
    public TerminalPaneNode? First { get; private set; }
    public TerminalPaneNode? Second { get; private set; }
    public TerminalPaneNode? Parent { get; private set; }
    public bool IsSplit => Pane is null;

    /// <summary>Share of the split's length that goes to <see cref="First"/>.</summary>
    public double Ratio
    {
        get => _ratio;
        set => _ratio = double.IsFinite(value) ? Math.Clamp(value, MinRatio, MaxRatio) : 0.5;
    }

    public static TerminalPaneNode Leaf(TerminalTabViewModel pane) => new() { Pane = pane };

    public static TerminalPaneNode Split(WorkspaceSplitOrientation orientation, TerminalPaneNode first, TerminalPaneNode second, double ratio = 0.5)
    {
        var node = new TerminalPaneNode { Orientation = orientation, First = first, Second = second, Ratio = ratio };
        first.Parent = node;
        second.Parent = node;
        return node;
    }

    /// <summary>The panes in reading order: first side before second side.</summary>
    public IEnumerable<TerminalTabViewModel> Panes()
    {
        if (Pane is not null)
        {
            yield return Pane;
            yield break;
        }

        foreach (var pane in First!.Panes())
        {
            yield return pane;
        }

        foreach (var pane in Second!.Panes())
        {
            yield return pane;
        }
    }

    public IEnumerable<TerminalPaneNode> Splits()
    {
        if (Pane is not null)
        {
            yield break;
        }

        yield return this;
        foreach (var node in First!.Splits())
        {
            yield return node;
        }

        foreach (var node in Second!.Splits())
        {
            yield return node;
        }
    }

    public TerminalPaneNode? Find(TerminalTabViewModel pane)
    {
        if (Pane is not null)
        {
            return ReferenceEquals(Pane, pane) ? this : null;
        }

        return First!.Find(pane) ?? Second!.Find(pane);
    }

    /// <summary>
    /// Puts <paramref name="added"/> beside the pane <paramref name="target"/>: the pane's node becomes a split of the
    /// pane (first) and the added node (second). False when the pane is not in this tree.
    /// </summary>
    public bool InsertBeside(TerminalTabViewModel target, WorkspaceSplitOrientation orientation, TerminalPaneNode added)
    {
        if (Find(target) is not { } node)
        {
            return false;
        }

        var kept = Leaf(target);
        node.Pane = null;
        node.Orientation = orientation;
        node.Ratio = 0.5;
        node.First = kept;
        node.Second = added;
        kept.Parent = node;
        added.Parent = node;
        return true;
    }

    /// <summary>
    /// Takes the pane out; the other side of its split takes the split's place. False when the pane is not in this
    /// tree or is its only pane (a tree is never empty).
    /// </summary>
    public bool Remove(TerminalTabViewModel pane)
    {
        if (Find(pane) is not { Parent: { } parent } node)
        {
            return false;
        }

        var sibling = ReferenceEquals(parent.First, node) ? parent.Second! : parent.First!;
        parent.Pane = sibling.Pane;
        parent.Orientation = sibling.Orientation;
        parent.First = sibling.First;
        parent.Second = sibling.Second;
        parent._ratio = sibling._ratio;
        if (parent.First is not null)
        {
            parent.First.Parent = parent;
        }

        if (parent.Second is not null)
        {
            parent.Second.Parent = parent;
        }

        node.Parent = null;
        return true;
    }

    /// <summary>
    /// The pane next to <paramref name="pane"/> in a direction ("left", "right", "up", "down"): across the closest
    /// split of that direction, the pane on the facing edge of the other side. Null at the tab's edge.
    /// </summary>
    public TerminalTabViewModel? Neighbor(TerminalTabViewModel pane, string direction)
    {
        var axis = direction is "left" or "right" ? WorkspaceSplitOrientation.Horizontal : WorkspaceSplitOrientation.Vertical;
        var towardFirst = direction is "left" or "up";
        var node = Find(pane);
        while (node?.Parent is { } parent)
        {
            var cameFromSecond = ReferenceEquals(parent.Second, node);
            if (parent.Orientation == axis && cameFromSecond == towardFirst)
            {
                var other = towardFirst ? parent.First! : parent.Second!;
                // Enter on the edge that faces the pane we came from.
                while (other.IsSplit)
                {
                    other = other.Orientation == axis
                        ? (towardFirst ? other.Second! : other.First!)
                        : other.First!;
                }

                return other.Pane;
            }

            node = parent;
        }

        return null;
    }
}
