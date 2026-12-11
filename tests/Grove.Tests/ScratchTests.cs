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
    public void SessionStartContext_HasSoulAndMemory_ResumeIsNull()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), "SOUL-TEXT");
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), "MEMORY-TEXT");

        var context = ScratchContext.BuildSessionStartContext(folder, isResume: false)!;

        Assert.Contains("SOUL-TEXT", context);
        Assert.Contains("MEMORY-TEXT", context);
        Assert.Null(ScratchContext.BuildSessionStartContext(folder, isResume: true));
    }

    [Fact]
    public void SessionStartContext_StaysWithinLimit()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), new string('s', 5000));
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), new string('m', 5000));

        var context = ScratchContext.BuildSessionStartContext(folder, isResume: false)!;

        Assert.True(context.Length <= ScratchContext.MaxChars);
    }

    [Fact]
    public async Task HookProcessor_ScratchProject_InjectsOnFreshStart_AndWritesNoConversationFile()
    {
        var state = NewState();
        var folder = ScratchFolder.Create(ScratchRoot);
        var project = await ScratchWorkspace.RegisterAsync(state, folder);
        var processor = new AgentHookProcessor(state, new WorktreeContextService(Path.Combine(_root, "contexts")));
        var transcript = WriteLines("hook.jsonl", ClaudeUser("훅 질문"), ClaudeAssistant("훅 답"));

        var stop = processor.Handle(new AgentHookEventRequest(
            "stop", "claude", Cwd: folder, SessionId: "s1", TranscriptPath: transcript, ProjectId: project.Id));
        Assert.True(stop.Matched);
        Assert.False(File.Exists(ScratchFolder.MemoryPath(folder, "conversation.md")));

        var fresh = processor.Handle(new AgentHookEventRequest(
            "session_start", "claude", Cwd: folder, SessionId: "s2", IsResume: false, ProjectId: project.Id));
        Assert.Contains("SOUL", fresh.AdditionalContext);

        var resumed = processor.Handle(new AgentHookEventRequest(
            "session_start", "claude", Cwd: folder, SessionId: "s2", IsResume: true, ProjectId: project.Id));
        Assert.Null(resumed.AdditionalContext);
    }
}
