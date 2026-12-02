using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class MainShellScopeAndTabTests
{
    private static (
        MainShellViewModel Shell,
        WorkspaceStateService State,
        FakePowerShellSessionFactory SessionFactory) CreateShell()
    {
        var gitService = new GitService();
        var fileSystem = new FileSystemService();
        var diffService = new DiffService();
        var markdownService = new MarkdownRenderService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var sessionFactory = new FakePowerShellSessionFactory();
        var folderPicker = new FakeFolderPickerService();
        var apiInfo = new FakeLocalApiInfo();
        var dispatcher = new ImmediateUiDispatcher();

        var sidebar = new LeftSidebarViewModel(state, folderPicker);
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, markdownService, apiInfo);
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector);

        return (shell, state, sessionFactory);
    }

    [Fact]
    public async Task AllScope_HidesWorktrees_ShowsAllBotsAndProjects_AndDefaultsToTicketStatus()
    {
        var (shell, state, _) = CreateShell();

        await shell.ApplyScopeAsync(TicketScopeOption.All);

        Assert.True(shell.Sidebar.IsAllScope);
        Assert.Equal(state.GetAllBots().Count, shell.Sidebar.Bots.Count);
        Assert.Equal(state.GetAllProjects().Count, shell.Sidebar.ProjectGroups.Count);
        Assert.All(shell.Sidebar.ProjectGroups, group =>
        {
            Assert.False(group.ShowWorktrees);
            Assert.Empty(group.Worktrees);
        });

        Assert.True(shell.Inspector.IsAllScope);
        Assert.True(shell.Inspector.ShowAllScopeTicketStatus);
        Assert.Equal(state.GetTickets().Count, shell.Inspector.Tickets.Count);
    }

    [Fact]
    public async Task TicketScope_FiltersParticipants_ShowsMultipleWorktreesUnderSameProject_AndOpensTicketGraph()
    {
        var (shell, _, _) = CreateShell();

        await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);

        Assert.False(shell.Sidebar.IsAllScope);
        Assert.Equal(3, shell.Sidebar.Bots.Count);

        var checkoutGroup = shell.Sidebar.ProjectGroups.First(g => g.Project.Id == "proj-checkout");
        Assert.True(checkoutGroup.ShowWorktrees);
        Assert.True(checkoutGroup.Worktrees.Count >= 2);

        var activeGraph = Assert.IsType<TicketGraphTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal(SampleWorkspaceSeed.Ticket1Id, activeGraph.TicketId);

        Assert.False(shell.Inspector.IsAllScope);
        Assert.True(shell.Inspector.ShowFilesAndGit);
        Assert.NotEmpty(shell.Inspector.ChangedFiles);
        Assert.NotEmpty(shell.Inspector.FileTree);
    }

    [Fact]
    public async Task ClickingTicketInAllScopeInspector_SwitchesGlobalTicketScope()
    {
        var (shell, state, _) = CreateShell();
        await shell.ApplyScopeAsync(TicketScopeOption.All);

        var ticket2 = state.GetTicket(SampleWorkspaceSeed.Ticket2Id)!;
        shell.Inspector.SwitchToTicketCommand.Execute(ticket2);
        await Task.Delay(50);

        Assert.Equal(SampleWorkspaceSeed.Ticket2Id, shell.SelectedScope?.TicketId);
        var activeGraph = Assert.IsType<TicketGraphTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal(SampleWorkspaceSeed.Ticket2Id, activeGraph.TicketId);
    }

    [Fact]
    public async Task WorkspaceTabs_CreateReuseFocusAndClose_AcrossAllFiveTabKinds()
    {
        var (shell, state, sessionFactory) = CreateShell();
        await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);

        // 1. TicketGraph tab already open
        Assert.Single(shell.Workspace.Tabs);

        // 2. Agent Terminal tab (bot click) + reuse on second click + env context injection
        var bot = state.GetBot("bot-arch")!;
        shell.Sidebar.SelectBotCommand.Execute(bot);
        var agentTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(agentTab.IsAgentTerminal);
        Assert.Equal("claude", agentTab.AgentBadge);

        var agentSession = sessionFactory.CreatedSessions.Last();
        Assert.Equal("http://127.0.0.1:54321", agentSession.Options.EnvironmentVariables["AGENTIDE_API"]);
        Assert.Equal("bot-arch", agentSession.Options.EnvironmentVariables["AGENTIDE_BOT"]);
        Assert.Contains("CheckoutPlatform=", agentSession.Options.EnvironmentVariables["AGENTIDE_PROJECTS"]);

        shell.Sidebar.SelectBotCommand.Execute(bot);
        Assert.Equal(2, shell.Workspace.Tabs.Count);

        // 3. Pure PowerShell Terminal tab (worktree click)
        var wt = state.GetWorktree("wt-payment-core")!;
        shell.Sidebar.SelectWorktreeCommand.Execute(wt);
        await Task.Delay(50);
        var psTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(psTab.IsAgentTerminal);
        Assert.Equal(3, shell.Workspace.Tabs.Count);

        // 4. Markdown tab (.md file click)
        var mdNode = FindFirstFile(shell.Inspector.FileTree, ".md");
        Assert.NotNull(mdNode);
        await shell.Inspector.OpenFileNodeAsync(mdNode);
        var mdTab = Assert.IsType<MarkdownViewerTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Contains("<h1", mdTab.RenderedHtml);
        Assert.Equal(4, shell.Workspace.Tabs.Count);

        // 5. Code Viewer tab (.cs file click)
        var csNode = FindFirstFile(shell.Inspector.FileTree, ".cs");
        Assert.NotNull(csNode);
        await shell.Inspector.OpenFileNodeAsync(csNode);
        var codeTab = Assert.IsType<CodeViewerTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Contains("CheckoutPlatform.Payments", codeTab.Content);
        Assert.Equal(5, shell.Workspace.Tabs.Count);

        // 6. Git Diff tab (changed file click) + Unified/Side-by-Side toggle
        var firstChange = shell.Inspector.ChangedFiles.First();
        await shell.Inspector.OpenChangedFileAsync(firstChange);
        var diffTab = Assert.IsType<GitDiffTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(diffTab.IsUnified);
        diffTab.SetSideBySideModeCommand.Execute(null);
        Assert.True(diffTab.IsSideBySide);
        Assert.Equal(6, shell.Workspace.Tabs.Count);

        // Closing terminal tab disposes underlying session
        shell.Workspace.CloseTab(agentTab);
        Assert.True(agentSession.IsDisposed);
        Assert.Equal(5, shell.Workspace.Tabs.Count);
    }

    private static FileTreeNode? FindFirstFile(IEnumerable<FileTreeNode> nodes, string extension)
    {
        foreach (var node in nodes)
        {
            if (!node.IsDirectory && string.Equals(node.Extension, extension, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            if (node.Children.Count > 0)
            {
                var found = FindFirstFile(node.Children, extension);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }
}
