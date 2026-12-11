using System.Text;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Scratch;
using Grove.Core.Core.Services;
using Grove.Core.Core.Workers;
using Grove.Core.ViewModels.Features.Sidebar;

namespace Grove.Tests;

public sealed class ScratchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grove-scratch-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    private string ScratchRoot => Path.Combine(_root, "scratch");

    private WorkspaceStateService NewState()
        => new(new FakeGitService(), seedData: null, new BotHarnessService(Path.Combine(_root, "bots")), new JsonAppStateStore(Path.Combine(_root, "state.json")));

    private string WriteLines(string name, params string[] lines)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, string.Join("\n", lines) + "\n", Encoding.UTF8);
        return path;
    }

    private static string ClaudeUser(string text) =>
        $$$"""{"type":"user","message":{"role":"user","content":"{{{text}}}"}}""";

    private static string ClaudeAssistant(string text) =>
        $$$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"{{{text}}}"}]}}""";

    private const string ClaudeToolResult =
        """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""";

    private const string ClaudeToolUse =
        """{"type":"assistant","message":{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Read","input":{}}]}}""";

    [Fact]
    public void Create_WritesHarnessAndBotJson_UnderTimestampFolder()
    {
        var now = new DateTimeOffset(2026, 12, 11, 14, 32, 5, 123, TimeSpan.Zero);
        var folder = ScratchFolder.Create(ScratchRoot, now);

        Assert.Equal("20261211143205123", Path.GetFileName(folder));
        Assert.True(File.Exists(Path.Combine(folder, "CLAUDE.md")));
        Assert.Equal(File.ReadAllText(Path.Combine(folder, "CLAUDE.md")), File.ReadAllText(Path.Combine(folder, "AGENTS.md")));
        Assert.True(File.Exists(ScratchFolder.MemoryPath(folder, "SOUL.md")));
        Assert.True(File.Exists(ScratchFolder.MemoryPath(folder, "MEMORY.md")));
        Assert.True(ScratchFolder.IsScratch(folder));
        var info = ScratchFolder.ReadInfo(folder)!;
        Assert.Null(info.Name);
        Assert.False(info.Pinned);
        Assert.Equal("claude", info.Agent);
        Assert.DoesNotContain("graft", File.ReadAllText(Path.Combine(folder, "CLAUDE.md")));
    }

    [Fact]
    public void Create_SameMillisecond_GetsDistinctFolders()
    {
        var now = DateTimeOffset.Now;
        Assert.NotEqual(ScratchFolder.Create(ScratchRoot, now), ScratchFolder.Create(ScratchRoot, now));
    }

    [Fact]
    public void WriteHarness_KeepsSoulAndMemory_OverwritesClaudeAndAgents()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), "my soul");
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), "my memory");
        File.WriteAllText(Path.Combine(folder, "CLAUDE.md"), "edited");
        File.WriteAllText(Path.Combine(folder, "AGENTS.md"), "edited");

        ScratchFolder.WriteHarness(folder);

        Assert.Equal("my soul", File.ReadAllText(ScratchFolder.MemoryPath(folder, "SOUL.md")));
        Assert.Equal("my memory", File.ReadAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md")));
        Assert.NotEqual("edited", File.ReadAllText(Path.Combine(folder, "CLAUDE.md")));
        Assert.NotEqual("edited", File.ReadAllText(Path.Combine(folder, "AGENTS.md")));
    }

    [Fact]
    public void PinAndUnpin_ChangeDisplayName()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        Assert.Equal(Path.GetFileName(folder), ScratchFolder.DisplayName(folder));

        ScratchFolder.Pin(folder, " 아이디어 ");
        Assert.True(ScratchFolder.IsPinned(folder));
        Assert.Equal("아이디어", ScratchFolder.DisplayName(folder));

        ScratchFolder.Unpin(folder);
        Assert.False(ScratchFolder.IsPinned(folder));
        Assert.Equal(Path.GetFileName(folder), ScratchFolder.DisplayName(folder));
    }

    [Fact]
    public void Scan_OnlyFoldersWithBotJson()
    {
        var scratch = ScratchFolder.Create(ScratchRoot);
        Directory.CreateDirectory(Path.Combine(ScratchRoot, "plain"));
        Directory.CreateDirectory(Path.Combine(ScratchRoot, "memory-only", ".memory"));

        Assert.Equal([scratch], ScratchFolder.Scan(ScratchRoot));
        Assert.Empty(ScratchFolder.Scan(Path.Combine(_root, "missing")));
    }

    [Fact]
    public async Task Sync_RegistersFolders_UsesPinnedName_AndDropsMissingOnes()
    {
        var state = NewState();
        var kept = ScratchFolder.Create(ScratchRoot, DateTimeOffset.Now);
        var gone = ScratchFolder.Create(ScratchRoot, DateTimeOffset.Now.AddSeconds(5));
        ScratchFolder.Pin(kept, "봇");

        await ScratchWorkspace.SyncAsync(state, ScratchRoot);

        var scratchProjects = state.GetAllProjects().Where(p => p.GroupId == DefaultProjectGroupIds.Scratch).ToList();
        Assert.Equal(2, scratchProjects.Count);
        Assert.Equal("봇", scratchProjects.Single(p => p.RootPath == kept).Name);
        Assert.Contains(state.GetProjectGroups(), g => g.Id == DefaultProjectGroupIds.Scratch && g.Name == "낙서장");

        Directory.Delete(gone, recursive: true);
        await ScratchWorkspace.SyncAsync(state, ScratchRoot);

        var after = state.GetAllProjects().Where(p => p.GroupId == DefaultProjectGroupIds.Scratch).ToList();
        Assert.Equal(kept, Assert.Single(after).RootPath);
    }

    [Fact]
    public async Task Sidebar_ShowsPadsInTheirOwnSection_PinnedFirst_AndKeepsThemOutOfWorkspaces()
    {
        var state = NewState();
        var older = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var newer = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
        var pinned = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero));
        ScratchFolder.Pin(pinned, "봇");
        await ScratchWorkspace.SyncAsync(state, ScratchRoot);

        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), new FakeGitService());
        sidebar.RefreshForScope(null);

        Assert.Equal([pinned, newer, older], sidebar.ScratchPads.Select(p => p.Project.RootPath));
        Assert.True(sidebar.ScratchPads[0].IsPinned);
        Assert.False(sidebar.HasNoScratchPads);
        Assert.DoesNotContain(sidebar.GroupedProjects, g => g.Group.Id == DefaultProjectGroupIds.Scratch);
    }

    [Fact]
    public async Task Sync_MissingRoot_KeepsRegisteredPads()
    {
        var state = NewState();
        var folder = ScratchFolder.Create(ScratchRoot);
        await ScratchWorkspace.SyncAsync(state, ScratchRoot);

        await ScratchWorkspace.SyncAsync(state, Path.Combine(ScratchRoot, "unplugged-drive"));

        Assert.Contains(state.GetAllProjects(), p => p.RootPath == folder);
    }

    [Fact]
    public void IsDirectlyUnder_OnlyAcceptsFoldersRightUnderTheRoot()
    {
        var folder = ScratchFolder.Create(ScratchRoot);

        Assert.True(ScratchFolder.IsDirectlyUnder(folder, ScratchRoot));
        Assert.True(ScratchFolder.IsDirectlyUnder(folder + Path.DirectorySeparatorChar, ScratchRoot));
        Assert.False(ScratchFolder.IsDirectlyUnder(ScratchRoot, ScratchRoot));
        Assert.False(ScratchFolder.IsDirectlyUnder(Path.Combine(folder, "nested"), ScratchRoot));
        Assert.False(ScratchFolder.IsDirectlyUnder(Path.Combine(Path.GetTempPath(), "elsewhere"), ScratchRoot));
    }

    [Fact]
    public void AppendLastTurn_Claude_WritesBlockOnce_AndSkipsToolResults()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        var transcript = WriteLines("claude.jsonl",
            ClaudeUser("첫 질문"), ClaudeAssistant("첫 답"),
            ClaudeUser("마지막 질문"), ClaudeToolUse, ClaudeToolResult, ClaudeAssistant("마지막 답"));
        var at = new DateTimeOffset(2026, 12, 11, 14, 32, 0, TimeSpan.Zero);

        Assert.True(ScratchConversation.AppendLastTurn(folder, AgentType.Claude, transcript, at));
        Assert.False(ScratchConversation.AppendLastTurn(folder, AgentType.Claude, transcript, at.AddMinutes(1)));

        var text = File.ReadAllText(ScratchFolder.MemoryPath(folder, "conversation.md")).Replace("\r\n", "\n");
        Assert.Equal("## 12-11 14:32 · Claude\n\n**나**\n마지막 질문\n\n**Claude**\n마지막 답\n\n", text);
    }

    [Fact]
    public void AppendLastTurn_NewTurn_AppendsSecondBlock()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        var first = WriteLines("a.jsonl", ClaudeUser("q1"), ClaudeAssistant("a1"));
        var second = WriteLines("b.jsonl", ClaudeUser("q1"), ClaudeAssistant("a1"), ClaudeUser("q2"), ClaudeAssistant("a2"));

        Assert.True(ScratchConversation.AppendLastTurn(folder, AgentType.Claude, first));
        Assert.True(ScratchConversation.AppendLastTurn(folder, AgentType.Claude, second));

        var text = File.ReadAllText(ScratchFolder.MemoryPath(folder, "conversation.md"));
        Assert.Equal(2, text.Split("## ").Length - 1);
        Assert.Contains("q2", text);
    }

    [Fact]
    public void AppendLastTurn_Codex_UsesEventMsgTurns()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        var transcript = WriteLines("rollout.jsonl",
            """{"type":"session_meta","payload":{"id":"x"}}""",
            """{"type":"event_msg","payload":{"type":"user_message","message":"코덱스 질문"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"raw"}]}}""",
            """{"type":"event_msg","payload":{"type":"agent_message","message":"코덱스 답"}}""");

        Assert.True(ScratchConversation.AppendLastTurn(folder, AgentType.Codex, transcript));
        Assert.False(ScratchConversation.AppendLastTurn(folder, AgentType.Codex, transcript));

        var text = File.ReadAllText(ScratchFolder.MemoryPath(folder, "conversation.md")).Replace("\r\n", "\n");
        Assert.Contains("· Codex\n\n**나**\n코덱스 질문\n\n**Codex**\n코덱스 답\n", text);
    }

    [Fact]
    public void AppendLastTurn_UnreadableTranscript_WritesNothing()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        Assert.False(ScratchConversation.AppendLastTurn(folder, AgentType.Agy, Path.Combine(_root, "none.db")));
        Assert.False(ScratchConversation.AppendLastTurn(folder, AgentType.Agy, WriteLines("x.jsonl", "not json", """{"type":"PLANNER_RESPONSE"}""")));
        Assert.False(File.Exists(ScratchFolder.MemoryPath(folder, "conversation.md")));
    }

    [Fact]
    public void SessionStartContext_HasSoulMemoryAndRecentTurns_ResumeIsNull()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), "SOUL-TEXT");
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), "MEMORY-TEXT");
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "conversation.md"), "## 12-11 10:00 · Claude\n\n**나**\nOLD-Q\n\n**Claude**\nOLD-A\n\n## 12-11 11:00 · Claude\n\n**나**\nNEW-Q\n\n**Claude**\nNEW-A\n");

        var context = ScratchContext.BuildSessionStartContext(folder, isResume: false)!;

        Assert.Contains("SOUL-TEXT", context);
        Assert.Contains("MEMORY-TEXT", context);
        Assert.Contains("NEW-Q", context);
        Assert.Null(ScratchContext.BuildSessionStartContext(folder, isResume: true));
    }

    [Fact]
    public void SessionStartContext_StaysWithinLimit_AndPrefersNewestTurns()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), new string('s', 5000));
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), new string('m', 5000));
        var sb = new StringBuilder();
        for (var i = 0; i < 100; i++)
        {
            sb.Append($"## 12-11 10:{i % 60:00} · Claude\n\n**나**\nQ{i:000}\n\n**Claude**\nA{i:000}\n\n");
        }

        File.WriteAllText(ScratchFolder.MemoryPath(folder, "conversation.md"), sb.ToString());

        var context = ScratchContext.BuildSessionStartContext(folder, isResume: false)!;

        Assert.True(context.Length <= ScratchContext.MaxChars);
        Assert.Contains("Q099", context);
        Assert.DoesNotContain("Q000", context);
    }

    [Fact]
    public async Task HookProcessor_ScratchProject_AppendsOnStop_AndInjectsOnFreshStart()
    {
        var state = NewState();
        var folder = ScratchFolder.Create(ScratchRoot);
        var project = await ScratchWorkspace.RegisterAsync(state, folder);
        var processor = new AgentHookProcessor(state, new WorktreeContextService(Path.Combine(_root, "contexts")));
        var transcript = WriteLines("hook.jsonl", ClaudeUser("훅 질문"), ClaudeAssistant("훅 답"));

        var stop = processor.Handle(new AgentHookEventRequest(
            "stop", "claude", Cwd: folder, SessionId: "s1", TranscriptPath: transcript, ProjectId: project.Id));
        Assert.True(stop.Matched);
        Assert.Contains("훅 질문", File.ReadAllText(ScratchFolder.MemoryPath(folder, "conversation.md")));

        var fresh = processor.Handle(new AgentHookEventRequest(
            "session_start", "claude", Cwd: folder, SessionId: "s2", IsResume: false, ProjectId: project.Id));
        Assert.Contains("훅 질문", fresh.AdditionalContext);
        Assert.Contains("SOUL", fresh.AdditionalContext);

        var resumed = processor.Handle(new AgentHookEventRequest(
            "session_start", "claude", Cwd: folder, SessionId: "s2", IsResume: true, ProjectId: project.Id));
        Assert.Null(resumed.AdditionalContext);
    }
}
