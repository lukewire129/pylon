using System.Runtime.CompilerServices;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

internal static class TestAgentHome
{
    // Tests use fake session ids: point the locator at a home without agent stores so ids are kept as-is.
    [ModuleInitializer]
    internal static void Init()
    {
        AgentSessionLocator.UserProfileOverride = Path.Combine(Path.GetTempPath(), "pylon-tests-no-agent-home");
        // Never read or write the real ~/.pylon/last-view.json from tests.
        LastViewStore.FilePathOverride = Path.Combine(Path.GetTempPath(), "pylon-tests-" + Guid.NewGuid().ToString("N"), "last-view.json");
    }
}

public sealed class AgentSessionAndActivityTests
{
    [Fact]
    public void SessionLocator_DropsDeletedClaudeSession_KeepsExistingOne()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-agent-home-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".claude", "projects", "C--repo");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "alive-1.jsonl"), "{}");
        try
        {
            Assert.True(AgentSessionLocator.SessionExists(AgentType.Claude, "alive-1", home));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Claude, "gone-2", home));
            Assert.False(AgentSessionLocator.SessionExists(AgentType.Claude, "../escape", home));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void ResolveResumable_FallsBackToLastSavedConversation_WhenRecordHasNoTranscript()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-agent-home-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(home, ".claude", "projects", "C--repo");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "real-convo.jsonl"), "{}");
        Directory.CreateDirectory(Path.Combine(home, ".codex", "sessions"));
        try
        {
            var contexts = new WorktreeContextService(Path.Combine(home, "contexts"));
            var synthetic = new WorktreeModel("proj-p1", "p1", "", "Alpha", "main", @"C:\repo", "", "", WorkStatus.InProgress, 0, 0, true);
            contexts.UpdateFromHook(synthetic, AgentType.Claude, "real-convo", transcriptPath: null);

            // Recorded id exists -> used as is.
            Assert.Equal("real-convo", AgentSessionLocator.ResolveResumable(AgentType.Claude, "real-convo", "proj-p1", contexts, home));
            // Recorded id is an agent that was started but never prompted -> the last real conversation comes back.
            Assert.Equal("real-convo", AgentSessionLocator.ResolveResumable(AgentType.Claude, "never-prompted", "proj-p1", contexts, home));
            // Snapshot belongs to another agent -> nothing to resume.
            Assert.Null(AgentSessionLocator.ResolveResumable(AgentType.Codex, "never-prompted", "proj-p1", contexts, home));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void SessionLocator_AssumesExists_WhenAgentStoreIsMissing()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-agent-home-" + Guid.NewGuid().ToString("N"));
        Assert.True(AgentSessionLocator.SessionExists(AgentType.Codex, "anything", home));
    }

    [Fact]
    public void ActivityBoard_GroupsLikeSidebar_UsingPersistedReviewFlag()
    {
        var running = new ProjectModel("p1", "Alpha", @"C:\a", "main", "", IsRealPath: true, RunStatus: WorktreeRunStatus.Running, RunAgentType: AgentType.Claude);
        var idleLive = new ProjectModel("p2", "Beta", @"C:\b", "main", "", IsRealPath: true);
        var live = new Dictionary<string, AgentType> { [AgentActivityBoard.ProjectKey("p2")] = AgentType.Codex };

        var groups = AgentActivityBoard.Build([running, idleLive], [], live);
        Assert.Equal(["진행 중", "대기 / 완료"], groups.Select(g => g.Title));
        Assert.Equal(AgentType.Codex, groups[1].Items.Single().AgentType);

        var done = running with { RunStatus = WorktreeRunStatus.Completed, RunNeedsReview = true };
        groups = AgentActivityBoard.Build([done, idleLive], [], live);
        Assert.Equal("검토 요청", groups[0].Title);
        Assert.Equal("review", groups[0].Items.Single().StatusColorKey);

        // Reviewed (flag cleared, or locally pending) -> no longer listed.
        groups = AgentActivityBoard.Build([done with { RunNeedsReview = false }, idleLive], [], live);
        Assert.DoesNotContain(groups.SelectMany(g => g.Items), i => i.ProjectId == "p1");
        groups = AgentActivityBoard.Build([done, idleLive], [], live, new HashSet<string> { AgentActivityBoard.ProjectKey("p1") });
        Assert.DoesNotContain(groups.SelectMany(g => g.Items), i => i.ProjectId == "p1");
    }

    [Theory]
    [InlineData(false, WorktreeRunStatus.Running, WorktreeRunStatus.Completed, true)]
    [InlineData(false, WorktreeRunStatus.Idle, WorktreeRunStatus.Failed, true)]
    [InlineData(false, WorktreeRunStatus.Completed, WorktreeRunStatus.Completed, false)] // repeated stop after review stays reviewed
    [InlineData(true, WorktreeRunStatus.Completed, WorktreeRunStatus.Running, false)]   // new run clears
    [InlineData(true, WorktreeRunStatus.Completed, WorktreeRunStatus.Idle, true)]
    public void ReviewRules_SetOnFinish_ClearOnNewRun(bool current, WorktreeRunStatus prev, WorktreeRunStatus next, bool expected)
    {
        Assert.Equal(expected, AgentReviewRules.Next(current, prev, next));
    }

    [Fact]
    public void WorkspaceState_PersistsReviewFlag_AndMarkReviewedClearsIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var statePath = Path.Combine(dir, "state.json");
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("p1", "Alpha", dir, "main", "", IsRealPath: true)],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var state = new WorkspaceStateService(new FakeGitService(), seedData: null, new BotHarnessService(Path.Combine(dir, "bots")), store);
            state.UpdateProjectRunState("p1", WorktreeRunStatus.Running, AgentType.Claude, persist: true);
            state.UpdateProjectRunState("p1", WorktreeRunStatus.Completed, persist: true);
            Assert.True(store.Load()!.Projects[0].RunNeedsReview);

            // Another client (the TUI) reads the same file and sees it after a restart, too.
            var reloaded = new WorkspaceStateService(new FakeGitService(), seedData: null, new BotHarnessService(Path.Combine(dir, "bots")), new JsonAppStateStore(statePath));
            Assert.True(reloaded.GetProject("p1")!.RunNeedsReview);
            Assert.Equal(WorktreeRunStatus.Completed, reloaded.GetProject("p1")!.RunStatus);

            Assert.True(reloaded.MarkAgentRunReviewed(null, "p1"));
            Assert.False(store.Load()!.Projects[0].RunNeedsReview);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProjectResume_IgnoresSessionsNotRecordedByPylonHook()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var statePath = Path.Combine(dir, "state.json");
            var store = new JsonAppStateStore(statePath);
            // A record left over from before the hook filtered non-Pylon agents (e.g. one run from Orca).
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("p1", "Alpha", dir, "main", "", IsRealPath: true, RunSessionId: "foreign-session")],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var state = new WorkspaceStateService(new FakeGitService(), seedData: null, new BotHarnessService(Path.Combine(dir, "bots")), store);
            Assert.Null(state.GetProject("p1")!.ResumableSessionId);

            // A session id that arrives through the (Pylon-filtered) hook becomes resumable and survives a reload.
            state.UpdateProjectRunState("p1", WorktreeRunStatus.Completed, AgentType.Claude, runSessionId: "pylon-session", persist: true);
            var reloaded = new WorkspaceStateService(new FakeGitService(), seedData: null, new BotHarnessService(Path.Combine(dir, "bots")), new JsonAppStateStore(statePath));
            Assert.Equal("pylon-session", reloaded.GetProject("p1")!.ResumableSessionId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ResumeFallback_NeverPicksUpLatestFolderConversation()
    {
        Assert.Equal("claude", AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, null));
        Assert.Equal("codex", AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Codex, null));
        Assert.Equal("claude", AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Claude, "bot", null, resumeOnReopen: true));
    }

    [Fact]
    public void MapDaemonAgents_PrefersWorktree_FallsBackToProject_IgnoresPlainShells()
    {
        var project = new ProjectModel("p1", "Alpha", @"C:\repo", "main", "", IsRealPath: true);
        var worktree = new WorktreeModel("w1", "p1", "t1", "feat", "feat/x", @"C:\repo\.wt\feat", "", "", WorkStatus.InProgress, 0, 0, true);
        var now = DateTimeOffset.Now;
        var sessions = new[]
        {
            new DaemonSessionInfo("a", @"C:\repo\.wt\feat", true, "pwsh", 1, now, "Claude"),
            new DaemonSessionInfo("b", @"C:\repo\src", true, "pwsh", 0, now, "Codex"),
            new DaemonSessionInfo("c", @"C:\repo", true, "pwsh", 0, now, null),
            new DaemonSessionInfo("d", @"C:\elsewhere", true, "pwsh", 0, now, "Claude")
        };

        var map = AgentActivityBoard.MapDaemonAgents(sessions, [project], [worktree]);

        Assert.Equal(2, map.Count);
        Assert.Equal(AgentType.Claude, map[AgentActivityBoard.WorktreeKey("w1")]);
        Assert.Equal(AgentType.Codex, map[AgentActivityBoard.ProjectKey("p1")]);
    }

    private const string ShellTitle = "\x1b]0;관리자: C:\\Program Files\\WindowsApps\\Microsoft.PowerShell_7.7.1.0_x64__8wekyb3d8bbwe\\pwsh.exe\x07";

    [Fact]
    public void PresenceTracker_KeepsClaude_WhenItRetitlesWithConversationTopic()
    {
        // Sequence captured from `claude --resume` through ConPTY.
        var t = new AgentPresenceTracker();
        t.OnLaunchCommand("claude --resume 7455dcbf");
        t.OnOutput(ShellTitle + "\x1b[?25h\x1b]0;claude\x07\x1b[?2004h");
        Assert.Equal(AgentType.Claude, t.ActiveAgent);

        t.OnOutput("\x1b]0;NVIDIA 그래픽카드 활성화 확인\x07\x1b[?1049h\x1b[2J ...");
        Assert.Equal(AgentType.Claude, t.ActiveAgent);

        t.OnOutput("\x1b[?1049l\x1b[HResume this session with:\r\n\x1b]0;\x07" + ShellTitle + "PS C:\\repo> ");
        Assert.Null(t.ActiveAgent);
    }

    [Fact]
    public void PresenceTracker_DetectsTypedAgentCommand_AndIgnoresKeysInsideAgent()
    {
        var t = new AgentPresenceTracker();
        t.OnInput("cod");
        t.OnInput("ex\r");
        Assert.Equal(AgentType.Codex, t.ActiveAgent);

        t.OnInput("ls\r"); // typed inside the agent, not a shell command
        Assert.Equal(AgentType.Codex, t.ActiveAgent);
    }

    [Fact]
    public void PresenceTracker_DetectsPastedAgent_HookAgent_AndRespectsPromptResetGracePeriod()
    {
        var now = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
        var t = new AgentPresenceTracker(AgentPresenceTracker.DefaultPromptResetGracePeriod, () => now);

        // Pasted command inside bracketed paste markers is still recognized.
        t.OnInput("\x1b[200~agy\x1b[201~\r");
        Assert.Equal(AgentType.Agy, t.ActiveAgent);

        // Initial shell prompt output immediately after launch does not wipe ActiveAgent during the grace window.
        t.OnOutput("PS C:\\repo> ");
        Assert.Equal(AgentType.Agy, t.ActiveAgent);

        // After the grace period elapses, returning to the PowerShell prompt clears ActiveAgent.
        now = now.AddSeconds(2);
        t.OnOutput("PS C:\\repo> ");
        Assert.Null(t.ActiveAgent);

        // Hook observation restores ActiveAgent even without an OSC title or typed command.
        t.OnHookAgent(AgentType.Agy);
        Assert.Equal(AgentType.Agy, t.ActiveAgent);
    }

    [Fact]
    public void LastViewStore_RoundTripsAcrossClients()
    {
        LastViewStore.Write("p1", "w1", "tui");
        var view = LastViewStore.Read();
        Assert.NotNull(view);
        Assert.Equal(("p1", "w1", "tui"), (view!.ProjectId, view.WorktreeId, view.Client));

        LastViewStore.Write("p2", null, "app");
        Assert.Equal(("p2", (string?)null), (LastViewStore.Read()!.ProjectId, LastViewStore.Read()!.WorktreeId));
    }

    private static (ProjectModel Project, WorktreeModel Worktree, string Root) CleanupFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-cleanup-" + Guid.NewGuid().ToString("N"));
        var wtPath = Path.Combine(root, ".wt", "feat");
        Directory.CreateDirectory(wtPath);
        var project = new ProjectModel("p1", "Alpha", root, "main", "", IsRealPath: true);
        var worktree = new WorktreeModel("w1", "p1", "t1", "feat", "feat/x", wtPath, "", "", WorkStatus.InProgress, 0, 0, true);
        return (project, worktree, root);
    }

    [Fact]
    public async Task Cleanup_RefusesDirtyOrDetachedAhead_AllowsFolderOnlyForNamedBranchAhead_AndNeverTouchesMain()
    {
        var (project, worktree, root) = CleanupFixture();
        try
        {
            var git = new FakeGitService
            {
                ChangedFiles = [new GitFileChange("a.txt", Path.Combine(worktree.Path, "a.txt"), "M", "수정", 1, 0, false, "w1")]
            };
            var service = new WorkspaceCleanupService(git);

            var dirty = await service.CheckWorktreeAsync(worktree, project);
            Assert.False(dirty.CanProceed);
            Assert.Contains("커밋하지 않은 변경 1개", dirty.Message);

            git.ChangedFiles = [];
            git.CommitsNotInMain = ("main", 2);
            var ahead = await service.CheckWorktreeAsync(worktree, project);
            Assert.True(ahead.CanProceed);
            Assert.True(ahead.AsksFirst);
            Assert.Contains("main에 없는 커밋 2개", ahead.Message);
            Assert.Contains("만 삭제", ahead.Message);
            Assert.Contains($"브랜치 '{worktree.BranchName}'는 메인 저장소에 남겨", ahead.Message);

            var detachedAhead = await service.CheckWorktreeAsync(worktree with { BranchName = "" }, project);
            Assert.False(detachedAhead.CanProceed);
            Assert.Contains("브랜치가 없고", detachedAhead.Message);

            git.CommitsNotInMain = null; // neither main nor master: nothing to compare with, so keep it
            Assert.False((await service.CheckWorktreeAsync(worktree, project)).CanProceed);

            var main = worktree with { Path = project.RootPath };
            Assert.False((await service.CheckWorktreeAsync(main, project)).CanProceed);
            Assert.False((await service.RemoveWorktreeAsync(main, project)).Succeeded);
            Assert.Empty(git.RemoveWorktreeCalls);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Cleanup_WorktreeSameAsMain_AsksFirst_AndRemovesWithItsBranch()
    {
        var (project, worktree, root) = CleanupFixture();
        try
        {
            var git = new FakeGitService();
            var service = new WorkspaceCleanupService(git);
            var check = await service.CheckWorktreeAsync(worktree, project);
            Assert.True(check.CanProceed);
            Assert.True(check.AsksFirst);
            Assert.True(WorkspaceCleanupService.CheckProject(new ProjectModel("p1", "Alpha", @"C:\repo", "main", "", IsRealPath: true), 0).AsksFirst);

            var result = await service.RemoveWorktreeAsync(worktree, project);

            Assert.True(result.Succeeded);
            Assert.True(result.BranchDeleted);
            Assert.Equal((project.RootPath, worktree.Path, false), git.RemoveWorktreeCalls.Single()); // folder: never forced
            Assert.True(git.DeleteBranchCalls.Single().Force); // all its commits are in main
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ClosingLastTerminalOfWorktree_DoesNotAutoRemoveOrPrompt()
    {
        var (project, worktree, root) = CleanupFixture();
        try
        {
            var git = new FakeGitService();
            var store = new JsonAppStateStore(Path.Combine(root, "state.json"));
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [project],
                Worktrees: [worktree],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var bots = new BotHarnessService(Path.Combine(root, "bots"));
            var state = new WorkspaceStateService(git, seedData: null, bots, store);
            var sessions = new FakePowerShellSessionFactory();
            var shell = new MainShellViewModel(
                state,
                api,
                dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService(), bots, git),
                new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
                new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);

            var confirmCount = 0;
            var notifyCount = 0;
            shell.ConfirmWorkspaceCleanup = (_, _) => { confirmCount++; return true; };
            shell.NotifyWorkspaceCleanup = (_, _) => notifyCount++;

            await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

            // Open a terminal for the worktree and close it (clean / same as main).
            var wtTab = shell.Workspace.OpenOrFocusWorktreeResumeTerminal(
                worktree, AgentType.Claude, launchCommand: null, sessionId: null, bot: null, [project], project.RootPath);
            shell.Workspace.CloseTabByUser(wtTab);
            await Task.Delay(150);

            Assert.NotNull(state.GetWorktree(worktree.Id));
            Assert.True(Directory.Exists(worktree.Path));
            Assert.Empty(git.RemoveWorktreeCalls);
            Assert.Empty(git.DeleteBranchCalls);
            Assert.Equal(0, confirmCount);
            Assert.Equal(0, notifyCount);

            // Also verify unmerged commits in a worktree do not trigger a popup when its last terminal closes.
            git.CommitsNotInMain = ("main", 2);
            var wtTab2 = shell.Workspace.OpenOrFocusWorktreeResumeTerminal(
                worktree, AgentType.Claude, launchCommand: null, sessionId: null, bot: null, [project], project.RootPath);
            shell.Workspace.CloseTabByUser(wtTab2);
            await Task.Delay(150);

            Assert.NotNull(state.GetWorktree(worktree.Id));
            Assert.Empty(git.RemoveWorktreeCalls);
            Assert.Equal(0, confirmCount);
            Assert.Equal(0, notifyCount);

            // Also verify closing the last terminal of a regular project workspace never prompts or removes it.
            var projDir = Directory.CreateDirectory(Path.Combine(root, "plain-proj")).FullName;
            var plainProject = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
            var projTab = shell.Workspace.OpenOrFocusPowerShell(plainProject.RootPath, plainProject.Name, projectId: plainProject.Id);
            shell.Workspace.CloseTabByUser(projTab);
            await Task.Delay(150);

            Assert.NotNull(state.GetProject(plainProject.Id));
            Assert.Equal(0, confirmCount);
            Assert.Equal(0, notifyCount);

            shell.Shutdown();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CleanupWorktreeFromMenu_AsksConfirmationFirst_AndRemovesOnlyWhenConfirmed()
    {
        var (project, worktree, root) = CleanupFixture();
        try
        {
            var git = new FakeGitService();
            var store = new JsonAppStateStore(Path.Combine(root, "state.json"));
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [project],
                Worktrees: [worktree],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var dispatcher = new ImmediateUiDispatcher();
            var api = new FakeLocalApiInfo();
            var bots = new BotHarnessService(Path.Combine(root, "bots"));
            var state = new WorkspaceStateService(git, seedData: null, bots, store);
            var sessions = new FakePowerShellSessionFactory();
            var shell = new MainShellViewModel(
                state,
                api,
                dispatcher,
                new LeftSidebarViewModel(state, new FakeFolderPickerService(), bots, git),
                new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
                new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);

            var confirmCount = 0;
            var confirmAnswer = false;
            shell.ConfirmWorkspaceCleanup = (_, _) => { confirmCount++; return confirmAnswer; };
            shell.NotifyWorkspaceCleanup = (_, _) => { };

            await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

            // Declining leaves the worktree untouched.
            await shell.CleanupWorktreeFromMenuAsync(worktree);
            Assert.Equal(1, confirmCount);
            Assert.NotNull(state.GetWorktree(worktree.Id));
            Assert.Empty(git.RemoveWorktreeCalls);

            // Confirming removes the worktree and branch.
            confirmAnswer = true;
            await shell.CleanupWorktreeFromMenuAsync(worktree);
            Assert.Equal(2, confirmCount);
            Assert.Null(state.GetWorktree(worktree.Id));
            Assert.Single(git.RemoveWorktreeCalls);
            Assert.Single(git.DeleteBranchCalls);

            shell.Shutdown();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cleanup_BranchWithOwnCommits_RemovesFolderAndKeepsBranch()
    {
        var (project, worktree, root) = CleanupFixture();
        try
        {
            var git = new FakeGitService { CommitsNotInMain = ("main", 1) };
            var result = await new WorkspaceCleanupService(git).RemoveWorktreeAsync(worktree, project);

            Assert.True(result.Succeeded);
            Assert.False(result.BranchDeleted);
            Assert.Equal((project.RootPath, worktree.Path, false), git.RemoveWorktreeCalls.Single()); // folder: never forced
            Assert.Empty(git.DeleteBranchCalls); // never call `git branch -d` either (would drop a pushed PR branch)
            Assert.Contains($"브랜치 '{worktree.BranchName}'는 메인 저장소에 남겨", result.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Cleanup_ProjectWithWorktrees_IsNotOfferedForRemoval()
    {
        var project = new ProjectModel("p1", "Alpha", @"C:\repo", "main", "", IsRealPath: true);
        Assert.False(WorkspaceCleanupService.CheckProject(project, registeredWorktreeCount: 1).CanProceed);
        Assert.True(WorkspaceCleanupService.CheckProject(project, registeredWorktreeCount: 0).CanProceed);
    }

    [Fact]
    public void CreateWorktreeEvent_CreatesBranchWorktree_AndRequiresBranchName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-create-wt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JsonAppStateStore(Path.Combine(dir, "state.json"));
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("p1", "Alpha", dir, "main", "", IsRealPath: true)],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));
            var git = new FakeGitService();
            var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(dir, "bots")), store);

            var missing = AgentHookProcessor.CreateWorktree(state, projectId: "p1", branchName: null);
            Assert.False(missing.Matched);

            var created = AgentHookProcessor.CreateWorktree(state, projectId: "p1", branchName: "feat/login");
            Assert.True(created.Matched, created.Message);
            var wt = state.GetWorktree(created.WorktreeId!);
            Assert.NotNull(wt);
            Assert.Equal("feat/login", wt!.BranchName);
            Assert.Equal("feat-login", wt.Name);
            Assert.True(git.AddWorktreeCalls.Single().CreateNewBranch);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
