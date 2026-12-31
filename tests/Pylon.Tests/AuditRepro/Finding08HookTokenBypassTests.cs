using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 8: daemon hook_enqueue / hook_drain do not check the runtime.json session token, and
/// PylonHookPipeService.DrainBufferedHooksAsync applies drained payloads without verifying Token.
/// Expected if fixed: a hook with a missing/wrong token must not change persisted run state, and
/// drain must not apply unauthenticated buffered hooks.
/// </summary>
public sealed class Finding08HookTokenBypassTests
{
    [Fact]
    public async Task DaemonHookEnqueue_RejectsMissingOrWrongToken_AndDoesNotMutateState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f8-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        var pipeName = "pylon-audit-f8-" + Guid.NewGuid().ToString("N");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(repoPath));

            using var server = new PylonTerminalDaemonServer(
                new PowerShellSessionFactory(),
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var run = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var unauthenticated = JsonSerializer.Serialize(new
            {
                token = "definitely-wrong-token",
                @event = "prompt_submit",
                agentType = "claude",
                cwd = repoPath,
                sessionId = "forged-sess"
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(unauthenticated, pipeName, timeoutMs: 5000));

            var after = store.Load();
            Assert.NotNull(after);
            Assert.Equal(WorktreeRunStatus.Idle, after!.Projects[0].RunStatus);
            Assert.Null(after.Projects[0].RunSessionId);

            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await run;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DrainBufferedHooks_DoesNotApplyHookWithWrongToken()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f8d-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var statePath = Path.Combine(dir, "state.json");
        var repoPath = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repoPath);
        var daemonPipe = "pylon-audit-f8d-" + Guid.NewGuid().ToString("N");
        var uiPipe = "pylon-audit-f8ui-" + Guid.NewGuid().ToString("N");
        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(MakeState(repoPath));
            var workspace = new WorkspaceStateService(new GitService(), seedData: null, botHarnessService: new BotHarnessService(Path.Combine(dir, "bots")), appStateStore: store);

            using var server = new PylonTerminalDaemonServer(
                new PowerShellSessionFactory(),
                daemonPipe,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var run = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(daemonPipe);

            var forged = JsonSerializer.Serialize(new PipeHookEnvelope(
                Token: "wrong-token",
                Event: "prompt_submit",
                AgentType: "claude",
                Cwd: repoPath,
                SessionId: "drained-forged"));
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(forged, daemonPipe, timeoutMs: 5000));

            using var hooks = new PylonHookPipeService(workspace, pipeName: uiPipe, publishRuntimeFile: false);
            var applied = await hooks.DrainBufferedHooksAsync(daemonPipe);
            Assert.Equal(0, applied);
            Assert.Equal(WorktreeRunStatus.Idle, workspace.GetAllProjects().Single().RunStatus);

            await PylonTerminalDaemonClient.StopDaemonAsync(daemonPipe);
            await run;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static AppPersistedState MakeState(string repoPath) => new(
        AppPersistedState.CurrentSchemaVersion,
        DateTimeOffset.UtcNow,
        [],
        [],
        [new ProjectModel("proj-1", "Demo", repoPath, "main", "", IsRealPath: true)],
        [],
        [],
        [],
        new AppUiState(AppThemeMode.Dark, null, true, [], null));

    private static async Task WaitForDaemonReadyAsync(string pipeName)
    {
        for (var i = 0; i < 40; i++)
        {
            if (await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 200) is not null)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Daemon pipe '{pipeName}' did not become ready.");
    }
}
