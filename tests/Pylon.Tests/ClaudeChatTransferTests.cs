using System.Text.Json.Nodes;
using Pylon.Core.Chat;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

[Collection("ChatStore")]
public sealed class ClaudeChatTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-chat-transfer-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeChatStore _previousDefault;

    public ClaudeChatTransferTests()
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

    [Fact]
    public void Transcript_export_keeps_user_and_assistant_text()
    {
        var markdown = ClaudeChatTranscript.ExportMarkdown(
        [
            new JsonObject { ["type"] = "userMessage", ["text"] = "고쳐줘" },
            new JsonObject { ["type"] = "textDelta", ["text"] = "고쳤" },
            new JsonObject { ["type"] = "textDelta", ["text"] = "습니다" },
            new JsonObject { ["type"] = "toolInput", ["name"] = "Read" }
        ], "proj · Claude", @"C:\work");

        Assert.Contains("## User", markdown);
        Assert.Contains("고쳐줘", markdown);
        Assert.Contains("## Assistant", markdown);
        Assert.Contains("고쳤", markdown);
        Assert.Contains("습니다", markdown);
        Assert.Contains("## Tool", markdown);
        Assert.Contains("Read", markdown);
        Assert.Equal("고쳤습니다", ClaudeChatTranscript.LastAssistantText(
        [
            new JsonObject { ["type"] = "textDelta", ["text"] = "고쳤" },
            new JsonObject { ["type"] = "assistantText", ["text"] = "고쳤습니다" }
        ]));
    }

    [Fact]
    public void Split_chats_can_send_composer_text_to_the_other_pane()
    {
        var (shell, source, target, card) = OpenSplitChats("고쳐줘", "고쳤습니다");
        string? delivered = null;
        target.OutgoingMessageHook = text => delivered = text;

        var peers = shell.ListChatPeers(source);
        Assert.Single(peers);
        Assert.Equal(target.TabKey, peers[0].TabKey);

        var result = shell.SendChatMessage(source, target.TabKey, "이어서 해줘");

        Assert.True(result.Ok);
        Assert.Equal("[Chat에서 보냄]" + Environment.NewLine + "이어서 해줘", delivered);
        Assert.Contains("[Chat에서 보냄]", target.LastUserText());
        Assert.Contains("이어서 해줘", target.LastUserText());
        Assert.Same(target, card.FocusedPane!.Document);
    }

    [Fact]
    public void Empty_composer_sends_the_last_assistant_reply()
    {
        var (shell, source, target, _) = OpenSplitChats("고쳐줘", "고쳤습니다");
        string? delivered = null;
        target.OutgoingMessageHook = text => delivered = text;

        var result = shell.SendChatMessage(source, target.TabKey, "  ");

        Assert.True(result.Ok);
        Assert.Contains("고쳤습니다", delivered);
        Assert.StartsWith("[Chat에서 보냄]", delivered);
    }

    [Fact]
    public void Handoff_writes_a_pointer_file_and_asks_the_other_chat_to_read_it()
    {
        var (shell, source, target, card) = OpenSplitChats("고쳐줘", "고쳤습니다");
        string? delivered = null;
        target.OutgoingMessageHook = text => delivered = text;

        var result = shell.HandoffChat(source, target.TabKey);

        Assert.True(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.HandoffPath));
        Assert.True(File.Exists(result.HandoffPath));
        var body = File.ReadAllText(result.HandoffPath!);
        Assert.Contains("Pylon Chat Handoff", body);
        Assert.Contains("고쳐줘", body);
        Assert.Contains("고쳤습니다", body);
        Assert.Contains("[Pylon Chat Handoff]", delivered);
        Assert.Contains(result.HandoffPath, delivered);
        Assert.Same(target, card.FocusedPane!.Document);
    }

    [Fact]
    public void Send_and_handoff_refuse_the_same_chat_and_a_missing_target()
    {
        var (shell, source, _, _) = OpenSplitChats("고쳐줘", "고쳤습니다");

        var self = shell.SendChatMessage(source, source.TabKey, "안녕");
        var missing = shell.HandoffChat(source, "no-such-chat");
        var blank = shell.SendChatMessage(source, " ", "안녕");

        Assert.False(self.Ok);
        Assert.Equal("같은 Chat으로는 보낼 수 없습니다.", self.Message);
        Assert.False(missing.Ok);
        Assert.Equal("받을 Chat을 찾을 수 없습니다.", missing.Message);
        Assert.False(blank.Ok);
        Assert.Equal("받을 Chat을 고르세요.", blank.Message);
    }

    [Fact]
    public void A_single_open_chat_has_no_peer_to_send_to()
    {
        var dir = Path.Combine(_root, "solo");
        Directory.CreateDirectory(dir);
        var shell = CreateShell();
        var card = shell.Workspace.OpenOrFocusAgentChat(dir, "solo · Claude", "p1", "solo");
        var source = Assert.IsType<AgentChatTabViewModel>(card.Document);

        Assert.Empty(shell.ListChatPeers(source));
        var result = shell.SendChatMessage(source, "other", "안녕");
        Assert.False(result.Ok);
        Assert.Equal("받을 Chat을 찾을 수 없습니다.", result.Message);
    }

    private (MainShellViewModel Shell, AgentChatTabViewModel Source, AgentChatTabViewModel Target, DocumentWorkspaceTabViewModel Card)
        OpenSplitChats(string user, string assistant)
    {
        var dir = Path.Combine(_root, "proj-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        ClaudeChatStore.Default.Save(dir, new ClaudeChatSnapshot(null, null,
        [
            new JsonObject { ["type"] = "userMessage", ["text"] = user },
            new JsonObject { ["type"] = "assistantText", ["text"] = assistant }
        ]));

        var shell = CreateShell();
        var card = shell.Workspace.OpenOrFocusAgentChat(dir, "proj · Claude", "p1", "proj");
        var source = Assert.IsType<AgentChatTabViewModel>(card.Document);
        shell.Workspace.OpenAgentChatSplit(card, WorkspaceSplitOrientation.Horizontal);
        var target = Assert.IsType<AgentChatTabViewModel>(card.SplitPaneDocument!.Document);
        return (shell, source, target, card);
    }

    private MainShellViewModel CreateShell()
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var state = new WorkspaceStateService(
            git,
            seedData: null,
            new BotHarnessService(Path.Combine(_root, "bots")));
        return new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git),
            new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
    }
}
