using System.Security.Cryptography;
using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 2: GUI PersistState/Save writes a whole in-memory snapshot and does not require the
/// cross-process lock. A daemon Update() that landed after the GUI loaded is overwritten, and
/// Save still writes after the 3s mutex wait times out.
/// Expected if fixed: daemon hook state survives a later GUI save of a stale snapshot, and Save
/// refuses to write when the lock is not acquired.
/// </summary>
public sealed class Finding02GuiSaveOverwritesDaemonTests
{
    [Fact]
    public void GuiPersistState_DoesNotOverwriteDaemonHookUpdate()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(repoPath, WorktreeRunStatus.Idle, sessionId: null));

            var gui = new WorkspaceStateService(new GitService(), seedData: null, botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")), appStateStore: store);
            Assert.Equal(WorktreeRunStatus.Idle, gui.GetAllProjects().Single().RunStatus);

            var daemonUpdated = store.Update(state =>
            {
                var projects = state.Projects.ToList();
                projects[0] = projects[0] with
                {
                    RunStatus = WorktreeRunStatus.Running,
                    RunAgentType = AgentType.Claude,
                    RunSessionId = "daemon-sess",
                    RunSessionFromPylon = true
                };
                return state with { Projects = projects, SavedAt = DateTimeOffset.UtcNow };
            });
            Assert.True(daemonUpdated);
            Assert.Equal(WorktreeRunStatus.Running, store.Load()!.Projects[0].RunStatus);

            gui.PersistState(gui.InitialUiState ?? new AppUiState(AppThemeMode.Dark, null, true, [], null));

            var after = store.Load();
            Assert.NotNull(after);
            Assert.Equal(WorktreeRunStatus.Running, after!.Projects[0].RunStatus);
            Assert.Equal("daemon-sess", after.Projects[0].RunSessionId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Save_DoesNotWrite_WhenCrossProcessLockTimesOut()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f2lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(dir, WorktreeRunStatus.Idle, sessionId: "keep-me"));
            var before = File.ReadAllText(statePath);

            var mutexName = BuildStateMutexName(statePath);
            using var acquired = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var holder = Task.Run(() =>
            {
                using var held = new Mutex(initiallyOwned: false, mutexName);
                Assert.True(held.WaitOne(TimeSpan.FromSeconds(2)));
                acquired.Set();
                release.Wait();
                held.ReleaseMutex();
            });
            Assert.True(acquired.Wait(TimeSpan.FromSeconds(3)));
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                store.Save(MakeState(dir, WorktreeRunStatus.Running, sessionId: "clobbered"));
                sw.Stop();
                Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(2.5), $"Save returned in {sw.ElapsedMilliseconds} ms without waiting for the held lock.");
            }
            finally
            {
                release.Set();
                holder.Wait(TimeSpan.FromSeconds(5));
            }

            var after = File.ReadAllText(statePath);
            Assert.Equal(before, after);
            Assert.Equal("keep-me", store.Load()!.Projects[0].RunSessionId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string BuildStateMutexName(string path)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant())))[..16];
        return $"Local\\PylonStateStore_{hash}";
    }

    private static AppPersistedState MakeState(string repoPath, WorktreeRunStatus status, string? sessionId) => new(
        AppPersistedState.CurrentSchemaVersion,
        DateTimeOffset.UtcNow,
        [new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", IsChief: true)],
        [],
        [new ProjectModel("proj-1", "Demo", repoPath, "main", "", IsRealPath: true, RunStatus: status, RunSessionId: sessionId, RunSessionFromPylon: sessionId is not null)],
        [],
        [],
        [],
        new AppUiState(AppThemeMode.Dark, null, true, [], null));
}
