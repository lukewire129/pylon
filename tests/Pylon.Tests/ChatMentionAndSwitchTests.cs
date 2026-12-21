using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

[Collection("ChatStore")]
public sealed class ChatMentionAndSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-chat-mention-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ChatMentionAndSwitchTests()
    {
        Directory.CreateDirectory(_root);
        _previousDefault = ClaudeChatStore.Default;
        ClaudeChatStore.Default = new ClaudeChatStore(Path.Combine(_root, "chats"));
    }

    public void Dispose()
    {
        ClaudeChatStore.Default = _previousDefault;
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    private string ScratchRoot => Path.Combine(_root, "scratch");

    [Fact]
    public async Task Scratch_section_is_visible_in_both_terminal_and_chat_modes()
    {
        var (shell, _) = CreateShell();

        Assert.False(shell.IsChatOpenMode);
        Assert.True(shell.Sidebar.IsScratchVisible);

        shell.SetAgentOpenMode(MainShellViewModel.AgentOpenModeChat);
        Assert.True(shell.IsChatOpenMode);
        Assert.True(shell.Sidebar.IsScratchVisible);

        shell.SetAgentOpenMode(MainShellViewModel.AgentOpenModeTerminal);
        Assert.True(shell.Sidebar.IsScratchVisible);

        Assert.DoesNotContain(MainShellViewModel.DefaultAgentOptions, o => o.Key is "codex" or "shell");
        Assert.Contains(MainShellViewModel.DefaultAgentOptions, o => o.Key == "claude");
        Assert.Contains(MainShellViewModel.DefaultAgentOptions, o => o.Key == "agy");
        Assert.Contains(MainShellViewModel.DefaultAgentOptions, o => o.Key == "grok");

        // Creating a new scratch pad still works while in Terminal mode and opens as a Chat card.
        shell.SetDefaultAgent("claude");
        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel);
        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        Assert.IsType<AgentChatTabViewModel>(card.Document);
    }

    [Fact]
    public async Task Legacy_codex_scratch_pad_opens_in_chat_mode_with_supported_fallback()
    {
        var (shell, state) = CreateShell();
        shell.SetAgentOpenMode(MainShellViewModel.AgentOpenModeChat);
        var folder = ScratchFolder.Create(ScratchRoot, agent: "codex");
        ScratchFolder.Pin(folder, "예전봇");
        var project = await ScratchWorkspace.RegisterAsync(state, folder);

        shell.Sidebar.SelectProjectCommand.Execute(project);

        var card = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var chat = Assert.IsType<AgentChatTabViewModel>(card.Document);
        Assert.True(AgentChatAgents.Supports(chat.Agent));
    }

    [Fact]
    public void Switching_agent_on_conversation_writes_handoff_resets_view_and_updates_scratch_bot_json()
    {
        var (shell, _) = CreateShell();
        var scratchDir = ScratchFolder.Create(ScratchRoot, agent: "claude");
        ScratchFolder.Pin(scratchDir, "리뷰봇");

        ClaudeChatStore.Default.Save(scratchDir, new ClaudeChatSnapshot(null, null,
        [
            new JsonObject { ["type"] = "userMessage", ["text"] = "설계 검토해줘" },
            new JsonObject { ["type"] = "assistantText", ["text"] = "3가지 개선점이 있습니다." }
        ]));

        var card = shell.Workspace.OpenOrFocusAgentChat(scratchDir, "리뷰봇 · Claude", "p-scratch", "리뷰봇", agent: AgentType.Claude);
        var chat = Assert.IsType<AgentChatTabViewModel>(card.Document);

        string? handoffPromptSent = null;
        chat.OutgoingMessageHook = text => handoffPromptSent = text;

        var viewEvents = new List<string>();
        chat.AttachView(json => viewEvents.Add(json));
        viewEvents.Clear();

        var result = shell.SwitchChatAgent(chat, "grok");

        Assert.True(result.Ok);
        Assert.Equal(AgentType.Grok, chat.Agent);
        Assert.Equal("grok", chat.AgentKey);
        Assert.Equal("리뷰봇 · Grok", chat.Title);
        Assert.False(string.IsNullOrWhiteSpace(result.HandoffPath));
        Assert.True(File.Exists(result.HandoffPath));
        Assert.Contains("설계 검토해줘", File.ReadAllText(result.HandoffPath!));
        Assert.Contains("[Pylon Chat Handoff]", handoffPromptSent);
        Assert.Contains(result.HandoffPath, handoffPromptSent);
        Assert.Equal("grok", ScratchFolder.ReadInfo(scratchDir)?.Agent);

        Assert.Contains(viewEvents, e => e.Contains("\"type\":\"reset\""));
        Assert.Contains(viewEvents, e => e.Contains("\"type\":\"agentSwitched\"") && e.Contains("\"agent\":\"grok\""));
        Assert.Contains(viewEvents, e => e.Contains("\"type\":\"handoffBanner\"") && e.Contains("Claude") && e.Contains("Grok"));
    }

    [Fact]
    public void Switching_agent_on_empty_chat_does_not_write_handoff_file()
    {
        var (shell, _) = CreateShell();
        var dir = Directory.CreateDirectory(Path.Combine(_root, "empty-switch")).FullName;
        var card = shell.Workspace.OpenOrFocusAgentChat(dir, "empty · Claude", "p1", "empty", agent: AgentType.Claude);
        var chat = Assert.IsType<AgentChatTabViewModel>(card.Document);

        string? sent = null;
        chat.OutgoingMessageHook = text => sent = text;

        var result = shell.SwitchChatAgent(chat, "agy");

        Assert.True(result.Ok);
        Assert.Null(result.HandoffPath);
        Assert.Null(sent);
        Assert.Equal(AgentType.Agy, chat.Agent);
        Assert.Equal("empty · Antigravity", chat.Title);
    }

    [Fact]
    public async Task Mention_catalog_lists_pinned_scratch_installed_agents_and_independent_worktrees_excluding_self()
    {
        var (shell, state) = CreateShell();
        shell.SetAgentOpenMode(MainShellViewModel.AgentOpenModeChat);

        var pinnedDir = ScratchFolder.Create(ScratchRoot, agent: "grok");
        ScratchFolder.Pin(pinnedDir, "리뷰봇");
        await ScratchWorkspace.RegisterAsync(state, pinnedDir);

        var throwawayDir = ScratchFolder.Create(ScratchRoot, agent: "claude");
        await ScratchWorkspace.RegisterAsync(state, throwawayDir);

        var currentDir = Directory.CreateDirectory(Path.Combine(_root, "frontend")).FullName;
        var backendDir = Directory.CreateDirectory(Path.Combine(_root, "backend")).FullName;
        var wtDir = Directory.CreateDirectory(Path.Combine(_root, "backend-wt-auth")).FullName;

        var currentProj = await state.RegisterLocalProjectAsync(currentDir, activeWorkId: null);
        var backendProj = await state.RegisterLocalProjectAsync(backendDir, activeWorkId: null);
        _ = state.AddWorktree(new WorktreeCreateRequest(
            backendProj.Id,
            "auth-wt",
            "feat/auth",
            Path: wtDir,
            CreateGitWorktree: false));

        var sourceCard = shell.Workspace.OpenOrFocusAgentChat(currentDir, "frontend · Claude", currentProj.Id, "frontend", agent: AgentType.Claude);
        var source = Assert.IsType<AgentChatTabViewModel>(sourceCard.Document);

        // Open a Chat only on the worktree (not on backend root) to verify independent worktree tracking.
        _ = shell.Workspace.OpenOrFocusAgentChat(wtDir, "auth-wt · Antigravity", backendProj.Id, "auth-wt", agent: AgentType.Agy);

        var catalog = shell.ListChatMentions(source);

        // 1. Pinned scratch only (throwaway excluded).
        var scratches = catalog.Where(x => x.Kind == ChatMentionKinds.Scratch).ToList();
        Assert.Single(scratches);
        Assert.Equal("리뷰봇", scratches[0].Label);
        Assert.Equal("grok", scratches[0].AgentKey);

        // 2. Installed Chat agents excluding current agent (claude).
        var agents = catalog.Where(x => x.Kind == ChatMentionKinds.Agent).Select(x => x.Id).ToList();
        Assert.DoesNotContain("claude", agents);
        Assert.Contains("agy", agents);
        Assert.Contains("grok", agents);

        // 3. Workspaces: backend root AND backend/auth-wt as independent entries; frontend (self) excluded.
        var workspaces = catalog.Where(x => x.Kind == ChatMentionKinds.Workspace).ToList();
        Assert.DoesNotContain(workspaces, w => WorkspacePath.IsSame(w.Path, currentDir));

        var rootItem = Assert.Single(workspaces, w => WorkspacePath.IsSame(w.Path, backendDir));
        Assert.False(rootItem.IsWorktree);
        Assert.Null(rootItem.OpenChatTabKey);

        var wtItem = Assert.Single(workspaces, w => WorkspacePath.IsSame(w.Path, wtDir));
        Assert.True(wtItem.IsWorktree);
        Assert.Equal("feat/auth", wtItem.BranchName);
        Assert.NotNull(wtItem.OpenChatTabKey);
        Assert.Equal("Antigravity", wtItem.AgentLabel);
    }

    [Fact]
    public async Task Workspace_mention_forwards_to_last_active_agent_in_that_worktree_without_stealing_focus()
    {
        var (shell, state) = CreateShell();
        var currentDir = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var wtDir = Directory.CreateDirectory(Path.Combine(_root, "api-wt")).FullName;
        var apiRootDir = Directory.CreateDirectory(Path.Combine(_root, "api")).FullName;

        var currentProj = await state.RegisterLocalProjectAsync(currentDir, activeWorkId: null);
        var apiProj = await state.RegisterLocalProjectAsync(apiRootDir, activeWorkId: null);
        _ = state.AddWorktree(new WorktreeCreateRequest(
            apiProj.Id,
            "wt-v2",
            "feat/v2",
            Path: wtDir,
            CreateGitWorktree: false));

        var wtCard = shell.Workspace.OpenOrFocusAgentChat(wtDir, "wt-v2 · Claude", apiProj.Id, "wt-v2", agent: AgentType.Claude);
        var firstAgent = Assert.IsType<AgentChatTabViewModel>(wtCard.Document);
        var splitPane = shell.Workspace.OpenAgentChatSplit(wtCard, WorkspaceSplitOrientation.Horizontal, AgentType.Grok, "wt-v2 · Grok");
        var secondAgent = Assert.IsType<AgentChatTabViewModel>(splitPane.Document);

        string? firstReceived = null;
        string? secondReceived = null;
        firstAgent.OutgoingMessageHook = text => firstReceived = text;
        secondAgent.OutgoingMessageHook = text => secondReceived = text;

        // Focus source card so it is active, while secondAgent remains the last active chat inside wtDir.
        var sourceCard = shell.Workspace.OpenOrFocusAgentChat(currentDir, "app · Claude", currentProj.Id, "app", agent: AgentType.Claude);
        var source = Assert.IsType<AgentChatTabViewModel>(sourceCard.Document);
        Assert.Same(sourceCard, shell.Workspace.ActiveTab);

        var wtOption = shell.ListChatMentions(source).Single(x => x.Kind == ChatMentionKinds.Workspace && WorkspacePath.IsSame(x.Path, wtDir));
        var dispatch = shell.SendChatMessageWithMentions(
            source,
            "@api / wt-v2 테스트 돌려줘",
            [new ChatMentionSelection(ChatMentionKinds.Workspace, wtOption.Id, wtOption.Label, wtOption.Path)]);

        Assert.True(dispatch.Ok);
        Assert.Equal("forwarded", dispatch.Kind);
        Assert.Null(firstReceived);
        Assert.NotNull(secondReceived);
        Assert.Contains("테스트 돌려줘", secondReceived);
        Assert.Same(sourceCard, shell.Workspace.ActiveTab);
        Assert.Contains(source.SnapshotLog(), e => e["type"]?.GetValue<string>() == "chatForwarded");
    }

    [Fact]
    public async Task Workspace_mention_with_reference_mode_injects_path_without_forwarding()
    {
        var (shell, state) = CreateShell();
        var currentDir = Directory.CreateDirectory(Path.Combine(_root, "ui")).FullName;
        var apiDir = Directory.CreateDirectory(Path.Combine(_root, "server")).FullName;

        var uiProj = await state.RegisterLocalProjectAsync(currentDir, activeWorkId: null);
        var apiProj = await state.RegisterLocalProjectAsync(apiDir, activeWorkId: null);

        var apiCard = shell.Workspace.OpenOrFocusAgentChat(apiDir, "server · Claude", apiProj.Id, "server");
        var apiChat = Assert.IsType<AgentChatTabViewModel>(apiCard.Document);
        string? apiReceived = null;
        apiChat.OutgoingMessageHook = text => apiReceived = text;

        var sourceCard = shell.Workspace.OpenOrFocusAgentChat(currentDir, "ui · Claude", uiProj.Id, "ui");
        var source = Assert.IsType<AgentChatTabViewModel>(sourceCard.Document);
        string? mainOutgoing = null;
        source.OutgoingMessageHook = text => mainOutgoing = text;

        var apiOpt = shell.ListChatMentions(source).Single(x => x.Kind == ChatMentionKinds.Workspace && WorkspacePath.IsSame(x.Path, apiDir));
        var dispatch = shell.SendChatMessageWithMentions(
            source,
            "@server API 타입 맞춰줘",
            [new ChatMentionSelection(ChatMentionKinds.Workspace, apiOpt.Id, apiOpt.Label, apiOpt.Path, Mode: "reference")]);

        Assert.True(dispatch.Ok);
        Assert.Equal("reference", dispatch.Kind);
        Assert.Null(apiReceived);
        Assert.Contains("[Pylon @작업공간 참조]", mainOutgoing);
        Assert.Contains(WorkspacePath.Normalize(apiDir), mainOutgoing);
        Assert.Equal("@server API 타입 맞춰줘", source.LastUserText());
    }

    [Fact]
    public async Task Inline_guest_call_runs_read_only_persists_events_and_bridges_into_next_main_turn()
    {
        var (shell, state) = CreateShell();
        var scratchDir = ScratchFolder.Create(ScratchRoot, agent: "grok");
        ScratchFolder.Pin(scratchDir, "리뷰봇");
        File.WriteAllText(ScratchFolder.MemoryPath(scratchDir, ScratchFolder.SoulFileName), "날카로운 코드 리뷰어");
        await ScratchWorkspace.RegisterAsync(state, scratchDir);

        var projDir = Directory.CreateDirectory(Path.Combine(_root, "pylon-main")).FullName;
        var refDir = Directory.CreateDirectory(Path.Combine(_root, "shared-lib")).FullName;
        var proj = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
        _ = await state.RegisterLocalProjectAsync(refDir, activeWorkId: null);

        var card = shell.Workspace.OpenOrFocusAgentChat(projDir, "pylon-main · Claude", proj.Id, "pylon-main", agent: AgentType.Claude);
        var chat = Assert.IsType<AgentChatTabViewModel>(card.Document);

        FakeGuestSession? capturedGuest = null;
        chat.SessionFactory = (agent, dir) =>
        {
            capturedGuest = new FakeGuestSession(agent, dir, replyText: "1) null 체크 추가하세요. 2) 예외 처리 보강하세요.");
            return capturedGuest;
        };

        var catalog = shell.ListChatMentions(chat);
        var botOpt = catalog.Single(x => x.Kind == ChatMentionKinds.Scratch && x.Label == "리뷰봇");
        var refOpt = catalog.Single(x => x.Kind == ChatMentionKinds.Workspace && WorkspacePath.IsSame(x.Path, refDir));

        var dispatch = shell.SendChatMessageWithMentions(
            chat,
            "@리뷰봇 @shared-lib 기준으로 이 코드 리뷰해줘",
            [
                new ChatMentionSelection(ChatMentionKinds.Scratch, botOpt.Id, botOpt.Label, botOpt.Path),
                new ChatMentionSelection(ChatMentionKinds.Workspace, refOpt.Id, refOpt.Label, refOpt.Path)
            ]);

        Assert.True(dispatch.Ok);
        Assert.NotNull(capturedGuest);
        Assert.Equal(AgentType.Grok, capturedGuest!.Agent);
        Assert.Equal(WorkspacePath.Normalize(projDir), WorkspacePath.Normalize(capturedGuest.WorkingDirectory));
        Assert.Equal("plan", capturedGuest.PermissionMode);
        Assert.True(capturedGuest.DeniedPermission);
        Assert.Contains("날카로운 코드 리뷰어", capturedGuest.ReceivedPrompt);
        Assert.Contains(WorkspacePath.Normalize(refDir), capturedGuest.ReceivedPrompt);

        var log = chat.SnapshotLog();
        Assert.Contains(log, e => e["type"]?.GetValue<string>() == "guestStart" && e["label"]?.GetValue<string>() == "리뷰봇");
        Assert.Contains(log, e => e["type"]?.GetValue<string>() == "guestDelta" && (e["text"]?.GetValue<string>() ?? "").Contains("null 체크"));
        Assert.Contains(log, e => e["type"]?.GetValue<string>() == "guestEnd");

        // Next message to the main agent bridges the inline guest Q&A automatically.
        string? mainPrompt = null;
        chat.OutgoingMessageHook = text => mainPrompt = text;
        chat.SendUserMessage("방금 리뷰봇이 말한 1번 반영해줘");

        Assert.NotNull(mainPrompt);
        Assert.Contains("[대화 중 @게스트 응답 참고]", mainPrompt);
        Assert.Contains("null 체크 추가하세요", mainPrompt);
        Assert.Contains("방금 리뷰봇이 말한 1번 반영해줘", mainPrompt);
    }

    private (MainShellViewModel Shell, WorkspaceStateService State) CreateShell()
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var state = new WorkspaceStateService(
            git,
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots")),
            new JsonAppStateStore(Path.Combine(_root, "state.json")));
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git),
            new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        shell.SetScratchRoot(ScratchRoot);
        shell.IsCliInstalled = key => key is "claude" or "agy" or "grok";
        return (shell, state);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(predicate());
    }

    private sealed class FakeGuestSession : IAgentChatSession
    {
        private readonly string _replyText;

        public FakeGuestSession(AgentType agent, string workingDirectory, string replyText)
        {
            Agent = agent;
            WorkingDirectory = workingDirectory;
            _replyText = replyText;
        }

        public AgentType Agent { get; }
        public string WorkingDirectory { get; }
        public string? SessionId { get; private set; }
        public string? PermissionMode { get; private set; }
        public string? Model { get; private set; }
        public string? ReceivedPrompt { get; private set; }
        public bool DeniedPermission { get; private set; }

        public event Action<JsonObject>? UiEvent;

        public void Restore(string? sessionId, string? permissionMode, string? model = null)
        {
            SessionId = sessionId;
            PermissionMode = permissionMode;
            Model = model;
        }

        public void SendUserMessage(string text)
        {
            ReceivedPrompt = text;
            // Simulate a write permission request to verify read-only auto-denial.
            UiEvent?.Invoke(new JsonObject { ["type"] = "permission", ["requestId"] = "perm-1", ["tool"] = "Edit" });
            UiEvent?.Invoke(new JsonObject { ["type"] = "textDelta", ["id"] = "b1", ["text"] = _replyText });
            UiEvent?.Invoke(new JsonObject { ["type"] = "turnEnd", ["isError"] = false });
        }

        public void RespondPermission(string requestId, bool allow, bool remember, string? denyMessage = null)
        {
            if (!allow)
            {
                DeniedPermission = true;
            }
        }

        public void Interrupt() { }
        public void SetPermissionMode(string? mode) => PermissionMode = mode;
        public void StartNewConversation() => SessionId = null;
        public void ResumeFrom(string sessionId) => SessionId = sessionId;
        public Task<JsonObject> LoadCatalogAsync() => Task.FromResult(new JsonObject());
        public Task<JsonObject> LoadMcpStatusAsync() => Task.FromResult(new JsonObject());
        public Task ReconnectMcpAsync(string serverName) => Task.CompletedTask;
        public Task SetMcpEnabledAsync(string serverName, bool enabled) => Task.CompletedTask;
        public Task<string?> SetModelAsync(string? model) => Task.FromResult(model);
        public Task<JsonObject> LoadSessionInfoAsync() => Task.FromResult(new JsonObject());
        public void Dispose() { }
    }
}
