using System.IO.Compression;
using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class ScratchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-scratch-test-" + Guid.NewGuid().ToString("N"));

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
        Assert.True(File.Exists(Path.Combine(folder, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(folder, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(folder, "GEMINI.md")));
        Assert.True(File.Exists(ScratchFolder.MemoryPath(folder, "SOUL.md")));
        Assert.True(File.Exists(ScratchFolder.MemoryPath(folder, "MEMORY.md")));
        Assert.True(ScratchFolder.IsScratch(folder));
        var info = ScratchFolder.ReadInfo(folder)!;
        Assert.Null(info.Name);
        Assert.False(info.Pinned);
        Assert.Equal("claude", info.Agent);
        Assert.DoesNotContain("graft", File.ReadAllText(Path.Combine(folder, "AGENTS.md")));
    }

    [Fact]
    public void Create_SameMillisecond_GetsDistinctFolders()
    {
        var now = DateTimeOffset.Now;
        Assert.NotEqual(ScratchFolder.Create(ScratchRoot, now), ScratchFolder.Create(ScratchRoot, now));
    }

    [Fact]
    public void WriteHarness_KeepsSoulAndMemory_OverwritesAgentsAndRemovesLegacyFiles()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "SOUL.md"), "my soul");
        File.WriteAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md"), "my memory");
        File.WriteAllText(Path.Combine(folder, "CLAUDE.md"), "legacy claude");
        File.WriteAllText(Path.Combine(folder, "GEMINI.md"), "legacy gemini");
        File.WriteAllText(Path.Combine(folder, "AGENTS.md"), "edited");

        ScratchFolder.WriteHarness(folder);

        Assert.Equal("my soul", File.ReadAllText(ScratchFolder.MemoryPath(folder, "SOUL.md")));
        Assert.Equal("my memory", File.ReadAllText(ScratchFolder.MemoryPath(folder, "MEMORY.md")));
        Assert.NotEqual("edited", File.ReadAllText(Path.Combine(folder, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(folder, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(folder, "GEMINI.md")));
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
    public void Rename_PinnedPad_UpdatesDisplayNameAndPreservesMetadata()
    {
        var createdAt = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var folder = ScratchFolder.Create(ScratchRoot, createdAt, agent: "codex");

        // Unpinned pad cannot be renamed.
        Assert.False(ScratchFolder.Rename(folder, "무시됨"));
        Assert.False(ScratchFolder.IsPinned(folder));

        ScratchFolder.Pin(folder, "원래봇");

        // Blank or unchanged name is a no-op.
        Assert.False(ScratchFolder.Rename(folder, "   "));
        Assert.False(ScratchFolder.Rename(folder, "원래봇"));
        Assert.Equal("원래봇", ScratchFolder.DisplayName(folder));

        // Renaming updates Name and preserves Pinned/Agent/CreatedAt.
        Assert.True(ScratchFolder.Rename(folder, "  새봇이름  "));
        var info = ScratchFolder.ReadInfo(folder)!;
        Assert.True(info.Pinned);
        Assert.Equal("새봇이름", info.Name);
        Assert.Equal("codex", info.Agent);
        Assert.Equal(createdAt, info.CreatedAt);
        Assert.Equal("새봇이름", ScratchFolder.DisplayName(folder));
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
    public void WriteHarness_IncludesRegisteredWorkspaces_InClaudeAgentsAndGemini()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        var workspaces = new List<ScratchWorkspaceEntry>
        {
            new("pylon", @"C:\src\pylon"),
            new("api-server", @"C:\src\api-server")
        };

        ScratchFolder.WriteHarness(folder, workspaces);

        var agents = File.ReadAllText(Path.Combine(folder, "AGENTS.md"));

        Assert.False(File.Exists(Path.Combine(folder, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(folder, "GEMINI.md")));
        Assert.Contains("등록된 작업공간", agents);
        Assert.Contains("pylon", agents);
        Assert.Contains(@"C:\src\pylon", agents);
        Assert.Contains("api-server", agents);
    }

    [Fact]
    public void WriteHarness_IncludesOtherPinnedScratchPadsAndHandoffGuidance()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        var otherPads = new List<ScratchWorkspaceEntry>
        {
            new("기획봇", @"C:\Users\me\.pylon\scratch\20261221100000111"),
            new("개발봇", @"C:\Users\me\.pylon\scratch\20261221100000222")
        };

        ScratchFolder.WriteHarness(folder, workspaces: null, otherScratchPads: otherPads);

        var agents = File.ReadAllText(Path.Combine(folder, "AGENTS.md"));

        Assert.False(File.Exists(Path.Combine(folder, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(folder, "GEMINI.md")));
        Assert.Contains("pylon agent list", agents);
        Assert.Contains("pylon agent prompt", agents);
        Assert.Contains("다른 낙서장", agents);
        Assert.Contains("기획봇", agents);
        Assert.Contains(@"C:\Users\me\.pylon\scratch\20261221100000111", agents);
        Assert.Contains("개발봇", agents);
    }

    [Fact]
    public void SessionStartContext_ForPinnedScratch_IncludesAutomationsSummary()
    {
        var folder = ScratchFolder.Create(ScratchRoot);
        ScratchFolder.Pin(folder, "아침봇");
        Directory.CreateDirectory(Path.Combine(folder, "automations"));
        File.WriteAllText(Path.Combine(folder, "automations", "daily-brief.md"), "---\nschedule: daily 09:00\n---\n요약해 줘");

        var context = ScratchContext.BuildSessionStartContext(folder, isResume: false)!;

        Assert.Contains("자동화", context);
        Assert.Contains("daily-brief", context);
        Assert.Contains("매일 09:00", context);
        Assert.True(context.Length <= ScratchContext.MaxChars);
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

    [Fact]
    public async Task ExportAll_AndImportFromZip_RestoresAllPadsAndRegistersImmediately()
    {
        var sourceRoot = Path.Combine(_root, "source-scratch");
        var pinned = ScratchFolder.Create(sourceRoot, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), agent: "codex");
        ScratchFolder.Pin(pinned, "아침비서");
        File.WriteAllText(ScratchFolder.MemoryPath(pinned, "SOUL.md"), "커스텀 소울");
        File.WriteAllText(ScratchFolder.MemoryPath(pinned, "MEMORY.md"), "2026-12-01 · 중요 메모");
        Directory.CreateDirectory(Path.Combine(pinned, "automations"));
        File.WriteAllText(Path.Combine(pinned, "automations", "daily.md"), "---\nschedule: daily 09:00\n---\n요약");

        var unpinned = ScratchFolder.Create(sourceRoot, new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), agent: "agy");
        File.WriteAllText(Path.Combine(unpinned, "notes.txt"), "개인 메모");

        var zipPath = Path.Combine(_root, "backup.zip");
        var exported = ScratchArchive.ExportAll(sourceRoot, zipPath);
        Assert.Equal(2, exported.ExportedCount);
        Assert.True(File.Exists(zipPath));

        var targetRoot = Path.Combine(_root, "target-scratch");
        var imported = ScratchArchive.ImportFromZip(zipPath, targetRoot);
        Assert.Equal(2, imported.ImportedFolders.Count);
        Assert.Empty(imported.ExistingFolders);

        var state = NewState();
        await ScratchWorkspace.SyncAsync(state, targetRoot);

        var projects = state.GetAllProjects().Where(p => p.GroupId == DefaultProjectGroupIds.Scratch).ToList();
        Assert.Equal(2, projects.Count);
        var restoredPinned = Assert.Single(projects, p => p.Name == "아침비서");
        Assert.True(ScratchFolder.IsPinned(restoredPinned.RootPath));
        Assert.Equal("codex", ScratchFolder.ReadInfo(restoredPinned.RootPath)?.Agent);
        Assert.Equal("커스텀 소울", File.ReadAllText(ScratchFolder.MemoryPath(restoredPinned.RootPath, "SOUL.md")));
        Assert.Equal("2026-12-01 · 중요 메모", File.ReadAllText(ScratchFolder.MemoryPath(restoredPinned.RootPath, "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(restoredPinned.RootPath, "automations", "daily.md")));

        var restoredUnpinned = Assert.Single(projects, p => p.Name != "아침비서");
        Assert.Equal("개인 메모", File.ReadAllText(Path.Combine(restoredUnpinned.RootPath, "notes.txt")));
    }

    [Fact]
    public void ExportPad_SavedInsideSourceFolder_ExcludesSelfAndImportsCleanly()
    {
        var sourceRoot = Path.Combine(_root, "source-single");
        var pad = ScratchFolder.Create(sourceRoot, new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        ScratchFolder.Pin(pad, "기획봇");
        File.WriteAllText(ScratchFolder.MemoryPath(pad, "MEMORY.md"), "단일 백업 메모");

        var zipInsidePad = Path.Combine(pad, "self-backup.zip");
        var exported = ScratchArchive.ExportPad(pad, zipInsidePad);
        Assert.Equal(1, exported.ExportedCount);
        Assert.True(File.Exists(zipInsidePad));

        var targetRoot = Path.Combine(_root, "target-single");
        var imported = ScratchArchive.Import(zipInsidePad, targetRoot);
        var restored = Assert.Single(imported.ImportedFolders);
        Assert.Equal("기획봇", ScratchFolder.DisplayName(restored));
        Assert.Equal("단일 백업 메모", File.ReadAllText(ScratchFolder.MemoryPath(restored, "MEMORY.md")));
        Assert.False(File.Exists(Path.Combine(restored, "self-backup.zip")));
    }

    [Fact]
    public void ImportFromDirectory_SupportsSinglePad_ScratchRoot_AndNestedBackup()
    {
        // 1) Single pad folder
        var backupA = Path.Combine(_root, "backup-a");
        var padA = ScratchFolder.Create(backupA, new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        ScratchFolder.Pin(padA, "단일");

        var targetRoot = Path.Combine(_root, "dest");
        var r1 = ScratchArchive.ImportFromDirectory(padA, targetRoot);
        Assert.Single(r1.ImportedFolders);
        Assert.Equal("단일", ScratchFolder.DisplayName(r1.ImportedFolders[0]));

        // 2) Nested backup folder (e.g. old-pc/.pylon/scratch/<pads>)
        var nestedScratch = Path.Combine(_root, "old-pc", ".pylon", "scratch");
        var padB = ScratchFolder.Create(nestedScratch, new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
        var padC = ScratchFolder.Create(nestedScratch, new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.Zero));
        ScratchFolder.Pin(padB, "백업B");
        ScratchFolder.Pin(padC, "백업C");

        var r2 = ScratchArchive.ImportFromDirectory(Path.Combine(_root, "old-pc"), targetRoot);
        Assert.Equal(2, r2.ImportedFolders.Count);
        Assert.Equal(3, ScratchFolder.Scan(targetRoot).Count);
    }

    [Fact]
    public void ImportFromZip_RootLevelPadWithoutWrapperFolder_CreatesTimestampFolder()
    {
        var pad = ScratchFolder.Create(Path.Combine(_root, "raw"), new DateTimeOffset(2026, 12, 5, 11, 22, 33, 456, TimeSpan.Zero));
        ScratchFolder.Pin(pad, "루트압축");
        File.WriteAllText(ScratchFolder.MemoryPath(pad, "MEMORY.md"), "루트 메모리");

        var zipPath = Path.Combine(_root, "flat.zip");
        ZipFile.CreateFromDirectory(pad, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

        var targetRoot = Path.Combine(_root, "flat-target");
        var result = ScratchArchive.ImportFromZip(zipPath, targetRoot);
        var restored = Assert.Single(result.ImportedFolders);
        Assert.Equal("루트압축", ScratchFolder.DisplayName(restored));
        Assert.Equal("루트 메모리", File.ReadAllText(ScratchFolder.MemoryPath(restored, "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(restored, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(restored, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(restored, "GEMINI.md")));
    }

    [Fact]
    public void Import_ConflictingFolderName_AllocatesUniqueSuffix_WithoutOverwriting()
    {
        var stamp = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var existing = ScratchFolder.Create(ScratchRoot, stamp);
        File.WriteAllText(ScratchFolder.MemoryPath(existing, "MEMORY.md"), "기존 내용");

        var externalRoot = Path.Combine(_root, "external");
        var incoming = ScratchFolder.Create(externalRoot, stamp);
        File.WriteAllText(ScratchFolder.MemoryPath(incoming, "MEMORY.md"), "백업 내용");

        var firstImport = ScratchArchive.ImportFromDirectory(incoming, ScratchRoot);
        var secondImport = ScratchArchive.ImportFromDirectory(incoming, ScratchRoot);

        Assert.Equal("기존 내용", File.ReadAllText(ScratchFolder.MemoryPath(existing, "MEMORY.md")));
        Assert.EndsWith("-imported", Path.GetFileName(firstImport.ImportedFolders[0]));
        Assert.EndsWith("-imported-2", Path.GetFileName(secondImport.ImportedFolders[0]));
        Assert.Equal("백업 내용", File.ReadAllText(ScratchFolder.MemoryPath(firstImport.ImportedFolders[0], "MEMORY.md")));
    }

    [Fact]
    public void ImportFromDirectory_AlreadyUnderScratchRoot_DoesNotDuplicate()
    {
        var existing = ScratchFolder.Create(ScratchRoot);
        var result = ScratchArchive.ImportFromDirectory(ScratchRoot, ScratchRoot);

        Assert.Empty(result.ImportedFolders);
        Assert.Equal([existing], result.ExistingFolders);
        Assert.Single(ScratchFolder.Scan(ScratchRoot));
    }

    [Fact]
    public void ImportFromZip_RejectsZipSlipTraversal()
    {
        Directory.CreateDirectory(_root);
        var maliciousZip = Path.Combine(_root, "evil.zip");
        using (var archive = ZipFile.Open(maliciousZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../../escape.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }

        Assert.Throws<InvalidDataException>(() => ScratchArchive.ImportFromZip(maliciousZip, ScratchRoot));
    }

    [Fact]
    public void ExportAll_EmptyRoot_ReturnsZeroWithoutCreatingFile()
    {
        var zipPath = Path.Combine(_root, "empty.zip");
        var result = ScratchArchive.ExportAll(ScratchRoot, zipPath);

        Assert.Equal(0, result.ExportedCount);
        Assert.False(File.Exists(zipPath));
    }

    [Fact]
    public void BuildBackupFileName_FormatsDefaultAndSanitizedPadNames()
    {
        var now = new DateTimeOffset(2026, 12, 18, 11, 20, 30, TimeSpan.Zero);
        Assert.Equal("pylon-scratch-backup-20261218-112030.zip", ScratchArchive.BuildBackupFileName(null, now));
        Assert.Equal("pylon-scratch-내_봇_1-20261218-112030.zip", ScratchArchive.BuildBackupFileName("내:봇/1", now));
    }

    private (MainShellViewModel Shell, WorkspaceStateService State, FakePowerShellSessionFactory Sessions) CreateShell()
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var state = NewState();
        var sessions = new FakePowerShellSessionFactory();
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git),
            new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        shell.SetScratchRoot(ScratchRoot);
        shell.SetAgentOpenMode(MainShellViewModel.AgentOpenModeChat);
        shell.IsCliInstalled = _ => true;
        shell.SetDefaultAgent("claude");
        return (shell, state, sessions);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ClosingThrowawayScratch_ReturnsToLastViewedProjectAndItsOpenTerminal()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-a")).FullName;
        var projectA = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        shell.Sidebar.SelectProjectCommand.Execute(projectA);
        var projectATab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);

        // Start a throwaway scratch pad and confirm deletion when its chat card closes.
        shell.ConfirmWorkspaceCleanup = (_, _) => true;
        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel t && t != projectATab);

        var scratchProject = Assert.Single(shell.Sidebar.ScratchPads).Project;
        var scratchTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        Assert.IsType<AgentChatTabViewModel>(scratchTab.Document);
        Assert.Equal(scratchProject.Id, shell.Workspace.ActiveProjectId);

        shell.Workspace.CloseTabByUser(scratchTab);
        await WaitUntilAsync(() => state.GetProject(scratchProject.Id) is null);

        Assert.False(Directory.Exists(scratchProject.RootPath));
        Assert.Equal(projectA.Id, shell.Sidebar.SelectedProjectId);
        Assert.Null(shell.Sidebar.SelectedWorktreeId);
        Assert.Equal(projectA.Id, shell.Workspace.ActiveProjectId);
        Assert.Same(projectATab, shell.Workspace.ActiveTab);
        Assert.True(shell.Workspace.HasActiveTiles);
        Assert.Equal(InspectorTargetKind.Project, shell.Inspector.TargetKind);
        Assert.Equal(projectA.Name, shell.Inspector.ActiveTargetName);
        Assert.False(shell.HasLastClosedAgentSession);

        shell.Shutdown();
    }

    [Fact]
    public async Task ClosingThrowawayScratch_WithNoPreviousView_MovesToItemDirectlyAboveInSidebar()
    {
        var (shell, state, sessions) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var pinnedDir = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        ScratchFolder.Pin(pinnedDir, "고정봇");
        var pinned = await ScratchWorkspace.RegisterAsync(state, pinnedDir);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-below")).FullName;
        _ = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        var tempDir = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
        var temp = await ScratchWorkspace.RegisterAsync(state, tempDir);
        shell.Sidebar.RefreshForScope(null);

        // Open temp directly (no prior viewed workspace): sidebar order is [고정봇, temp, proj-below].
        shell.ConfirmWorkspaceCleanup = (_, _) => true;
        shell.Sidebar.SelectProjectCommand.Execute(temp);
        var tempTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        Assert.IsType<AgentChatTabViewModel>(tempTab.Document);
        var sessionCountBeforeClose = sessions.CreatedSessions.Count;

        shell.Workspace.CloseTabByUser(tempTab);
        await WaitUntilAsync(() => state.GetProject(temp.Id) is null);

        Assert.Equal(pinned.Id, shell.Sidebar.SelectedProjectId);
        Assert.Equal(pinned.Id, shell.Workspace.ActiveProjectId);
        Assert.Equal(InspectorTargetKind.Project, shell.Inspector.TargetKind);
        Assert.Equal(pinned.Name, shell.Inspector.ActiveTargetName);
        Assert.Equal(sessionCountBeforeClose, sessions.CreatedSessions.Count);
        Assert.False(shell.HasLastClosedAgentSession);

        shell.Shutdown();
    }

    [Fact]
    public async Task ClosingThrowawayScratch_AtTopOfSidebarWithNoPreviousView_MovesToItemDirectlyBelow()
    {
        var (shell, state, sessions) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-first")).FullName;
        var projectFirst = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);

        var tempDir = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));
        var temp = await ScratchWorkspace.RegisterAsync(state, tempDir);
        shell.Sidebar.RefreshForScope(null);

        // Sidebar order is [temp (index 0), proj-first (index 1)].
        shell.ConfirmWorkspaceCleanup = (_, _) => true;
        shell.Sidebar.SelectProjectCommand.Execute(temp);
        var tempTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        Assert.IsType<AgentChatTabViewModel>(tempTab.Document);
        var sessionCountBeforeClose = sessions.CreatedSessions.Count;

        shell.Workspace.CloseTabByUser(tempTab);
        await WaitUntilAsync(() => state.GetProject(temp.Id) is null);

        Assert.Equal(projectFirst.Id, shell.Sidebar.SelectedProjectId);
        Assert.Equal(projectFirst.Id, shell.Workspace.ActiveProjectId);
        Assert.Equal(InspectorTargetKind.Project, shell.Inspector.TargetKind);
        Assert.Equal(projectFirst.Name, shell.Inspector.ActiveTargetName);
        Assert.Equal(sessionCountBeforeClose, sessions.CreatedSessions.Count);
        Assert.False(shell.HasLastClosedAgentSession);

        shell.Shutdown();
    }

    [Fact]
    public async Task ClosingOnlyThrowawayScratch_ResetsToInitialEmptyState()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        shell.ConfirmWorkspaceCleanup = (_, _) => true;
        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel);

        var scratchProject = Assert.Single(shell.Sidebar.ScratchPads).Project;
        var scratchTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);

        shell.Workspace.CloseTabByUser(scratchTab);
        await WaitUntilAsync(() => state.GetProject(scratchProject.Id) is null);

        Assert.Null(shell.Sidebar.SelectedBotId);
        Assert.Null(shell.Sidebar.SelectedProjectId);
        Assert.Null(shell.Sidebar.SelectedWorktreeId);
        Assert.Null(shell.Workspace.ActiveProjectId);
        Assert.Null(shell.Workspace.ActiveWorktreeId);
        Assert.Null(shell.Workspace.ActiveTab);
        Assert.False(shell.Workspace.HasActiveTiles);
        Assert.Equal(InspectorTargetKind.None, shell.Inspector.TargetKind);
        Assert.Equal(string.Empty, shell.Inspector.ActiveTargetPath);
        Assert.Empty(shell.Inspector.FileTree);
        Assert.False(shell.HasLastClosedAgentSession);

        shell.Shutdown();
    }

    [Fact]
    public async Task ClosingThrowawayScratch_WhenUserCancelsDeletion_KeepsScratchSelected()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "proj-keep")).FullName;
        var projectA = await state.RegisterLocalProjectAsync(projectDir, activeWorkId: null);
        shell.Sidebar.SelectProjectCommand.Execute(projectA);

        shell.ConfirmWorkspaceCleanup = (_, _) => false;
        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveProjectId != projectA.Id);

        var scratchProject = Assert.Single(shell.Sidebar.ScratchPads).Project;
        var scratchTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);

        shell.Workspace.CloseTabByUser(scratchTab);
        await Task.Delay(100);

        Assert.NotNull(state.GetProject(scratchProject.Id));
        Assert.True(Directory.Exists(scratchProject.RootPath));
        Assert.Equal(scratchProject.Id, shell.Sidebar.SelectedProjectId);
        Assert.Equal(scratchProject.Id, shell.Workspace.ActiveProjectId);

        shell.Shutdown();
    }

    [Fact]
    public async Task PinThenUnpin_AllowsDeletingScratchPadFromContextMenuEvenWithoutOpenTabs()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        shell.ConfirmWorkspaceCleanup = (_, _) => true;
        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel);

        var scratchProject = Assert.Single(shell.Sidebar.ScratchPads).Project;
        var scratchTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);

        // Pin the scratch pad, then close its terminal (pinned pads stay alive when closed).
        shell.Sidebar.RequestScratchPinChange(scratchProject, "임시봇");
        Assert.True(ScratchFolder.IsPinned(scratchProject.RootPath));
        shell.Workspace.CloseTabByUser(scratchTab);
        await Task.Delay(80);
        Assert.NotNull(state.GetProject(scratchProject.Id));
        Assert.Empty(shell.Workspace.Tabs);

        // Deleting while still pinned is refused.
        Assert.False(await shell.DeleteScratchPadAsync(scratchProject));
        Assert.True(Directory.Exists(scratchProject.RootPath));

        // Unpin, then delete via sidebar request (works even with no open tabs).
        shell.Sidebar.RequestScratchPinChange(scratchProject, null);
        Assert.False(ScratchFolder.IsPinned(scratchProject.RootPath));

        shell.Sidebar.RequestScratchDelete(scratchProject);
        await WaitUntilAsync(() => state.GetProject(scratchProject.Id) is null);

        Assert.False(Directory.Exists(scratchProject.RootPath));
        Assert.Empty(shell.Sidebar.ScratchPads);

        shell.Shutdown();
    }

    [Fact]
    public async Task RenamePinnedScratch_UpdatesSidebarInspectorAndOpenTabs()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        shell.Sidebar.NewScratchCommand.Execute(null);
        await WaitUntilAsync(() => shell.Sidebar.ScratchPads.Count == 1 && shell.Workspace.ActiveTab is DocumentWorkspaceTabViewModel);

        var scratchProject = Assert.Single(shell.Sidebar.ScratchPads).Project;
        var scratchTab = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var scratchChat = Assert.IsType<AgentChatTabViewModel>(scratchTab.Document);

        // Unpinned scratch pad cannot be renamed.
        Assert.False(shell.RenameScratchPad(scratchProject, "미고정이름"));
        Assert.False(ScratchFolder.IsPinned(scratchProject.RootPath));

        // Pin first, then rename via sidebar event.
        shell.Sidebar.RequestScratchPinChange(scratchProject, "기존봇");
        var pinnedProject = state.GetProject(scratchProject.Id)!;
        Assert.Equal("기존봇", pinnedProject.Name);
        Assert.Equal("기존봇", shell.Inspector.ActiveTargetName);
        Assert.Equal("기존봇", scratchTab.ProjectName);
        Assert.Equal("기존봇 · Claude", scratchChat.Title);

        shell.Sidebar.RequestScratchRename(pinnedProject, "  변경된봇  ");

        Assert.True(ScratchFolder.IsPinned(pinnedProject.RootPath));
        Assert.Equal("변경된봇", ScratchFolder.DisplayName(pinnedProject.RootPath));
        Assert.Equal("변경된봇", state.GetProject(pinnedProject.Id)?.Name);
        var pad = Assert.Single(shell.Sidebar.ScratchPads);
        Assert.True(pad.IsPinned);
        Assert.Equal("변경된봇", pad.Project.Name);
        Assert.Equal("변경된봇", shell.Inspector.ActiveTargetName);
        Assert.Equal("변경된봇", scratchTab.ProjectName);
        Assert.Equal("변경된봇 · Claude", scratchChat.Title);
        Assert.Equal("낙서 이름 변경: 변경된봇", shell.StatusMessage);

        shell.Shutdown();
    }

    [Fact]
    public async Task PinRenameAndUnpin_RefreshOtherScratchHarnessesWithAssignedNames()
    {
        var (shell, state, _) = CreateShell();
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        var padADir = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        var padBDir = ScratchFolder.Create(ScratchRoot, new DateTimeOffset(2026, 12, 21, 9, 1, 0, TimeSpan.Zero));
        var padA = await ScratchWorkspace.RegisterAsync(state, padADir);
        var padB = await ScratchWorkspace.RegisterAsync(state, padBDir);
        shell.Sidebar.RefreshForScope(null);

        // Pin pad B -> pad A's AGENTS.md immediately lists pad B by its assigned name (and never lists itself).
        shell.Sidebar.RequestScratchPinChange(padB, "개발봇");
        var agentsA = File.ReadAllText(Path.Combine(padADir, "AGENTS.md"));
        var agentsB = File.ReadAllText(Path.Combine(padBDir, "AGENTS.md"));
        Assert.Contains("- 개발봇:", agentsA);
        Assert.Contains(padBDir, agentsA);
        Assert.DoesNotContain("- 개발봇:", agentsB);

        // Rename pad B -> pad A's AGENTS.md updates to the new name.
        shell.Sidebar.RequestScratchRename(state.GetProject(padB.Id)!, "리뷰봇");
        agentsA = File.ReadAllText(Path.Combine(padADir, "AGENTS.md"));
        Assert.DoesNotContain("- 개발봇:", agentsA);
        Assert.Contains("- 리뷰봇:", agentsA);

        // Unpin pad B -> pad A's AGENTS.md removes pad B from the pinned list.
        shell.Sidebar.RequestScratchPinChange(state.GetProject(padB.Id)!, null);
        agentsA = File.ReadAllText(Path.Combine(padADir, "AGENTS.md"));
        Assert.DoesNotContain("- 리뷰봇:", agentsA);

        shell.Shutdown();
    }

    [Fact]
    public void ScratchManager_CreateListPinUnpinRemove_WorksEndToEnd()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var tempPad = ScratchManager.Create(ScratchRoot, pinName: null, agent: "claude", now: t0);
        var bot = ScratchManager.Create(ScratchRoot, pinName: "일정비서", agent: "agy", soulContent: "# SOUL\n일정 담당", now: t0.AddMinutes(1));

        Assert.False(tempPad.Pinned);
        Assert.True(bot.Pinned);
        Assert.Equal("일정비서", bot.Name);
        Assert.Equal("agy", bot.Agent);
        Assert.Equal("# SOUL\n일정 담당", File.ReadAllText(ScratchFolder.MemoryPath(bot.Path, ScratchFolder.SoulFileName)));

        // Sibling harness mentions pinned bot.
        Assert.Contains("- 일정비서:", File.ReadAllText(Path.Combine(tempPad.Path, "AGENTS.md")));

        var all = ScratchManager.List(ScratchRoot);
        Assert.Equal(2, all.Count);
        Assert.Equal("일정비서", all[0].Name); // pinned first

        var pinnedOnly = ScratchManager.List(ScratchRoot, pinnedOnly: true);
        Assert.Single(pinnedOnly);
        Assert.Equal("일정비서", pinnedOnly[0].Name);

        // Pin temp pad, then unpin it.
        var pinnedTemp = ScratchManager.Pin(ScratchRoot, tempPad.Path, "메모봇");
        Assert.True(pinnedTemp.Pinned);
        Assert.Equal("메모봇", ScratchManager.Resolve(ScratchRoot, "메모봇").Match!.Name);

        var unpinned = ScratchManager.Unpin(ScratchRoot, tempPad.Path, dailyCleanupStorePath: Path.Combine(_root, "daily-memory-cleanup.json"));
        Assert.False(unpinned.Pinned);

        // Removing pinned bot without --force is refused.
        var (refused, refuseErr) = ScratchManager.Remove(ScratchRoot, bot.Path, force: false, dailyCleanupStorePath: Path.Combine(_root, "daily-memory-cleanup.json"));
        Assert.False(refused);
        Assert.NotNull(refuseErr);
        Assert.True(Directory.Exists(bot.Path));

        // Removing pinned bot with --force succeeds, and removing unpinned pad succeeds without --force.
        var (removedTemp, tempErr) = ScratchManager.Remove(ScratchRoot, tempPad.Path, force: false, dailyCleanupStorePath: Path.Combine(_root, "daily-memory-cleanup.json"));
        Assert.True(removedTemp, tempErr);
        Assert.False(Directory.Exists(tempPad.Path));

        var (removedBot, botErr) = ScratchManager.Remove(ScratchRoot, bot.Path, force: true, dailyCleanupStorePath: Path.Combine(_root, "daily-memory-cleanup.json"));
        Assert.True(removedBot, botErr);
        Assert.False(Directory.Exists(bot.Path));
        Assert.Empty(ScratchManager.List(ScratchRoot));
    }

    [Fact]
    public void ScratchManager_Resolve_DetectsAmbiguousNames_AndRemoveRefusesOutsideRoot()
    {
        var t0 = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var a = ScratchManager.Create(ScratchRoot, pinName: "비서", now: t0);
        var b = ScratchManager.Create(ScratchRoot, pinName: "비서", now: t0.AddMinutes(1));

        var ambiguous = ScratchManager.Resolve(ScratchRoot, "비서");
        Assert.False(ambiguous.Succeeded);
        Assert.Equal(2, ambiguous.AmbiguousMatches.Count);

        // Folder name resolves uniquely even when display names collide.
        var byFolder = ScratchManager.Resolve(ScratchRoot, a.FolderName);
        Assert.True(byFolder.Succeeded);
        Assert.Equal(a.Path, byFolder.Match!.Path);

        // Folder outside ScratchRoot is refused even if it has .memory/bot.json.
        var outside = ScratchFolder.Create(Path.Combine(_root, "other-root"), now: t0);
        var (removed, err) = ScratchManager.Remove(ScratchRoot, outside, force: true, dailyCleanupStorePath: Path.Combine(_root, "daily-memory-cleanup.json"));
        Assert.False(removed);
        Assert.NotNull(err);
        Assert.True(Directory.Exists(outside));
        Assert.NotEqual(a.Path, b.Path);
    }
}
