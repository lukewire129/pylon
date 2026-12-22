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

    // ---- The layout shared with the TUI (~/.pylon/layouts.json) ----

    private sealed class SharedLayoutFixture : IDisposable
    {
        public SharedLayoutFixture()
        {
            Store = new WorkspaceLayoutStore(Path.Combine(Path.GetTempPath(), $"pylon-layouts-{Guid.NewGuid():N}.json"));
            Sync = new SharedTerminalLayoutSync(
                Store,
                new ImmediateUiDispatcher(),
                Tabs,
                key =>
                {
                    var splitIdx = key.IndexOf(":split", StringComparison.OrdinalIgnoreCase);
                    var baseKey = splitIdx > 0 ? key[..splitIdx] : key;
                    return baseKey.StartsWith("wt-resume:", StringComparison.OrdinalIgnoreCase)
                        ? "wt:" + baseKey["wt-resume:".Length..]
                        : null;
                },
                watchFile: false);
        }

        public WorkspaceLayoutStore Store { get; }
        public SharedTerminalLayoutSync Sync { get; }
        public System.Collections.ObjectModel.ObservableCollection<WorkspaceTabViewModel> Tabs { get; } = [];
        public FakePowerShellSessionFactory Sessions { get; } = new();

        public TerminalTabViewModel Open(string key)
        {
            var tab = NewTab(Sessions, key);
            tab.PromoteChildToRootRequested += (oldRoot, nextRoot) =>
            {
                if (oldRoot is WorkspaceTabViewModel oldTab)
                {
                    var idx = Tabs.IndexOf(oldTab);
                    if (idx >= 0) Tabs[idx] = nextRoot;
                }
            };
            Tabs.Add(tab);
            return tab;
        }

        public void Dispose()
        {
            Sync.Dispose();
            foreach (var tab in Tabs.OfType<TerminalTabViewModel>()) tab.OnClosed();
            File.Delete(Store.FilePath);
        }
    }

    [Fact]
    public void SplittingAWorkspaceTerminal_WritesItsLayoutWhereTheTuiReadsIt()
    {
        using var f = new SharedLayoutFixture();
        var tab = f.Open("wt-resume:w1");
        tab.SplitHorizontal();
        tab.SplitPaneTerminal!.SplitVertical();

        var saved = f.Store.Load("wt:w1");
        Assert.NotNull(saved);
        Assert.Equal(WorkspaceLayoutOps.Signature(tab.CaptureLayout()), WorkspaceLayoutOps.Signature(saved));
        Assert.Equal(["wt-resume:w1", "wt-resume:w1:split", "wt-resume:w1:split2"], saved!.Slots().Select(s => s.SessionKey));

        // A terminal that is not a workspace's own tab is not shared.
        var other = f.Open("pwsh:c:\\elsewhere");
        other.SplitHorizontal();
        Assert.Null(f.Store.Load("pwsh:c:\\elsewhere"));
    }

    [Fact]
    public void OpeningAWorkspaceTerminal_ShowsTheCardsTheTuiLaidOut()
    {
        using var f = new SharedLayoutFixture();
        f.Store.Update("wt:w1", _ => LayoutNode.Join(LayoutNode.Row,
            LayoutNode.Slot("wt-resume:w1"),
            LayoutNode.Join(LayoutNode.Column,
                LayoutNode.Slot("wt-resume:w1:split:1"),
                LayoutNode.Slot("card:abc", launchCommand: "claude"))));

        var tab = f.Open("wt-resume:w1");

        Assert.Equal(["wt-resume:w1", "wt-resume:w1:split:1", "card:abc"], tab.AllPanes.Select(p => p.TabKey));
        Assert.Equal(WorkspaceSplitOrientation.Vertical, tab.AllPanes[1].SplitPaneOrientation);
        Assert.Equal("claude", f.Sessions.CreatedSessions.Single(s => s.Options.SessionKey == "card:abc").Options.StartupCommand);
    }

    [Fact]
    public void ACardClosedInTheTui_LeavesTheTab_WithoutEndingItsShell_AndOtherPanesStay()
    {
        using var f = new SharedLayoutFixture();
        var tab = f.Open("wt-resume:w1");
        tab.SplitHorizontal();
        var a = tab.SplitPaneTerminal!;
        a.SplitVertical();
        var b = a.SplitPaneTerminal!;
        var aSession = f.Sessions.CreatedSessions.Single(s => s.Options.SessionKey == a.TabKey);
        var bSession = f.Sessions.CreatedSessions.Single(s => s.Options.SessionKey == b.TabKey);
        var created = f.Sessions.CreatedSessions.Count;

        // The TUI closed card a and moved b below the tab's own pane.
        f.Store.Update("wt:w1", _ => LayoutNode.Join(LayoutNode.Column, LayoutNode.Slot(tab.TabKey), LayoutNode.Slot(b.TabKey)));
        Assert.True(f.Sync.ApplyShared(tab));

        Assert.Equal([tab, b], tab.AllPanes);
        Assert.Equal(WorkspaceSplitOrientation.Vertical, tab.SplitPaneOrientation);
        Assert.True(aSession.IsDetached);
        Assert.False(bSession.IsDisposed);
        Assert.Equal(created, f.Sessions.CreatedSessions.Count);

        // The layout the app wrote back is the same one (no ping-pong).
        Assert.Equal(WorkspaceLayoutOps.Signature(tab.CaptureLayout()), WorkspaceLayoutOps.Signature(f.Store.Load("wt:w1")));
    }

    [Fact]
    public void ASharedLayoutWithoutTheTab_OrWithASessionTwice_IsHandledSafely()
    {
        using var f = new SharedLayoutFixture();
        f.Store.Update("wt:w1", _ => LayoutNode.Join(LayoutNode.Row, LayoutNode.Slot("pwsh:c:\\w1"), LayoutNode.Slot("card:x")));
        var tab = f.Open("wt-resume:w1");
        Assert.Equal([tab], tab.AllPanes);

        // An older TUI wrote the same session into two cards: it shows once.
        f.Store.Update("wt:w1", _ => LayoutNode.Join(LayoutNode.Row,
            LayoutNode.Slot("wt-resume:w1"),
            LayoutNode.Join(LayoutNode.Column, LayoutNode.Slot("wt-resume:w1:split"), LayoutNode.Slot("wt-resume:w1:split"))));
        Assert.True(f.Sync.ApplyShared(tab));
        Assert.Equal(["wt-resume:w1", "wt-resume:w1:split"], tab.AllPanes.Select(p => p.TabKey));
    }

    [Fact]
    public void TheTuiSavingTheSameCards_KeepsTheSplitSizesTheAppSaved()
    {
        var store = new WorkspaceLayoutStore(Path.Combine(Path.GetTempPath(), $"pylon-layouts-{Guid.NewGuid():N}.json"));
        try
        {
            var app = LayoutNode.Join(LayoutNode.Row, LayoutNode.Slot("a"), LayoutNode.Slot("b"));
            app.Ratio = 0.3;
            store.Update("wt:w1", _ => app);

            // What the TUI's SaveLayout does: the same cards keep the saved node.
            var tui = LayoutNode.Join(LayoutNode.Row, LayoutNode.Slot("a", "A"), LayoutNode.Slot("b", "B"));
            store.Update("wt:w1", old => WorkspaceLayoutOps.Signature(old) == WorkspaceLayoutOps.Signature(tui) ? old : tui);
            Assert.Equal(0.3, store.Load("wt:w1")!.Ratio);
        }
        finally
        {
            File.Delete(store.FilePath);
        }
    }

    [Fact]
    public void ClosingRootPaneInTui_PromotesSurvivingChildInGui_AndKeepsSyncing()
    {
        using var f = new SharedLayoutFixture();
        var root = f.Open("wt-resume:w1");
        root.SplitHorizontal();
        var child = root.SplitPaneTerminal!;
        var rootSession = f.Sessions.CreatedSessions.Single(s => s.Options.SessionKey == root.TabKey);
        var childSession = f.Sessions.CreatedSessions.Single(s => s.Options.SessionKey == child.TabKey);

        // TUI closes the original root pane and leaves only the split child in layouts.json.
        f.Store.Update("wt:w1", _ => LayoutNode.Slot(child.TabKey));
        Assert.True(f.Sync.ApplyShared(root));

        var promoted = Assert.Single(f.Tabs.OfType<TerminalTabViewModel>());
        Assert.Same(child, promoted);
        Assert.False(promoted.IsSplitChild);
        Assert.True(rootSession.IsDetached);
        Assert.False(childSession.IsDisposed);

        // Subsequent splits on the promoted pane continue syncing to the same workspace layout key.
        promoted.SplitVertical();
        var saved = f.Store.Load("wt:w1");
        Assert.NotNull(saved);
        Assert.Equal(2, saved!.Slots().Count());
    }

    [Fact]
    public void PaneHeaderText_AndSharedLayoutSync_FormatAndSyncProjectPaneNames()
    {
        using var f = new SharedLayoutFixture();
        var root = f.Open("wt-resume:w1");

        // Single pane with no custom alias shows only the workspace/project name.
        Assert.Equal("Root", root.PaneHeaderText);

        // Splitting turns headers into project/1 and project/2 automatically.
        root.SplitHorizontal();
        var child = root.SplitPaneTerminal!;
        Assert.Equal("Root/1", root.PaneHeaderText);
        Assert.Equal("Root/2", child.PaneHeaderText);

        // Setting a custom alias updates PaneHeaderText and persists to layouts.json.
        child.SetPaneName("review");
        Assert.Equal("Root/review", child.PaneHeaderText);
        var saved = f.Store.Load("wt:w1");
        Assert.NotNull(saved);
        Assert.Equal("review", WorkspaceLayoutOps.FindSlot(saved, child.TabKey)?.PaneName);

        // External rename written to layouts.json (e.g. from TUI) syncs back even when split shape is unchanged.
        f.Store.Update("wt:w1", old =>
        {
            var copy = old!.Clone();
            WorkspaceLayoutOps.FindSlot(copy, root.TabKey)!.PaneName = "api";
            return copy;
        });
        Assert.True(f.Sync.ApplyShared(root));
        Assert.Equal("Root/api", root.PaneHeaderText);
        Assert.Equal("Root/review", child.PaneHeaderText);
    }

    [Fact]
    public void DaemonSessionResolver_ResolvesProjectPaneAddressesAndCustomAliases()
    {
        var t0 = DateTimeOffset.Parse("2026-12-23T00:00:00Z");
        var sessions = new List<DaemonSessionInfo>
        {
            new("pwsh:C:\\repo\\pylon", @"C:\repo\pylon", true, "pwsh", 1, t0, ActiveAgent: "Agy", DisplayName: "pylon"),
            new("pwsh:C:\\repo\\pylon:split", @"C:\repo\pylon", true, "pwsh", 1, t0.AddSeconds(1), ActiveAgent: "Claude", DisplayName: "pylon", PaneName: "review"),
            new("pwsh:C:\\repo\\other", @"C:\repo\other", true, "pwsh", 1, t0.AddSeconds(2), ActiveAgent: "Grok", DisplayName: "other")
        };

        var addresses = DaemonSessionResolver.BuildAddresses(sessions);
        Assert.Equal("pylon/1", addresses["pwsh:C:\\repo\\pylon"]);
        Assert.Equal("pylon/review", addresses["pwsh:C:\\repo\\pylon:split"]);
        Assert.Equal("other", addresses["pwsh:C:\\repo\\other"]);

        // Address by project/pane (slash or colon), unique custom alias, or single-pane project name.
        Assert.Equal("pwsh:C:\\repo\\pylon", DaemonSessionResolver.Resolve(sessions, "pylon/1").Session?.SessionKey);
        Assert.Equal("pwsh:C:\\repo\\pylon:split", DaemonSessionResolver.Resolve(sessions, "pylon/review").Session?.SessionKey);
        Assert.Equal("pwsh:C:\\repo\\pylon:split", DaemonSessionResolver.Resolve(sessions, "pylon:review").Session?.SessionKey);
        Assert.Equal("pwsh:C:\\repo\\pylon:split", DaemonSessionResolver.Resolve(sessions, "review").Session?.SessionKey);
        Assert.Equal("pwsh:C:\\repo\\other", DaemonSessionResolver.Resolve(sessions, "other").Session?.SessionKey);

        // Plain "pylon" stays safely ambiguous when two panes share the project.
        var ambiguous = DaemonSessionResolver.Resolve(sessions, "pylon");
        Assert.True(ambiguous.IsAmbiguous);
        Assert.Equal(2, ambiguous.Candidates.Count);

        // Normalization strips slashes and control chars, blank returns null.
        Assert.Equal("apiv2", DaemonSessionResolver.NormalizePaneName("  api/v2\n "));
        Assert.Null(DaemonSessionResolver.NormalizePaneName("   /\\ "));
    }
}
