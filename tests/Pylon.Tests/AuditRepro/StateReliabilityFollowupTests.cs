using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #60 break-test findings:
/// 1) Concurrent reader while another handle holds FileShare.ReadWrite (forcing Windows in-place
///    fallback) must never observe torn/unreadable JSON.
/// 2) SaveOrUpdate must not overwrite state.json when reading disk fails transiently or is corrupt
///    after state was already loaded.
/// 3) Dead persisted Running/Waiting runs are reconciled back to Idle once the daemon confirms no
///    live agent session exists for that folder, while live daemon agents stay Running/Waiting.
/// </summary>
public sealed class StateReliabilityFollowupTests
{
    [Fact]
    public async Task HeldReadWriteHandle_PlusConcurrentReader_WithShrinkingAndGrowingWrites_NeverObservesTornJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-pr60-torn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(dir, "seed-" + new string('A', 6000)));

            var corruptReads = 0;
            using var stop = new CancellationTokenSource();

            // Hold a FileShare.ReadWrite handle (without FileShare.Delete) across alternating large/small
            // saves so Windows exercises the in-place fallback path continuously.
            using var blocker = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using var stream = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var ms = new MemoryStream();
                        stream.CopyTo(ms);
                        var bytes = ms.ToArray();
                        if (bytes.Length == 0)
                        {
                            Interlocked.Increment(ref corruptReads);
                            continue;
                        }

                        using var doc = JsonDocument.Parse(bytes);
                        if (!doc.RootElement.TryGetProperty("schemaVersion", out _))
                        {
                            Interlocked.Increment(ref corruptReads);
                        }
                    }
                    catch (JsonException)
                    {
                        Interlocked.Increment(ref corruptReads);
                    }
                    catch (IOException)
                    {
                        // ERROR_LOCK_VIOLATION / sharing violation is expected while the exclusive byte-range lock is held.
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            });

            for (var i = 0; i < 6; i++)
            {
                var payload = i % 2 == 0
                    ? "big-" + i + "-" + new string('X', 8000)
                    : "small-" + i;
                store.Save(MakeState(dir, payload));
            }

            stop.Cancel();
            await reader.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, corruptReads);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PersistState_DoesNotOverwriteStateFile_WhenDiskBecomesUnreadableAfterLoad()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-pr60-unreadable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(repoPath, "chief"));

            var gui = new WorkspaceStateService(
                new GitService(),
                seedData: null,
                botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")),
                appStateStore: store);
            Assert.True(gui.HasLoadedPersistedState);

            // Corrupt state.json on disk after load: PersistState must not silently clobber it without merging.
            const string broken = "{ \"schemaVersion\": 1, \"projects\": [";
            File.WriteAllText(statePath, broken, Encoding.UTF8);

            gui.PersistState(new AppUiState(AppThemeMode.Light, null, true, [], null));

            Assert.Equal(broken, File.ReadAllText(statePath, Encoding.UTF8));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReconcileLiveDaemonSessions_KeepsLiveAgents_AndResetsDeadRunningOrWaitingToIdle()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-pr60-reconcile-" + Guid.NewGuid().ToString("N"));
        var liveRepo = Path.Combine(dir, "live-repo");
        var deadRepo = Path.Combine(dir, "dead-repo");
        Directory.CreateDirectory(liveRepo);
        Directory.CreateDirectory(deadRepo);
        var statePath = Path.Combine(dir, "state.json");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                [new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", IsChief: true)],
                [],
                [
                    new ProjectModel("proj-live", "Live", liveRepo, "main", "", IsRealPath: true, RunStatus: WorktreeRunStatus.Waiting, RunAgentType: AgentType.Claude, RunSessionId: "s-live", RunSessionFromPylon: true, RunLive: "k1=w"),
                    new ProjectModel("proj-dead", "Dead", deadRepo, "main", "", IsRealPath: true, RunStatus: WorktreeRunStatus.Running, RunAgentType: AgentType.Claude, RunSessionId: "s-dead", RunSessionFromPylon: true, RunLive: "k2=r")
                ],
                [],
                [],
                [],
                new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var gui = new WorkspaceStateService(
                new GitService(),
                seedData: null,
                botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")),
                appStateStore: store);

            var liveSessions = new[]
            {
                new DaemonSessionInfo("k1", liveRepo, IsRunning: true, "pwsh", ClientCount: 0, DateTimeOffset.UtcNow, ActiveAgent: "Claude")
            };

            var changed = gui.ReconcileLiveDaemonSessions(liveSessions);
            Assert.True(changed);
            Assert.Equal(WorktreeRunStatus.Waiting, gui.GetProject("proj-live")!.RunStatus);
            Assert.Equal(WorktreeRunStatus.Idle, gui.GetProject("proj-dead")!.RunStatus);
            Assert.Equal(string.Empty, gui.GetProject("proj-dead")!.RunLive);

            var persisted = store.Load()!;
            Assert.Equal(WorktreeRunStatus.Waiting, persisted.Projects.Single(p => p.Id == "proj-live").RunStatus);
            Assert.Equal(WorktreeRunStatus.Idle, persisted.Projects.Single(p => p.Id == "proj-dead").RunStatus);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GuiPoll_WhenDaemonUnreachable_DoesNotResetPersistedWaiting()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-pr60-unreach-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repo);
        var statePath = Path.Combine(dir, "state.json");
        var unreachablePipe = "pylon-pr60-no-daemon-" + Guid.NewGuid().ToString("N");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                [new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", IsChief: true)],
                [],
                [
                    new ProjectModel("proj-wait", "Wait", repo, "main", "", IsRealPath: true, RunStatus: WorktreeRunStatus.Waiting, RunAgentType: AgentType.Claude, RunSessionId: "s-wait", RunSessionFromPylon: true, RunLive: "k1=w")
                ],
                [],
                [],
                [],
                new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var gitService = new GitService();
            var gui = new WorkspaceStateService(
                gitService,
                seedData: null,
                botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")),
                appStateStore: store);

            var daemonFactory = new DaemonPowerShellSessionFactory(
                pipeName: unreachablePipe,
                launchDaemon: () => false);
            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var sidebar = new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(gui, new FakeFolderPickerService());
            var workspace = new Pylon.Core.ViewModels.Features.Workspace.WorkspaceTabsViewModel(
                daemonFactory,
                dispatcher,
                new MarkdownRenderService(),
                apiInfo);
            var inspector = new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(
                gui,
                gitService,
                new FileSystemService(),
                new DiffService());
            var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                gui,
                apiInfo,
                dispatcher,
                sidebar,
                workspace,
                inspector);

            try
            {
                shell.StartDaemonAgentPolling();
                await Task.Delay(900);

                Assert.Equal(WorktreeRunStatus.Waiting, gui.GetProject("proj-wait")!.RunStatus);
                var persisted = store.Load()!;
                Assert.Equal(WorktreeRunStatus.Waiting, persisted.Projects.Single(p => p.Id == "proj-wait").RunStatus);
            }
            finally
            {
                shell.Shutdown();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static AppPersistedState MakeState(string repoPath, string botName) => new(
        AppPersistedState.CurrentSchemaVersion,
        DateTimeOffset.UtcNow,
        [new BotModel("bot-1", botName, "role", AgentType.Claude, "desc", BotStatus.Idle, "")],
        [],
        [new ProjectModel("proj-1", "Demo", repoPath, "main", "", IsRealPath: true)],
        [],
        [],
        [],
        new AppUiState(AppThemeMode.Dark, null, true, [], null));
}
