using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

public sealed class WorkspaceLayoutTests
{
    private static LayoutNode S(string key) => LayoutNode.Slot(key);

    private static string Shape(LayoutNode? n) => n is null ? "-"
        : n.IsSplit ? $"{(n.Split == LayoutNode.Row ? "R" : "C")}({Shape(n.First)},{Shape(n.Second)})"
        : n.SessionKey ?? "_";

    [Fact]
    public void RightThenDown_FromTheSameOrigin_SplitsTheOriginOnly()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "A", TileDropZone.Right, S("B"));
        root = WorkspaceLayoutOps.InsertBeside(root, "A", TileDropZone.Bottom, S("C"));

        // A | B, then C under A: the right column stays whole.
        Assert.Equal("R(C(A,C),B)", Shape(root));
    }

    [Fact]
    public void Down_FromTheRightCard_SplitsThatCard()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "A", TileDropZone.Right, S("B"));
        root = WorkspaceLayoutOps.InsertBeside(root, "B", TileDropZone.Bottom, S("C"));

        Assert.Equal("R(A,C(B,C))", Shape(root));
    }

    [Fact]
    public void Left_And_Up_PutTheNewSlotFirst()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "A", TileDropZone.Left, S("B"));
        Assert.Equal("R(B,A)", Shape(root));
        root = WorkspaceLayoutOps.InsertBeside(root, "A", TileDropZone.Top, S("C"));
        Assert.Equal("R(B,C(C,A))", Shape(root));
    }

    [Fact]
    public void InsertBeside_UnknownOrigin_GoesBesideTheWholeLayout()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "zzz", TileDropZone.Right, S("B"));
        Assert.Equal("R(A,B)", Shape(root));
    }

    [Fact]
    public void InsertBeside_DoesNotChangeItsInput()
    {
        var before = S("A");
        WorkspaceLayoutOps.InsertBeside(before, "A", TileDropZone.Right, S("B"));
        Assert.False(before.IsSplit);
    }

    [Fact]
    public void FindNeighbor_FollowsTheTree()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "A", TileDropZone.Right, S("B"));
        root = WorkspaceLayoutOps.InsertBeside(root, "A", TileDropZone.Bottom, S("C"));

        Assert.Equal("B", WorkspaceLayoutOps.FindNeighbor(root, "A", TileDropZone.Right)?.SessionKey);
        Assert.Equal("B", WorkspaceLayoutOps.FindNeighbor(root, "C", TileDropZone.Right)?.SessionKey);
        Assert.Equal("C", WorkspaceLayoutOps.FindNeighbor(root, "A", TileDropZone.Bottom)?.SessionKey);
        Assert.Equal("A", WorkspaceLayoutOps.FindNeighbor(root, "B", TileDropZone.Left)?.SessionKey);
        Assert.Null(WorkspaceLayoutOps.FindNeighbor(root, "B", TileDropZone.Bottom));
        Assert.Null(WorkspaceLayoutOps.FindNeighbor(root, "A", TileDropZone.Top));
    }

    [Fact]
    public void Remove_GivesTheSpaceToTheSibling_AndEmptiesOnTheLastSlot()
    {
        var root = WorkspaceLayoutOps.InsertBeside(S("A"), "A", TileDropZone.Right, S("B"));
        root = WorkspaceLayoutOps.InsertBeside(root, "A", TileDropZone.Bottom, S("C"));

        Assert.Equal("R(A,B)", Shape(WorkspaceLayoutOps.Remove(root, "C")));
        Assert.Equal("C(A,C)", Shape(WorkspaceLayoutOps.Remove(root, "B")));
        Assert.Null(WorkspaceLayoutOps.Remove(S("A"), "A"));
        Assert.Equal("A", Shape(WorkspaceLayoutOps.Remove(S("A"), "nope")));
    }

    [Fact]
    public void Store_RoundTrips_AndKeepsWorkspacesApart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pylon-layouts-{Guid.NewGuid():N}.json");
        try
        {
            var store = new WorkspaceLayoutStore(path);
            Assert.Null(store.Load("proj:1"));

            store.Update("proj:1", _ => S("A"));
            store.Update("proj:1", cur => WorkspaceLayoutOps.InsertBeside(cur, "A", TileDropZone.Right,
                LayoutNode.Slot("B", title: "side", launchCommand: "claude")));
            store.Update("proj:1", cur => WorkspaceLayoutOps.InsertBeside(cur, "A", TileDropZone.Bottom, S("C")));
            store.Update("proj:2", _ => S("X"));

            // A second store object (= another process) sees the same thing.
            var other = new WorkspaceLayoutStore(path);
            var loaded = other.Load("proj:1");
            Assert.NotNull(loaded);
            Assert.Equal(3, loaded!.Slots().Count());
            Assert.Equal("claude", WorkspaceLayoutOps.FindSlot(loaded, "B")?.LaunchCommand);
            Assert.Equal("X", other.Load("proj:2")?.SessionKey);

            store.Update("proj:2", _ => null);
            Assert.Null(other.Load("proj:2"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Store_TreatsABrokenFileAsEmpty()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pylon-layouts-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var store = new WorkspaceLayoutStore(path);
            Assert.Null(store.Load("proj:1"));
            store.Update("proj:1", _ => S("A"));
            Assert.Equal("A", store.Load("proj:1")?.SessionKey);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
