using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

[Collection("ChatStore")]
public sealed class AgentOpenModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-open-mode-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStoreSwap _storeSwap;

    public AgentOpenModeTests()
    {
        Directory.CreateDirectory(_root);
        _storeSwap = new ClaudeChatStoreSwap(Path.Combine(_root, "chats"));
    }

    public void Dispose()
    {
        _storeSwap.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Fact]
    public void Empty_workspace_label_follows_chat_or_terminal_mode()
    {
        var (shell, _, _) = CreateShell();

        Assert.Equal("터미널 열기", shell.EmptyWorkspaceActionLabel);

        shell.SetAgentOpenMode("chat");

        Assert.Equal("시작하기", shell.EmptyWorkspaceActionLabel);
        Assert.True(shell.IsChatOpenMode);
    }

    [Fact]
    public async Task Chat_mode_project_click_opens_a_claude_chat_card()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.IsCliInstalled = name => name is "claude" or "grok";
        shell.PickWorkspaceAgent = _ => "claude";
        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);

        await WaitUntilAsync(() => shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel });

        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        Assert.IsType<AgentChatTabViewModel>(card.Document);
        Assert.True(card.IsChatDocument);
    }

    [Fact]
    public async Task Chat_mode_keeps_an_already_open_folder_terminal()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-term")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.ActiveTab is TerminalTabViewModel);
        var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);

        shell.Workspace.CloseTab(terminal);
        shell.SetAgentOpenMode("chat");
        shell.IsCliInstalled = _ => true;
        shell.PickWorkspaceAgent = _ => "claude";

        // Re-open a terminal first, then click again in Chat mode: the live terminal stays.
        shell.SetAgentOpenMode("terminal");
        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.FindTerminalForDirectory(projectDir) is not null);

        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.ActiveTab is TerminalTabViewModel);

        Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Null(shell.Workspace.FindAgentChatForDirectory(projectDir));
    }

    [Fact]
    public async Task Chat_mode_starts_a_non_claude_agent_in_a_terminal()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-grok")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.IsCliInstalled = name => name is "claude" or "grok";
        shell.PickWorkspaceAgent = _ => "grok";
        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);

        await WaitUntilAsync(() => shell.Workspace.ActiveTab is TerminalTabViewModel);

        var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal("grok", terminal.AgentLaunchCommand);
    }

    [Fact]
    public async Task Chat_split_in_chat_mode_opens_another_claude_pane()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-split")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.IsCliInstalled = name => name is "claude" or "grok";
        shell.PickWorkspaceAgent = _ => "claude";
        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel });

        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var first = Assert.IsType<AgentChatTabViewModel>(card.Document);
        first.SetPermissionMode("plan");

        shell.ExecutePrefixCommand("splitHorizontal");

        Assert.True(card.HasSplitPane);
        var split = Assert.IsType<AgentChatTabViewModel>(card.SplitPaneDocument!.Document);
        Assert.NotEqual(first.TabKey, split.TabKey);
        Assert.False(string.IsNullOrWhiteSpace(split.ConversationId));
        Assert.Null(split.PermissionMode);
        Assert.Equal("plan", first.PermissionMode);
        Assert.Equal(WorkspaceSplitOrientation.Horizontal, card.SplitPaneOrientation);
    }

    [Fact]
    public async Task Chat_split_of_a_non_claude_agent_opens_a_terminal_card_beside_chat()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-split-grok")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.IsCliInstalled = name => name is "claude" or "grok";
        shell.PickWorkspaceAgent = _ => "claude";
        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel });

        shell.PickWorkspaceAgent = _ => "grok";
        shell.ExecutePrefixCommand("splitVertical");

        var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal("grok", terminal.AgentLaunchCommand);
        Assert.NotNull(shell.Workspace.FindAgentChatForDirectory(projectDir));
        Assert.Equal(2, shell.Workspace.Tabs.Count);
    }

    [Fact]
    public async Task Chat_split_in_terminal_mode_starts_the_chosen_agent_in_a_terminal()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-split-term")).FullName;
        var project = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.IsCliInstalled = name => name is "claude" or "grok";
        shell.PickWorkspaceAgent = _ => "claude";
        shell.SetAgentOpenMode("chat");
        shell.Sidebar.SelectProjectCommand.Execute(project);
        await WaitUntilAsync(() => shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel { Document: AgentChatTabViewModel });

        shell.SetAgentOpenMode("terminal");
        shell.ExecutePrefixCommand("splitHorizontal");

        var terminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal("claude", terminal.AgentLaunchCommand);
        Assert.NotNull(shell.Workspace.FindAgentChatForDirectory(projectDir));
    }

    [Fact]
    public void Agent_open_mode_is_written_into_persisted_ui_state()
    {
        var storePath = Path.Combine(_root, "state.json");
        var (shell, state, _) = CreateShell(storePath);
        shell.SetAgentOpenMode("chat");

        var reloaded = new WorkspaceStateService(
            new FakeGitService(),
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots-reload")),
            new JsonAppStateStore(storePath));

        Assert.Equal("chat", reloaded.InitialUiState?.AgentOpenMode);
        _ = state;
    }

    private (MainShellViewModel Shell, WorkspaceStateService State, FakePowerShellSessionFactory Sessions) CreateShell(string? storePath = null)
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var state = new WorkspaceStateService(
            git,
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots")),
            storePath is null ? null : new JsonAppStateStore(storePath));
        var sessions = new FakePowerShellSessionFactory();
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git),
            new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        return (shell, state, sessions);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }

    private sealed class ClaudeChatStoreSwap : IDisposable
    {
        private readonly Pylon.Core.Chat.ClaudeChatStore _previous;

        public ClaudeChatStoreSwap(string root)
        {
            _previous = Pylon.Core.Chat.ClaudeChatStore.Default;
            Pylon.Core.Chat.ClaudeChatStore.Default = new Pylon.Core.Chat.ClaudeChatStore(root);
        }

        public void Dispose() => Pylon.Core.Chat.ClaudeChatStore.Default = _previous;
    }
}
