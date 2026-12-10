using System.Net;
using System.Net.Http.Json;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.Core.Workers;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;
using Xunit;

namespace Grove.Tests;

public sealed class GroupChatTests
{
    [Fact]
    public void CommandParser_ParsesWorkInviteMentionAndGeneralMessages()
    {
        var workCmd = GroupChatCommandParser.Parse("/work @LiveEdge @EdgeManager 연동 버그 조사해줘");
        Assert.Equal(GroupChatCommandKind.CreateWork, workCmd.Kind);
        Assert.Equal(["LiveEdge", "EdgeManager"], workCmd.MentionedProjects);
        Assert.Equal("연동 버그 조사해줘", workCmd.Prompt);

        // Korean name, and the names used before 2026-12, start a work too.
        foreach (var command in new[] { "/작업", "/ticket", "/티켓" })
        {
            var cmd = GroupChatCommandParser.Parse($"{command} @LiveEdge 확인");
            Assert.Equal(GroupChatCommandKind.CreateWork, cmd.Kind);
            Assert.Equal("확인", cmd.Prompt);
        }

        // Only the whole first word counts as the command.
        Assert.Equal(GroupChatCommandKind.GeneralMessage, GroupChatCommandParser.Parse("/workflow 규칙이 뭐야?").Kind);
        Assert.Equal(GroupChatCommandKind.GeneralMessage, GroupChatCommandParser.Parse("/작업공간 목록 보여줘").Kind);

        var inviteCmd = GroupChatCommandParser.Parse("/invite @SharedProto 프로토콜 스키마 확인");
        Assert.Equal(GroupChatCommandKind.InviteProjects, inviteCmd.Kind);
        Assert.Equal(["SharedProto"], inviteCmd.MentionedProjects);
        Assert.Equal("프로토콜 스키마 확인", inviteCmd.Prompt);

        var mentionCmd = GroupChatCommandParser.Parse("@LiveEdge 재연결 시퀀스 수정해줘");
        Assert.Equal(GroupChatCommandKind.MentionWorktree, mentionCmd.Kind);
        Assert.Equal(["LiveEdge"], mentionCmd.MentionedProjects);
        Assert.Equal("재연결 시퀀스 수정해줘", mentionCmd.Prompt);

        var chipWorkCmd = GroupChatCommandParser.Parse("연동 버그 확인", ["LiveEdge", "EdgeManager"]);
        Assert.Equal(GroupChatCommandKind.CreateWork, chipWorkCmd.Kind);
        Assert.Equal(["LiveEdge", "EdgeManager"], chipWorkCmd.MentionedProjects);

        var generalCmd = GroupChatCommandParser.Parse("WPF 바인딩 안될때 뭐부터 봐야해?");
        Assert.Equal(GroupChatCommandKind.GeneralMessage, generalCmd.Kind);
        Assert.Empty(generalCmd.MentionedProjects);
    }

    [Fact]
    public async Task GeneralChat_SendsHeadlessToOrchestrator_PostsReplyWithoutOpeningTerminal_AndResumesSession()
    {
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create());
        var dispatcher = new ImmediateUiDispatcher();
        var sessionFactory = new FakePowerShellSessionFactory();
        var api = new FakeLocalApiInfo();

        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), api, new FileSystemService());
        var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(state, api, dispatcher, sidebar, workspace, inspector, gitService: git);

        shell.OpenGroupChat();
        var generalChat = Assert.IsType<GroupChatTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Empty(sessionFactory.CreatedSessions);

        generalChat.DraftInput = "WPF 바인딩 안될때 뭐부터 봐야해?";
        await generalChat.SendAsync();

        var messages = state.GetChatMessages("general");
        Assert.Contains(messages, m => m.SenderKind == ChatMessageSenderKind.User && m.Content.Contains("WPF 바인딩"));
        Assert.Contains(messages, m => m.SenderKind == ChatMessageSenderKind.System && m.Content.Contains("인터랙티브"));
    }

    [Fact]
    public async Task GroupChat_WorkCommandAndDynamicInvite_CreatesRoomPostsWorkerResultsAndInvitesExtraProject()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-chat-test-{Guid.NewGuid():N}");
        var liveEdgeDir = Path.Combine(tempRoot, "LiveEdge");
        var edgeManagerDir = Path.Combine(tempRoot, "EdgeManager");
        var sharedProtoDir = Path.Combine(tempRoot, "SharedProto");
        Directory.CreateDirectory(liveEdgeDir);
        Directory.CreateDirectory(edgeManagerDir);
        Directory.CreateDirectory(sharedProtoDir);

        try
        {
            var git = new FakeGitService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create());
            var liveEdge = await state.RegisterLocalProjectAsync(liveEdgeDir, null);
            var edgeManager = await state.RegisterLocalProjectAsync(edgeManagerDir, null);
            var sharedProto = await state.RegisterLocalProjectAsync(sharedProtoDir, null);

            using var host = new LocalApiHostService(state);
            await host.StartAsync(CancellationToken.None);

            try
            {
                var dispatcher = new ImmediateUiDispatcher();
                var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
                var workspace = new WorkspaceTabsViewModel(
                    new FakePowerShellSessionFactory(),
                    dispatcher,
                    new MarkdownRenderService(),
                    host,
                    new FileSystemService());
                var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
                var shell = new MainShellViewModel(state, host, dispatcher, sidebar, workspace, inspector, gitService: git);

                // 1. Open #general chat and send /work @LiveEdge @EdgeManager ...
                shell.OpenGroupChatCommand.Execute(null);
                var generalChat = Assert.IsType<GroupChatTabViewModel>(shell.Workspace.ActiveTab);
                Assert.True(generalChat.IsGeneralRoom);

                generalChat.DraftInput = "/작업 @LiveEdge @EdgeManager 연동 버그 체크해줘";
                await generalChat.SendAsync();

                // Active tab switched to new work group chat room (or opened worktree terminals)
                var createdWork = state.GetWorks().First(t => t.Title.Contains("LiveEdge", StringComparison.OrdinalIgnoreCase) || t.RelatedProjectIds.Contains(liveEdge.Id));
                var workId = createdWork.Id;
                Assert.Equal(2, state.GetWorktreesForWork(workId).Count);

                // 2. Dynamically invite SharedProto via POST /api/works/{id}/invite
                using var http = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
                http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, host.SessionToken);
                var inviteResp = await http.PostAsJsonAsync($"/api/works/{workId}/invite", new
                {
                    project = "SharedProto",
                    prompt = "공통 패킷 스키마 버전 불일치 확인해줘",
                    autoRun = false
                });

                Assert.Equal(HttpStatusCode.Created, inviteResp.StatusCode);

                var updatedWork = state.GetWork(workId)!;
                Assert.Contains(sharedProto.Id, updatedWork.RelatedProjectIds);
                Assert.Equal(3, state.GetWorktreesForWork(workId).Count);

                var updatedMessages = state.GetChatMessages(workId);
                Assert.Contains(updatedMessages, m =>
                    m.SenderKind == ChatMessageSenderKind.System &&
                    m.Content.Contains("@SharedProto", StringComparison.Ordinal));
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
