using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class TicketGraphAndApprovalTests
{
    [Fact]
    public void BuildTicketGraph_ContainsAllNodeKinds_VaryingDurations_AndAccurateConnectionCounts()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var snapshot = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id);

        Assert.NotNull(snapshot);
        Assert.True(snapshot.IsApprovalPending);
        Assert.Contains(snapshot.Nodes, n => n.Kind == GraphNodeKind.TicketHub);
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
    public async Task GraphBridgeMessages_ApproveTicket_SelectWorktree_AndOpenTerminals_WorkEndToEnd()
    {
        var gitService = new GitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var sessionFactory = new FakePowerShellSessionFactory();
        var dispatcher = new ImmediateUiDispatcher();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), new FakeLocalApiInfo());
        var inspector = new RightInspectorViewModel(state, gitService, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(state, new FakeLocalApiInfo(), dispatcher, sidebar, workspace, inspector);

        await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);
        var graphTab = Assert.IsType<TicketGraphTabViewModel>(shell.Workspace.ActiveTab);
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

        // Approve ticket from graph banner -> clears approval & transitions status
        graphTab.HandleWebMessage("{\"type\":\"approveTicket\"}");
        Assert.False(graphTab.Snapshot.IsApprovalPending);
        Assert.Equal(WorkStatus.InProgress, graphTab.Snapshot.TicketStatus);
        Assert.False(state.GetTicket(SampleWorkspaceSeed.Ticket1Id)!.IsApprovalPending);

        // Open Agent Terminal & PowerShell directly from graph HUD buttons
        graphTab.HandleWebMessage("{\"type\":\"openAgentTerminal\",\"botId\":\"bot-ui\"}");
        var agentTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(agentTab.IsAgentTerminal);
        Assert.Equal("UI봇", agentTab.BotName);

        graphTab.HandleWebMessage("{\"type\":\"openPowerShell\",\"path\":\"C:\\\\demo\",\"label\":\"wt-payment-ui\"}");
        var psTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(psTab.IsAgentTerminal);
    }

    [Fact]
    public async Task GraphBridge_OpenAgentTerminal_WithWorktreeId_OpensIndependentWorktreeTab_AndAutoJoinsBot()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-graph-wt-{Guid.NewGuid():N}");
        var wtDir = Path.Combine(tempRoot, "wt-real");
        Directory.CreateDirectory(wtDir);

        try
        {
            var gitService = new FakeGitService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(tempRoot));
            var freeWorktree = state.AddWorktree(new WorktreeCreateRequest(
                ProjectId: "proj-checkout",
                Name: "wt-graph-multi",
                BranchName: "feat/graph-multi",
                TicketId: SampleWorkspaceSeed.Ticket1Id,
                Path: wtDir));

            var sessionFactory = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: gitService);
            var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), new FakeLocalApiInfo());
            var inspector = new RightInspectorViewModel(state, gitService, new FileSystemService(), new DiffService());
            var shell = new MainShellViewModel(state, new FakeLocalApiInfo(), dispatcher, sidebar, workspace, inspector);

            await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);
            var graphTab = Assert.IsType<TicketGraphTabViewModel>(shell.Workspace.ActiveTab);

            // 1. Open agent terminal WITHOUT worktreeId -> standard bot tab
            graphTab.HandleWebMessage("{\"type\":\"openAgentTerminal\",\"botId\":\"bot-ui\"}");
            var globalTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal("agent-term:bot-ui", globalTab.TabKey);
            Assert.Null(globalTab.WorktreeId);

            // 2. Open agent terminal WITH worktreeId -> independent worktree tab + env + auto-join
            graphTab.HandleWebMessage($"{{\"type\":\"openAgentTerminal\",\"botId\":\"bot-ui\",\"worktreeId\":\"{freeWorktree.Id}\"}}");
            var wtTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal($"agent-term:bot-ui@{freeWorktree.Id}", wtTab.TabKey);
            Assert.Equal(freeWorktree.Id, wtTab.WorktreeId);
            Assert.Equal(wtDir, wtTab.WorkingDirectory);

            var wtSession = sessionFactory.CreatedSessions.Last();
            Assert.Equal(freeWorktree.Id, wtSession.Options.EnvironmentVariables["AGENTIDE_WORKTREE_ID"]);
            Assert.Equal("wt-graph-multi", wtSession.Options.EnvironmentVariables["AGENTIDE_WORKTREE_NAME"]);
            Assert.Equal(wtDir, wtSession.Options.EnvironmentVariables["AGENTIDE_WORKTREE_PATH"]);
            Assert.Equal("feat/graph-multi", wtSession.Options.EnvironmentVariables["AGENTIDE_WORKTREE_BRANCH"]);

            var updatedWorktree = state.GetWorktree(freeWorktree.Id)!;
            Assert.Contains("bot-ui", updatedWorktree.EffectiveParticipantBotIds);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
