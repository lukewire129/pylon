using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 3: GUI/TUI WorkspaceStateService load rewrites project Running/Waiting to Idle and
/// persists that reset, even when a daemon-owned agent is still alive.
/// Expected if fixed: a persisted Running project stays Running across process restart while the
/// daemon session is still live. This test seeds Running on disk (the daemon's last write) and
/// asserts load does not clobber it.
/// </summary>
public sealed class Finding03GuiLoadResetsRunningTests
{
    [Fact]
    public void Load_PreservesProjectRunningStatus_WrittenByDaemon()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                [new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", IsChief: true)],
                [],
                [new ProjectModel(
                    "proj-1",
                    "Demo",
                    repoPath,
                    "main",
                    "",
                    IsRealPath: true,
                    RunStatus: WorktreeRunStatus.Running,
                    RunAgentType: AgentType.Claude,
                    RunSessionId: "live-sess",
                    RunSessionFromPylon: true,
                    RunLive: "Claude")],
                [],
                [],
                [],
                new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var gui = new WorkspaceStateService(new GitService(), seedData: null, botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")), appStateStore: store);
            var loaded = gui.GetAllProjects().Single();
            Assert.Equal(WorktreeRunStatus.Running, loaded.RunStatus);
            Assert.Equal("live-sess", loaded.RunSessionId);

            var onDisk = store.Load();
            Assert.NotNull(onDisk);
            Assert.Equal(WorktreeRunStatus.Running, onDisk!.Projects[0].RunStatus);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Load_PreservesProjectWaitingStatus_WrittenByDaemon()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f3w-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                [new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", IsChief: true)],
                [],
                [new ProjectModel(
                    "proj-1",
                    "Demo",
                    repoPath,
                    "main",
                    "",
                    IsRealPath: true,
                    RunStatus: WorktreeRunStatus.Waiting,
                    RunAgentType: AgentType.Claude,
                    RunSessionId: "wait-sess",
                    RunSessionFromPylon: true)],
                [],
                [],
                [],
                new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var gui = new WorkspaceStateService(new GitService(), seedData: null, botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")), appStateStore: store);
            Assert.Equal(WorktreeRunStatus.Waiting, gui.GetAllProjects().Single().RunStatus);
            Assert.Equal(WorktreeRunStatus.Waiting, store.Load()!.Projects[0].RunStatus);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
