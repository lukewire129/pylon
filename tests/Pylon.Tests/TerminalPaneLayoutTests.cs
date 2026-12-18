using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

public sealed class TerminalPaneLayoutTests
{
    private static TerminalTabViewModel NewTab(FakePowerShellSessionFactory sessions, string key = "pwsh:root") =>
        new(key, "Root", Environment.CurrentDirectory, sessions, new ImmediateUiDispatcher(), new Dictionary<string, string>());

    [Fact]
    public void SplittingAPaneInTheMiddle_DividesThatPane_AndEachPaneGetsItsOwnKey()
    {
        var sessions = new FakePowerShellSessionFactory();
        var root = NewTab(sessions);

        root.SplitHorizontal();                 // root | a
        var a = root.SplitPaneTerminal!;
        a.SplitHorizontal();                    // root | (a | b)
        var b = a.SplitPaneTerminal!;

        root.SetFocusedPane(a);
        a.SplitVertical();                      // root | ((a / c) | b)
        var c = a.SplitPaneTerminal!;

        Assert.Equal([root, a, c, b], root.AllPanes);
        Assert.Same(c, root.FocusedPane);
        Assert.Same(c, a.FindNeighborPane("down"));
        Assert.Same(b, c.FindNeighborPane("right"));
        Assert.Same(root, c.FindNeighborPane("left"));
        Assert.Equal(
            ["pwsh:root", "pwsh:root:split", "pwsh:root:split3", "pwsh:root:split2"],
            root.AllPanes.Select(p => p.TabKey));
        Assert.Equal(4, sessions.CreatedSessions.Count);
        Assert.All(root.AllPanes, p => Assert.Same(root, p.RootTab));
        root.OnClosed();
    }

    [Fact]
    public void ClosingThePaneThatIsTheTab_HandsTheTabAndTheRestOfTheLayoutToTheNextPane()
    {
        var sessions = new FakePowerShellSessionFactory();
        var root = NewTab(sessions);
        root.SplitHorizontal();
        var a = root.SplitPaneTerminal!;
        a.SplitVertical();
        var b = a.SplitPaneTerminal!;

        TerminalTabViewModel? promoted = null;
        root.PromoteChildToRootRequested += (_, next) => promoted = next;
        root.CloseCurrentPane();

        Assert.Same(a, promoted);
        Assert.False(a.IsSplitChild);
        Assert.Equal([a, b], a.AllPanes);
        Assert.Same(a, b.RootTab);
        Assert.Same(b, a.SplitPaneTerminal);
        Assert.True(sessions.CreatedSessions[0].IsDisposed);
        Assert.False(sessions.CreatedSessions[1].IsDisposed);
        a.OnClosed();
        Assert.True(sessions.CreatedSessions[2].IsDisposed);
    }

    [Fact]
    public void SavedLayout_ComesBackWithEveryPaneOnItsOwnKeyAndSize()
    {
        var sessions = new FakePowerShellSessionFactory();
        var root = NewTab(sessions);
        root.SplitHorizontal();
        var a = root.SplitPaneTerminal!;
        root.SplitVertical();
        root.PaneLayout.Ratio = 0.7;

        // Through state.json and back.
        var entry = new PersistedTabEntry(root.TabKey, PersistedTabKind.PowerShellTerminal, root.Title, TerminalLayout: root.CaptureLayout());
        var json = JsonSerializer.Serialize(entry);
        var saved = JsonSerializer.Deserialize<PersistedTabEntry>(json)!.TerminalLayout!;
        root.OnClosed();

        var restoredSessions = new FakePowerShellSessionFactory();
        var restored = NewTab(restoredSessions);
        var launches = new List<string>();
        Assert.True(restored.RestoreLayout(saved, dir => { launches.Add(dir); return (null, null); }));

        Assert.Equal(["pwsh:root", "pwsh:root:split2", "pwsh:root:split"], restored.AllPanes.Select(p => p.TabKey));
        Assert.Equal(0.7, restored.PaneLayout.Ratio, 3);
        Assert.Equal(WorkspaceSplitOrientation.Horizontal, restored.PaneLayout.Orientation);
        Assert.Equal(WorkspaceSplitOrientation.Vertical, restored.SplitPaneOrientation);
        Assert.Equal(2, launches.Count);
        Assert.Equal(
            ["pwsh:root", "pwsh:root:split2", "pwsh:root:split"],
            restoredSessions.CreatedSessions.Select(s => s.Options.SessionKey));
        restored.OnClosed();
    }

    [Fact]
    public void SavedLayout_IsRefusedWhenItDoesNotHoldTheTab()
    {
        var sessions = new FakePowerShellSessionFactory();
        var tab = NewTab(sessions);
        var foreign = LayoutNode.Join(LayoutNode.Row, LayoutNode.Slot("pwsh:other"), LayoutNode.Slot("pwsh:other:split"));
        var twice = LayoutNode.Join(LayoutNode.Row, LayoutNode.Slot("pwsh:root"), LayoutNode.Slot("pwsh:root"));

        Assert.False(tab.RestoreLayout(foreign));
        Assert.False(tab.RestoreLayout(twice));
        Assert.Equal([tab], tab.AllPanes);

        // A tab restored under another key maps the saved root slot to itself.
        Assert.True(tab.RestoreLayout(foreign, savedRootKey: "pwsh:other"));
        Assert.Equal(["pwsh:root", "pwsh:other:split"], tab.AllPanes.Select(p => p.TabKey));
        tab.OnClosed();
    }

    [Fact]
    public void PoppedOutPane_GoesBackBesideThePaneItLeft()
    {
        var sessions = new FakePowerShellSessionFactory();
        var root = NewTab(sessions);
        root.SplitHorizontal();
        var a = root.SplitPaneTerminal!;
        a.SplitVertical();
        var b = a.SplitPaneTerminal!;

        var (parent, _, orientation, wasRoot) = b.DetachSelfForPopout();
        Assert.Same(a, parent);
        Assert.Equal(WorkspaceSplitOrientation.Vertical, orientation);
        Assert.False(wasRoot);
        Assert.Equal([root, a], root.AllPanes);
        Assert.False(b.IsSplitChild);

        b.ReattachToParentPane(parent!, orientation);
        Assert.Equal([root, a, b], root.AllPanes);
        Assert.Same(root, b.RootTab);
        Assert.Same(b, a.SplitPaneTerminal);
        root.OnClosed();
    }
}
