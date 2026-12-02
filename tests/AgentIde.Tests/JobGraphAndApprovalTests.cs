using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class JobGraphAndApprovalTests
{
    [Fact]
    public void BuildJobGraph_ContainsAllNodeKinds_VaryingDurations_AndAccurateConnectionCounts()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var snapshot = state.BuildJobGraph(SampleWorkspaceSeed.Job1Id);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsApprovalPending);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.JobHub);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.Bot);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.Project);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.Worktree);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.Subtask);
        Assert.Contains(snapshot.Edges, e => e.Kind == GraphEdgeKind.A2ACommunication && e.IsAnimated);

        var worktrees = snapshot.Nodes.Where(n => n.Kind == GraphNodeKind.Worktree).ToList();
        Assert.True(worktrees.Select(w => w.DurationMinutes).Distinct().Count() >= 3);
        Assert.All(snapshot.Nodes, n => Assert.True(n.ConnectionCount >= 1));
    }

    [Fact]
    public async Task GraphBridgeMessages_ApproveJob_SelectWorktree_AndOpenTerminals_WorkEndToEnd()
    {
        var gitService = new GitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var sessionFactory = new FakePowerShellSessionFactory();
        var dispatcher = new ImmediateUiDispatcher();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), new FakeLocalApiInfo());
        var inspector = new RightInspectorViewModel(state, gitService, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(state, new FakeLocalApiInfo(), dispatcher, sidebar, workspace, inspector);

        await shell.InitializeAsync(SampleWorkspaceSeed.Job1Id);
        var graphTab = Assert.IsType<JobGraphTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(graphTab.Snapshot.IsApprovalPending);

        // Toggle size mode & pause motion via bridge
        graphTab.HandleWebMessage("{\"type\":\"setSizeMode\",\"mode\":\"connections\"}");
        Assert.Equal(GraphSizeMode.Connections, graphTab.SizeMode);

        graphTab.HandleWebMessage("{\"type\":\"setMotionPaused\",\"paused\":true}");
        Assert.True(graphTab.IsMotionPaused);

        // Click worktree node in graph -> switches right inspector target
        graphTab.HandleWebMessage("{\"type\":\"selectWorktree\",\"nodeId\":\"wt:wt-payment-ui\",\"worktreeId\":\"wt-payment-ui\"}");
        await Task.Delay(50);
        Assert.Equal("wt-payment-ui", shell.Inspector.ActiveTargetName);

        // Approve job from graph banner -> clears approval & transitions status
        graphTab.HandleWebMessage("{\"type\":\"approveJob\"}");
        Assert.False(graphTab.Snapshot.IsApprovalPending);
        Assert.Equal(WorkStatus.InProgress, graphTab.Snapshot.JobStatus);
        Assert.False(state.GetJob(SampleWorkspaceSeed.Job1Id)!.IsApprovalPending);

        // Open Agent Terminal & PowerShell directly from graph HUD buttons
        graphTab.HandleWebMessage("{\"type\":\"openAgentTerminal\",\"botId\":\"bot-ui\"}");
        var agentTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(agentTab.IsAgentTerminal);
        Assert.Equal("UI봇", agentTab.BotName);

        graphTab.HandleWebMessage("{\"type\":\"openPowerShell\",\"path\":\"C:\\\\demo\",\"label\":\"wt-payment-ui\"}");
        var psTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(psTab.IsAgentTerminal);
    }
}
