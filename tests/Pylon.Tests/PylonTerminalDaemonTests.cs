using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Tests;

public sealed class PylonTerminalDaemonTests
{
    private static string UniquePipe(string prefix) => $"pylon-test-{prefix}-{Guid.NewGuid():N}";

    [Fact]
    public async Task DaemonServer_PreventsDuplicateInstance_WithSingleInstanceMutex()
    {
        var pipeName = UniquePipe("mutex");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server1 = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var server2 = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run1 = server1.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        // Second server on the same pipe name must exit immediately with false.
        var started2 = await server2.RunAsync(cts.Token);
        Assert.False(started2);

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        Assert.True(await run1);
    }

    [Fact]
    public async Task DaemonSession_MirrorsOutputAndInput_AcrossMultipleAttachedClients()
    {
        var pipeName = UniquePipe("mirror");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var sessionKey = "ps:mirror-demo";
        var opts = new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: sessionKey);

        var client1 = (DaemonPowerShellSession)daemonFactory.Create(opts);
        var client2 = (DaemonPowerShellSession)daemonFactory.Create(opts);

        var out1 = new StringBuilder();
        var out2 = new StringBuilder();
        var received1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        client1.OutputReceived += (_, chunk) =>
        {
            lock (out1)
            {
                out1.Append(chunk);
                if (out1.ToString().Contains("ECHO:hello-from-2", StringComparison.Ordinal))
                {
                    received1.TrySetResult(true);
                }
            }
        };

        client2.OutputReceived += (_, chunk) =>
        {
            lock (out2)
            {
                out2.Append(chunk);
                if (out2.ToString().Contains("ECHO:hello-from-1", StringComparison.Ordinal))
                {
                    received2.TrySetResult(true);
                }
            }
        };

        client1.Start();
        Assert.False(client1.WasReattached);

        client2.Start();
        Assert.True(client2.WasReattached);
        Assert.Single(factory.CreatedSessions);

        await client1.SendInputAsync("hello-from-1");
        await client2.SendInputAsync("hello-from-2");

        await Task.WhenAll(
            received1.Task.WaitAsync(TimeSpan.FromSeconds(3)),
            received2.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        Assert.Single(sessions);
        Assert.Equal(2, sessions[0].ClientCount);

        client1.Detach();
        client2.Dispose();

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonSession_DetachPreservesSession_AndReattachReplaysBufferWithoutRecreating()
    {
        var pipeName = UniquePipe("reattach");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var sessionKey = "ps:persistent-tab";
        var opts = new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            StartupCommand: "claude",
            SessionKey: sessionKey);

        var firstClient = (DaemonPowerShellSession)daemonFactory.Create(opts);
        var firstSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        firstClient.OutputReceived += (_, chunk) =>
        {
            if (chunk.Contains("ECHO:before-ui-close", StringComparison.Ordinal))
            {
                firstSeen.TrySetResult(true);
            }
        };

        firstClient.Start();
        Assert.False(firstClient.WasReattached);
        await firstClient.SendInputAsync("before-ui-close");
        await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Simulate UI closing: Detach must NOT kill the daemon ConPTY session.
        firstClient.Detach();

        // While UI is closed, the background process continues emitting output.
        var inner = Assert.Single(factory.CreatedSessions);
        Assert.True(inner.IsRunning);
        Assert.False(inner.WasDisposed);
        inner.EmitOutput("background-while-detached");
        // ConPTY turns win32-input-mode on once at startup and asks for the cursor position: the snapshot keeps the
        // mode (or Shift+Enter would stop reaching the program as Shift+Enter) and drops the query.
        inner.EmitOutput("\x1b[?9001h\x1b[6n");

        // Simulate UI restarting and restoring the same tab key.
        var reattachedClient = (DaemonPowerShellSession)daemonFactory.Create(opts);
        var replayed = new StringBuilder();
        reattachedClient.OutputReceived += (_, chunk) =>
        {
            lock (replayed)
            {
                replayed.Append(chunk);
            }
        };

        reattachedClient.Start();
        Assert.True(reattachedClient.WasReattached);
        Assert.Single(factory.CreatedSessions); // No duplicate ConPTY created!

        string replayText;
        lock (replayed)
        {
            replayText = replayed.ToString();
        }

        Assert.Contains("ECHO:before-ui-close", replayText, StringComparison.Ordinal);
        Assert.Contains("background-while-detached", replayText, StringComparison.Ordinal);
        Assert.Contains("\x1b[?9001h", replayText, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b[6n", replayText, StringComparison.Ordinal);

        reattachedClient.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task RestartWithTheSameKey_ReplacesTheShell_AndTheOldClientCannotKillTheNewOne()
    {
        var pipeName = UniquePipe("restart-key");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var opts = new PowerShellSessionOptions(Environment.CurrentDirectory, new Dictionary<string, string>(), SessionKey: "ps:restart-me");

        var before = (DaemonPowerShellSession)daemonFactory.Create(opts);
        before.Start();

        // TerminalTabViewModel.RestartSession: the new session takes the key over and replaces the shell.
        var after = (DaemonPowerShellSession)daemonFactory.Create(opts with { ReplaceExisting = true });
        after.Start();
        Assert.False(after.WasReattached);
        Assert.Equal(2, factory.CreatedSessions.Count);
        Assert.Single(factory.CreatedSessions, s => s.WasDisposed);

        // A late "kill" from the old client must not end the shell now running under the key.
        before.Dispose();
        await Task.Delay(300);
        Assert.Single(factory.CreatedSessions, s => !s.WasDisposed);
        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        Assert.Contains(sessions!, s => s.SessionKey == "ps:restart-me" && s.IsRunning);

        after.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonSession_DisposeKillsSession_AndIdleServerAutoExitsWhenZeroSessions()
    {
        var pipeName = UniquePipe("idle-exit");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: TimeSpan.FromMilliseconds(300));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "ps:close-me"));

        client.Start();
        Assert.Equal(1, server.ActiveSessionCount);

        // Explicit tab close (Dispose) kills the remote session; zero sessions triggers idle auto-exit.
        client.Dispose();

        var ran = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ran);
        Assert.Equal(0, server.ActiveSessionCount);
        Assert.True(Assert.Single(factory.CreatedSessions).WasDisposed);
    }

    [Fact]
    public void WorkspaceTabs_CloseAllDetachOnly_DetachesInsteadOfDisposingTerminalSessions()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var tab = tabs.OpenOrFocusPowerShell(Environment.CurrentDirectory, "Pylon");
        tab.SplitHorizontal();

        Assert.Equal(2, factory.Sessions.Count);
        Assert.Equal($"{tab.TabKey}:split", tab.SplitPaneTerminal!.TabKey);

        tabs.CloseAll(detachOnly: true);

        Assert.All(factory.Sessions, s =>
        {
            Assert.True(s.WasDetached);
            Assert.False(s.WasDisposed);
        });
    }

    [Fact]
    public async Task DaemonServer_BuffersHooksWhenUiClosed_AndHookPipeServiceDrainsAndAppliesThem()
    {
        var pipeName = UniquePipe("hook-buffer");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-hook-drain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var workspaceState = new WorkspaceStateService(
                new GitService(),
                SampleWorkspaceSeed.Create());
            var project = workspaceState.GetAllProjects().First();
            var createdWt = workspaceState.AddWorktree(new WorktreeCreateRequest(
                project.Id,
                "feat-daemon",
                "feat/daemon",
                Path: tempDir));
            var hookPipe = new PylonHookPipeService(workspaceState, publishRuntimeFile: false);

            var startHook = JsonSerializer.Serialize(new PipeHookEnvelope(
                Token: server.AuthToken,
                Event: "prompt_submit",
                AgentType: "claude",
                WorktreeId: createdWt.Id,
                Cwd: tempDir,
                SessionId: "sess-123"));

            var stopHook = JsonSerializer.Serialize(new PipeHookEnvelope(
                Token: server.AuthToken,
                Event: "stop",
                AgentType: "claude",
                WorktreeId: createdWt.Id,
                Cwd: tempDir,
                SessionId: "sess-123",
                Summary: "Completed while UI was closed"));

            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(startHook, pipeName, timeoutMs: 5000));
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(stopHook, pipeName, timeoutMs: 5000));

            var applied = await hookPipe.DrainBufferedHooksAsync(pipeName);
            Assert.Equal(2, applied);

            var wt = workspaceState.GetWorktree(createdWt.Id);
            Assert.NotNull(wt);
            Assert.Equal(WorktreeRunStatus.Completed, wt!.RunStatus);
            Assert.Equal("sess-123", wt.RunSessionId);
            Assert.Equal("Completed while UI was closed", wt.RunSummary);

            // Second drain must be empty.
            Assert.Equal(0, await hookPipe.DrainBufferedHooksAsync(pipeName));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public void PylonPluginInstaller_HookScript_IncludesDaemonFallbackForOfflineBuffering()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-hook-script-{Guid.NewGuid():N}");
        try
        {
            var installer = new PylonPluginInstallerService(tempRoot);

            installer.EnsureHookScript();
            var script = File.ReadAllText(installer.HookScriptPath);
            Assert.Contains("pylon-pty-daemon", script, StringComparison.Ordinal);
            Assert.Contains("hook_enqueue", script, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TerminalNavigation_FocusRelativePane_CyclesPanesAndFallsBackToAdjacentTabs()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var dir1 = Path.Combine(Path.GetTempPath(), $"pylon-nav-1-{Guid.NewGuid():N}");
        var dir2 = Path.Combine(Path.GetTempPath(), $"pylon-nav-2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        try
        {
            var tab1 = tabs.OpenOrFocusPowerShell(dir1, "Tab1");
            tab1.SplitHorizontal();
            var child1 = tab1.SplitPaneTerminal!;

            var tab2 = tabs.OpenOrFocusPowerShell(dir2, "Tab2");
            Assert.Same(tab2, tabs.ActiveTab);

            // Navigate to previous tab from single-pane tab2 -> moves to tab1
            tab2.FocusRelativePane(-1);
            Assert.Same(tab1, tabs.ActiveTab);

            // Within tab1, navigate between child1 and tab1
            tab1.SetFocusedPane(tab1);
            var childFocusRequested = false;
            child1.FocusTerminalRequested += (_, _) => childFocusRequested = true;
            tab1.FocusRelativePane(1);
            Assert.Same(child1, tab1.FocusedPane);
            Assert.True(childFocusRequested);

            // At boundary of child1, moving next falls back to next tab (tab2)
            child1.FocusRelativePane(1);
            Assert.Same(tab2, tabs.ActiveTab);

            // CloseCurrentPane on single-pane tab2 closes the tab
            tab2.CloseCurrentPane();
            Assert.Single(tabs.Tabs);
            Assert.Same(tab1, tabs.ActiveTab);
        }
        finally
        {
            tabs.CloseAll();
            try { Directory.Delete(dir1, recursive: true); } catch { }
            try { Directory.Delete(dir2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonServer_OrphanIdleShutdown_WaitsWhileOutputActive_ThenAutoExitsWhenIdle()
    {
        var pipeName = UniquePipe("orphan-output");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: TimeSpan.FromMilliseconds(350));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "ps:orphan-active"));

        client.Start();
        var inner = Assert.Single(factory.CreatedSessions);

        // Detach UI client while background process keeps emitting output.
        client.Detach();

        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(150);
            inner.EmitOutput($"working-step-{i}\r\n");
        }

        // Must still be alive because output kept activity fresh.
        Assert.False(serverTask.IsCompleted);
        Assert.NotNull(await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 250));

        // Now stop emitting output -> should auto-exit after ~350ms idle grace.
        var ran = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ran);
    }

    [Fact]
    public async Task DaemonServer_OrphanIdleShutdown_DisabledByDefault_KeepsDetachedSessionAlive()
    {
        var pipeName = UniquePipe("orphan-default-off");
        var factory = new FakeDaemonInnerSessionFactory();

        // No explicit orphanIdleShutdownDelay and no stateFilePath -> Rule 2 is OFF by default.
        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "ps:orphan-default-off"));

        client.Start();
        Assert.Single(factory.CreatedSessions);
        client.Detach();

        // Detached session must remain alive.
        await Task.Delay(350);
        Assert.False(serverTask.IsCompleted);
        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName, timeoutMs: 500);
        var detached = Assert.Single(sessions);
        Assert.Equal("ps:orphan-default-off", detached.SessionKey);
        Assert.Equal(0, detached.ClientCount);

        await PylonTerminalDaemonClient.StopDaemonAsync(pipeName, timeoutMs: 500);
        Assert.True(await serverTask.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task DaemonServer_OrphanIdleShutdown_StaysAliveWhileHookWaiting_ThenExitsAfterStopHook()
    {
        var pipeName = UniquePipe("orphan-wait");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: TimeSpan.FromMilliseconds(250));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "ps:orphan-wait-test"));

        client.Start();
        Assert.Single(factory.CreatedSessions);

        // Agent enters WAIT (waiting for user input / approval) before UI detaches.
        var waitingHook = JsonSerializer.Serialize(new PipeHookEnvelope(
            Token: server.AuthToken,
            Event: "waiting",
            AgentType: "claude",
            WorktreeId: "wt-wait"));
        Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(waitingHook, pipeName, timeoutMs: 5000));

        client.Detach();

        // Daemon must stay alive even past orphanIdleShutdownDelay while agent is in WAIT state.
        await Task.Delay(450);
        Assert.False(serverTask.IsCompleted);
        Assert.NotNull(await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 250));

        // Once the agent finishes (stop), orphan idle shutdown proceeds.
        var stopHook = JsonSerializer.Serialize(new PipeHookEnvelope(
            Token: server.AuthToken,
            Event: "stop",
            AgentType: "claude",
            WorktreeId: "wt-wait"));
        _ = await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(stopHook, pipeName, timeoutMs: 5000);

        var ran = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ran);
    }

    [Fact]
    public async Task DaemonServer_OrphanIdleShutdown_StaysAliveWhileHookRunning_ThenExitsAfterStopHook()
    {
        var pipeName = UniquePipe("orphan-hook");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: TimeSpan.FromMilliseconds(250));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);

        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(
            pipeName,
            launchDaemon: () => false,
            fallbackFactory: null);

        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "ps:orphan-hook-test"));

        client.Start();

        // Mark an agent run as active via buffered hook before UI detaches.
        var runningHook = JsonSerializer.Serialize(new PipeHookEnvelope(
            Token: server.AuthToken,
            Event: "prompt_submit",
            AgentType: "claude",
            WorktreeId: "wt-bg"));
        Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(runningHook, pipeName, timeoutMs: 5000));

        client.Detach();

        // Even after longer than orphanIdleShutdownDelay, daemon must stay alive while hook is Running.
        await Task.Delay(450);
        Assert.False(serverTask.IsCompleted);
        Assert.NotNull(await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 250));

        // Agent finishes and sends stop hook -> daemon should auto-exit after grace period.
        var stopHook = JsonSerializer.Serialize(new PipeHookEnvelope(
            Token: server.AuthToken,
            Event: "stop",
            AgentType: "claude",
            WorktreeId: "wt-bg"));
        // The idle grace period has already passed, so the daemon stops as soon as it applies this hook.
        // It can close the pipe before the ack is written, so the ack is not what proves delivery:
        // the daemon exiting below is.
        _ = await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(stopHook, pipeName, timeoutMs: 5000);

        var ran = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ran);
    }

    [Fact]
    public async Task DaemonServer_OrphanIdleShutdown_StaysAliveWhenAutomationsAreEnabled()
    {
        var tempDir = Directory.CreateTempSubdirectory("pylon-daemon-auto-orphan-").FullName;
        try
        {
            var stateFile = Path.Combine(tempDir, "state.json");
            File.WriteAllText(stateFile, "{}");
            var storeFile = Path.Combine(tempDir, "automations.json");

            // Approve a standalone automation so AutomationBackgroundHost.ShouldStayResident is true.
            var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
            var service = new BotAutomationService(state, new AutomationStore(storeFile));
            Directory.CreateDirectory(service.AutomationsRoot);
            File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
            service.Approve(Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot)));

            var pipeName = UniquePipe("orphan-auto-keepalive");
            var factory = new FakeDaemonInnerSessionFactory();
            using var server = new PylonTerminalDaemonServer(
                factory,
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: TimeSpan.FromMilliseconds(200),
                stateFilePath: stateFile,
                keepAlive: false,
                hostAutomations: true);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var daemonFactory = new DaemonPowerShellSessionFactory(
                pipeName,
                launchDaemon: () => false,
                fallbackFactory: null);
            var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                Environment.CurrentDirectory,
                new Dictionary<string, string>(),
                SessionKey: "ps:orphan-auto-test"));

            client.Start();
            client.Detach();

            // Longer than orphanIdleShutdownDelay: enabled automation must keep the daemon resident.
            await Task.Delay(450);
            Assert.False(serverTask.IsCompleted);
            Assert.NotNull(await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 500));

            Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
            Assert.True(await serverTask.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TerminalPaneClose_RootPanePromotesSplitChild_AndClosesTabWhenLastPaneCloses()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var dir = Path.Combine(Path.GetTempPath(), $"pylon-promote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var root = tabs.OpenOrFocusPowerShell(dir, "Pylon");
            Assert.True(root.CanCloseSelf);

            root.SplitHorizontal();
            var child = root.SplitPaneTerminal!;
            Assert.True(child.CanCloseSelf);
            Assert.Equal(2, factory.Sessions.Count);

            // Closing root pane promotes child to become the tab root without closing the tab.
            root.CloseCurrentPane();
            Assert.Single(tabs.Tabs);
            Assert.Same(child, tabs.ActiveTab);
            Assert.False(child.IsSplitChild);
            Assert.Same(child, child.RootTab);
            Assert.True(factory.Sessions[0].WasDisposed);
            Assert.False(factory.Sessions[1].WasDisposed);

            // Closing the last remaining pane closes the tab itself.
            child.CloseCurrentPane();
            Assert.Empty(tabs.Tabs);
            Assert.Null(tabs.ActiveTab);
            Assert.True(factory.Sessions[1].WasDisposed);
        }
        finally
        {
            tabs.CloseAll();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DocumentWorkspace_OpensSplitsPromotesAndClosesTabWhenLastPaneCloses()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var fileA = new FileTreeNode
        {
            Name = "Program.cs",
            FullPath = Path.Combine(Path.GetTempPath(), "Program.cs"),
            RelativePath = "Program.cs",
            Extension = ".cs",
            IsDirectory = false,
            IsVirtual = true,
            WorktreeId = "wt-a"
        };
        var fileB = new FileTreeNode
        {
            Name = "README.md",
            FullPath = Path.Combine(Path.GetTempPath(), "README.md"),
            RelativePath = "README.md",
            Extension = ".md",
            IsDirectory = false,
            IsVirtual = true,
            WorktreeId = "wt-a"
        };

        var docTab = tabs.OpenOrFocusDocument(fileA, "class A {}", "proj-a", "Pylon");
        Assert.Equal("Document", docTab.Title);
        Assert.False(docTab.ShowTabHeaderCloseButton);
        Assert.Equal("Program.cs", docTab.DocumentTitle);
        Assert.Single(tabs.Tabs);

        // Opening another file in split mode creates a nested split pane inside the same Document tab.
        tabs.OpenOrFocusDocument(fileB, "# Readme", "proj-a", "Pylon", openInSplit: true, splitOrientation: WorkspaceSplitOrientation.Horizontal);
        Assert.Single(tabs.Tabs);
        Assert.True(docTab.HasSplitPane);
        var splitChild = docTab.SplitPaneDocument!;
        Assert.Equal("README.md", splitChild.DocumentTitle);

        // Closing root document pane promotes splitChild without closing the tab header.
        docTab.CloseCurrentPane();
        Assert.Single(tabs.Tabs);
        Assert.Same(splitChild, tabs.ActiveTab);
        Assert.False(splitChild.IsSplitChild);

        // Closing the last remaining document pane automatically closes the Document tab header.
        splitChild.CloseCurrentPane();
        Assert.Empty(tabs.Tabs);
        Assert.Null(tabs.ActiveTab);
    }

    [Fact]
    public void WorkspaceTabs_PerProjectScope_IsolatesVisibleTabsAndPreservesBackgroundSessions()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var dirA = Path.Combine(Path.GetTempPath(), $"pylon-projA-{Guid.NewGuid():N}");
        var dirB = Path.Combine(Path.GetTempPath(), $"pylon-projB-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        try
        {
            tabs.SwitchProjectScope("proj-a");
            var termA = tabs.OpenOrFocusPowerShell(dirA, "Alpha", projectId: "proj-a");
            Assert.Equal("Terminal", termA.Title);
            Assert.False(termA.ShowTabHeaderCloseButton);
            Assert.Single(tabs.PrimaryTabs);

            tabs.SwitchProjectScope("proj-b");
            Assert.Empty(tabs.PrimaryTabs);
            var termB = tabs.OpenOrFocusPowerShell(dirB, "Beta", projectId: "proj-b");
            Assert.Equal("Terminal", termB.Title);
            Assert.Single(tabs.PrimaryTabs);
            Assert.Same(termB, tabs.PrimaryTabs[0]);

            // Both sessions stay alive in Tabs while switching projects.
            Assert.Equal(2, tabs.Tabs.Count);
            tabs.SwitchProjectScope("proj-a");
            Assert.Single(tabs.PrimaryTabs);
            Assert.Same(termA, tabs.PrimaryTabs[0]);
            Assert.Same(termA, tabs.ActiveTab);
        }
        finally
        {
            tabs.CloseAll();
            try { Directory.Delete(dirA, recursive: true); } catch { }
            try { Directory.Delete(dirB, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LeftSidebar_AgentActivityGroups_OrdersFourBucketsAndMovesReviewedToIdle()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create());
        var projects = state.GetAllProjects();
        var projA = projects[0];
        var wtWait = state.AddWorktree(new WorktreeCreateRequest(projA.Id, "wt-wait", "feat/wait"));
        var wtReview = state.AddWorktree(new WorktreeCreateRequest(projA.Id, "wt-review", "feat/review"));
        var wtRun = state.AddWorktree(new WorktreeCreateRequest(projA.Id, "wt-run", "feat/run"));
        var wtIdle = state.AddWorktree(new WorktreeCreateRequest(projA.Id, "wt-idle", "feat/idle"));
        var wtHistorical = state.AddWorktree(new WorktreeCreateRequest(projA.Id, "wt-old", "feat/old"));

        state.UpdateWorktreeRunState(wtWait.Id, WorktreeRunStatus.Waiting, AgentType.Claude, "s-wait");
        state.UpdateWorktreeRunState(wtReview.Id, WorktreeRunStatus.Completed, AgentType.Codex, "s-review");
        state.UpdateWorktreeRunState(wtRun.Id, WorktreeRunStatus.Running, AgentType.Agy, "s-run");
        state.UpdateWorktreeRunState(wtIdle.Id, WorktreeRunStatus.Idle, AgentType.Claude, "s-idle");
        // Historical idle session with no live agent in terminal must NOT appear.
        state.UpdateWorktreeRunState(wtHistorical.Id, WorktreeRunStatus.Idle, AgentType.Claude, "s-old");

        var sidebar = new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new DummyFolderPicker());
        sidebar.SyncLiveTerminalAgents([
            ($"wt:{wtReview.Id}", AgentType.Codex),
            ($"wt:{wtIdle.Id}", AgentType.Claude)
        ]);
        sidebar.RefreshForScope(null);

        Assert.True(sidebar.HasAgentActivities);
        Assert.Equal(4, sidebar.AgentActivityGroups.Count);
        Assert.Equal(Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.WaitingForUser, sidebar.AgentActivityGroups[0].Bucket);
        Assert.Equal(Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.NeedsReview, sidebar.AgentActivityGroups[1].Bucket);
        Assert.Equal(Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.Running, sidebar.AgentActivityGroups[2].Bucket);
        Assert.Equal(Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.IdleOrReviewed, sidebar.AgentActivityGroups[3].Bucket);
        Assert.DoesNotContain(sidebar.AgentActivityGroups.SelectMany(g => g.Items), i => i.WorktreeId == wtHistorical.Id);

        var reviewItem = Assert.Single(sidebar.AgentActivityGroups[1].Items);
        Assert.Equal($"{projA.Name} - wt-review", reviewItem.DisplayText);

        // Clicking the NeedsReview item fires WorktreeClicked and moves it to IdleOrReviewed.
        WorktreeModel? clickedWt = null;
        sidebar.WorktreeClicked += (_, wt) => clickedWt = wt;
        sidebar.SelectAgentActivity(reviewItem);

        Assert.NotNull(clickedWt);
        Assert.Equal(wtReview.Id, clickedWt!.Id);
        Assert.DoesNotContain(sidebar.AgentActivityGroups, g => g.Bucket == Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.NeedsReview);
        var idleGroup = sidebar.AgentActivityGroups.Single(g => g.Bucket == Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBucket.IdleOrReviewed);
        Assert.Contains(idleGroup.Items, i => i.WorktreeId == wtReview.Id);
    }

    [Fact]
    public void WorkspaceTileTree_DetachExpandsRemainingTile_AndDropPlacesAtRequestedSide()
    {
        var factory = new TrackingDetachSessionFactory();
        var tabs = new WorkspaceTabsViewModel(
            factory,
            new ImmediateDispatcher(),
            new MarkdownRenderService(),
            new DummyLocalApiInfo());

        var dir = Path.Combine(Path.GetTempPath(), $"pylon-tile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            tabs.SwitchProjectScope("proj-tile");
            var term = tabs.OpenOrFocusPowerShell(dir, "TileProj", projectId: "proj-tile");
            var file = new FileTreeNode
            {
                Name = "App.cs",
                FullPath = Path.Combine(dir, "App.cs"),
                RelativePath = "App.cs",
                Extension = ".cs",
                IsDirectory = false,
                IsVirtual = true,
                WorktreeId = "wt-tile"
            };
            var doc = tabs.OpenOrFocusDocument(file, "class App {}", "proj-tile", "TileProj");

            // Both terminal and document are equal peer leaves in the unified split tree.
            Assert.NotNull(tabs.ActiveTileRoot);
            Assert.True(tabs.ActiveTileRoot!.IsSplit);
            Assert.Same(term, tabs.ActiveTileRoot.First!.Content);
            Assert.Same(doc, tabs.ActiveTileRoot.Second!.Content);

            // Detaching doc during drag collapses the tree so term fills 100% of the workspace!
            var snap = tabs.DetachTileForDrag(doc);
            Assert.NotNull(snap);
            Assert.NotNull(tabs.ActiveTileRoot);
            Assert.True(tabs.ActiveTileRoot!.IsLeaf);
            Assert.Same(term, tabs.ActiveTileRoot.Content);

            // Dropping doc to the Top of term creates a vertical split with doc above term.
            tabs.DropTileRelativeTo(term, doc, TileDropZone.Top);
            Assert.True(tabs.ActiveTileRoot!.IsSplit);
            Assert.Equal(WorkspaceSplitOrientation.Vertical, tabs.ActiveTileRoot.Orientation);
            Assert.Same(doc, tabs.ActiveTileRoot.First!.Content);
            Assert.Same(term, tabs.ActiveTileRoot.Second!.Content);
        }
        finally
        {
            tabs.CloseAll();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonServer_HookEnqueue_UpdatesSharedStateJsonForTuiAndApp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-daemon-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var statePath = Path.Combine(tempDir, "state.json");
        var repoPath = Path.Combine(tempDir, "repo");
        Directory.CreateDirectory(repoPath);

        try
        {
            var store = new JsonAppStateStore(statePath);
            var project = new ProjectModel("proj-1", "DemoRepo", repoPath, "main", "", IsRealPath: true);
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [project],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var pipeName = UniquePipe("shared-state-hook");
            using var server = new PylonTerminalDaemonServer(
                new FakeDaemonInnerSessionFactory(),
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var runningHook = JsonSerializer.Serialize(new
            {
                token = server.AuthToken,
                @event = "prompt_submit",
                agentType = "claude",
                cwd = repoPath,
                sessionId = "sess-123"
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(runningHook, pipeName, timeoutMs: 5000));

            var afterRun = store.Load();
            Assert.NotNull(afterRun);
            Assert.Equal(WorktreeRunStatus.Running, afterRun!.Projects[0].RunStatus);
            Assert.Equal(AgentType.Claude, afterRun.Projects[0].RunAgentType);
            Assert.Equal("sess-123", afterRun.Projects[0].RunSessionId);

            var stopHook = JsonSerializer.Serialize(new
            {
                token = server.AuthToken,
                @event = "stop",
                agentType = "claude",
                cwd = repoPath
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(stopHook, pipeName, timeoutMs: 5000));

            var afterStop = store.Load();
            Assert.NotNull(afterStop);
            Assert.Equal(WorktreeRunStatus.Completed, afterStop!.Projects[0].RunStatus);

            // A new agent starting in the folder has no conversation yet: it must not replace the real one.
            var startHook = JsonSerializer.Serialize(new
            {
                token = server.AuthToken,
                @event = "session_start",
                agentType = "claude",
                cwd = repoPath,
                sessionId = "sess-empty"
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(startHook, pipeName, timeoutMs: 5000));
            Assert.Equal("sess-123", store.Load()!.Projects[0].RunSessionId);

            // The agent quitting (or the daemon stopping) only makes it idle: the last agent stays resumable.
            var endHook = JsonSerializer.Serialize(new
            {
                token = server.AuthToken,
                @event = "session_end",
                agentType = "claude",
                cwd = repoPath
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(endHook, pipeName, timeoutMs: 5000));

            var afterEnd = store.Load()!.Projects[0];
            Assert.Equal(WorktreeRunStatus.Idle, afterEnd.RunStatus);
            Assert.Equal(AgentType.Claude, afterEnd.RunAgentType);
            Assert.Equal("sess-123", afterEnd.ResumableSessionId);

            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await serverTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonServer_HookEnqueue_TellsAPermissionRequestFromAnIdleNotice()
    {
        // The app is closed, so the daemon applies the hooks itself and writes the hook log the queue reads.
        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-daemon-notice-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var statePath = Path.Combine(tempDir, "state.json");
        var repoPath = Path.Combine(tempDir, "repo");
        Directory.CreateDirectory(repoPath);

        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("proj-1", "DemoRepo", repoPath, "main", "", IsRealPath: true)],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var pipeName = UniquePipe("notice-hook");
            using var server = new PylonTerminalDaemonServer(
                new FakeDaemonInnerSessionFactory(),
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serverTask = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            // The line pylon-hook.ps1 sends, with the event name it gives each kind of Claude notification.
            async Task<ProjectModel> SendAsync(string evt, string? projectId = null)
            {
                var hook = JsonSerializer.Serialize(new
                {
                    token = server.AuthToken,
                    @event = evt,
                    agentType = "claude",
                    projectId,
                    terminalKey = "proj:proj-1#1",
                    cwd = repoPath,
                    sessionId = "sess-123",
                    isResume = false
                });
                Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(hook, pipeName, timeoutMs: 5000));
                return store.Load()!.Projects[0];
            }

            Assert.Equal(WorktreeRunStatus.Running, (await SendAsync("prompt_submit")).RunStatus);

            var asking = await SendAsync("blocked");
            Assert.Equal(WorktreeRunStatus.Waiting, asking.RunStatus);
            Assert.True(SessionJournalStore.TryCopyRecords(statePath, out var records));
            var queue = AttentionQueueSchema.Build(AttentionQueueStore.ToSources([asking], []), records, DateTimeOffset.Now);
            Assert.Equal(AttentionQueueKinds.Permission, Assert.Single(queue.Items).Kind);

            var done = await SendAsync("stop");
            Assert.Equal(WorktreeRunStatus.Completed, done.RunStatus);
            Assert.True(done.RunNeedsReview);

            // The idle notice a minute later leaves the finished run asking for a look.
            var idle = await SendAsync("idle_prompt");
            Assert.Equal(WorktreeRunStatus.Completed, idle.RunStatus);
            Assert.True(idle.RunNeedsReview);

            // Looked at (from the TUI). An idle notice after review must not move the finished run to Waiting.
            Assert.False((await SendAsync(AgentReviewRules.ReviewedEvent, projectId: "proj-1")).RunNeedsReview);
            var stillDone = await SendAsync("idle_prompt");
            Assert.Equal(WorktreeRunStatus.Completed, stillDone.RunStatus);
            Assert.True(SessionJournalStore.TryCopyRecords(statePath, out records));
            queue = AttentionQueueSchema.Build(AttentionQueueStore.ToSources([stillDone], []), records, DateTimeOffset.Now);
            Assert.Empty(queue.Items);

            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await serverTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonServer_NoteAgentAndHookEnqueue_SyncActiveAgentAndPerTerminalStatus()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-daemon-agent-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var repoPath = Path.Combine(tempDir, "AgentIde");
        Directory.CreateDirectory(repoPath);
        var statePath = Path.Combine(tempDir, "state.json");

        try
        {
            var store = new JsonAppStateStore(statePath);
            store.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("proj-1", "AgentIde", repoPath, "main", "", true, RunStatus: WorktreeRunStatus.Running, RunLive: "pwsh:tab-a=r;pwsh:tab-b=w")],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var pipeName = UniquePipe("note-agent");
            var factory = new FakeDaemonInnerSessionFactory();
            using var server = new PylonTerminalDaemonServer(
                factory,
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serverTask = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
            var clientA = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                repoPath, new Dictionary<string, string>(), SessionKey: "pwsh:tab-a"));
            var clientB = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                repoPath, new Dictionary<string, string>(), SessionKey: "pwsh:tab-b"));
            clientA.Start();
            clientB.Start();

            // Neither session had a startup command or typed agent command, so both start unrecognized.
            var before = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.All(before, s =>
            {
                Assert.Null(s.ActiveAgent);
                Assert.Null(s.AgentStatus);
            });

            // Desktop app reports hook-observed agent for tab-a via note_agent; daemon reports tab-b via hook_enqueue.
            Assert.True(await PylonTerminalDaemonClient.NoteAgentAsync("pwsh:tab-a", AgentType.Agy, pipeName));
            var hookB = JsonSerializer.Serialize(new
            {
                token = server.AuthToken,
                @event = "blocked",
                agentType = "claude",
                terminalKey = "pwsh:tab-b",
                cwd = repoPath,
                sessionId = "sess-b"
            });
            Assert.True(await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(hookB, pipeName, timeoutMs: 5000));

            var after = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            var infoA = Assert.Single(after, s => s.SessionKey == "pwsh:tab-a");
            var infoB = Assert.Single(after, s => s.SessionKey == "pwsh:tab-b");
            Assert.Equal("Agy", infoA.ActiveAgent);
            Assert.Equal(AgentPromptRules.Working, infoA.AgentStatus);
            Assert.Equal("Claude", infoB.ActiveAgent);
            Assert.Equal(AgentPromptRules.Blocked, infoB.AgentStatus);

            clientA.Dispose();
            clientB.Dispose();
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await serverTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class DummyFolderPicker : IFolderPickerService
    {
        public string? PickFolder(string title) => null;
    }

    private static async Task WaitForDaemonReadyAsync(string pipeName)
    {
        for (var i = 0; i < 30; i++)
        {
            if (await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 200) is not null)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Daemon pipe '{pipeName}' did not become ready in time.");
    }

    [Fact]
    public async Task DaemonRead_ReturnsPlainTextWithoutJoiningAsClient()
    {
        var pipeName = UniquePipe("read");
        var factory = new FakeDaemonInnerSessionFactory();
        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var key = "ps:read-demo";
        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), SessionKey: key));
        client.Start();

        // Colors and a carriage-return/newline pair: the plain read must come back as the lines a person saw.
        factory.CreatedSessions.Single().EmitOutput("\u001b[31mred line\u001b[0m\r\nsecond line\r\n");

        var plain = await PylonTerminalDaemonClient.ReadSessionAsync(key, pipeName: pipeName);
        Assert.True(plain.Ok, plain.Error);
        Assert.True(plain.IsRunning);
        Assert.Contains("red line\nsecond line", plain.Text);
        Assert.DoesNotContain((char)27, plain.Text!.ToCharArray()); // not the string overload: culture compare ignores ESC

        var raw = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        Assert.Contains("\u001b[31mred line", raw.Text);

        // Activity clock behind `pylon agent wait`: just produced output, so not idle long; grows while quiet.
        Assert.InRange(raw.IdleMs, 0, 5_000);
        await Task.Delay(300);
        var later = await PylonTerminalDaemonClient.ReadSessionAsync(key, maxLines: 1, pipeName: pipeName);
        Assert.True(later.IdleMs >= 250, $"idle was {later.IdleMs}ms");

        var lastOne = await PylonTerminalDaemonClient.ReadSessionAsync(key, maxLines: 1, pipeName: pipeName);
        Assert.Equal("second line", lastOne.Text);

        // Reading must not count as a client (it would also take part in the resize negotiation).
        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        Assert.Equal(1, Assert.Single(sessions).ClientCount);

        var missing = await PylonTerminalDaemonClient.ReadSessionAsync("ps:nope", pipeName: pipeName);
        Assert.False(missing.Ok);
        Assert.Equal("Session not found.", missing.Error);

        client.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonSend_TypesTextAndEnterAsOneWrite_AndRejectsUnknownSession()
    {
        var pipeName = UniquePipe("send");
        var factory = new FakeDaemonInnerSessionFactory();
        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var key = "ps:send-demo";
        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), SessionKey: key));
        client.Start();

        var submitted = await PylonTerminalDaemonClient.SendToSessionAsync(key, "run-tests", submit: true, pipeName: pipeName);
        Assert.True(submitted.Ok, submitted.Error);
        var typedOnly = await PylonTerminalDaemonClient.SendToSessionAsync(key, "draft", submit: false, pipeName: pipeName);
        Assert.True(typedOnly.Ok, typedOnly.Error);

        // The fake echoes each write as one chunk, so text and Enter arriving together proves a single write.
        var raw = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        Assert.Contains("ECHO:run-tests\r", raw.Text);
        Assert.Contains("ECHO:draft", raw.Text);
        Assert.DoesNotContain("ECHO:draft\r", raw.Text);

        // A multi-line message goes out as one bracketed paste, then Enter, so it is not submitted line by line.
        var pasted = await PylonTerminalDaemonClient.SendToSessionAsync(key, "line1\nline2", submit: true, pipeName: pipeName, paste: true);
        Assert.True(pasted.Ok, pasted.Error);
        var rawAfterPaste = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        // Newlines inside the paste reach the terminal as CR (LF made PSReadLine run the lines in reverse).
        Assert.Contains("ECHO:\u001b[200~line1\rline2\u001b[201~\r", rawAfterPaste.Text);
        var crlfPasted = await PylonTerminalDaemonClient.SendToSessionAsync(key, "a\r\nb", submit: false, pipeName: pipeName, paste: true);
        Assert.True(crlfPasted.Ok, crlfPasted.Error);
        var rawAfterCrlf = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        Assert.Contains("ECHO:\u001b[200~a\rb\u001b[201~", rawAfterCrlf.Text);

        var missing = await PylonTerminalDaemonClient.SendToSessionAsync("ps:nope", "x", pipeName: pipeName);
        Assert.False(missing.Ok);
        Assert.Equal("Session not found.", missing.Error);

        var empty = await PylonTerminalDaemonClient.SendToSessionAsync(key, "", pipeName: pipeName);
        Assert.False(empty.Ok);

        client.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonSend_PastesWhenAnAgentRuns_SoItsEnterIsNotSwallowedAsPartOfThePaste()
    {
        var pipeName = UniquePipe("sendagent");
        var factory = new FakeDaemonInnerSessionFactory();
        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var key = "ps:send-agent";
        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), SessionKey: key));
        client.Start();
        // The user starts an agent from the shell: a submitted "claude" line is what marks the session.
        await client.SendInputAsync("claude\r");

        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        Assert.Equal("Claude", Assert.Single(sessions).ActiveAgent);

        // Observed against real Claude Code: text+CR in one plain write left the message unsent in its input box,
        // while the same text inside paste markers followed by CR was submitted.
        var auto = await PylonTerminalDaemonClient.SendToSessionAsync(key, "do the thing", submit: true, pipeName: pipeName);
        Assert.True(auto.Ok, auto.Error);
        var raw = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        Assert.Contains("ECHO:\u001b[200~do the thing\u001b[201~\r", raw.Text);

        // An explicit paste=false still types it, for callers that know better.
        var typed = await PylonTerminalDaemonClient.SendToSessionAsync(key, "plain", submit: true, pipeName: pipeName, paste: false);
        Assert.True(typed.Ok, typed.Error);
        var raw2 = await PylonTerminalDaemonClient.ReadSessionAsync(key, raw: true, pipeName: pipeName);
        Assert.Contains("ECHO:plain\r", raw2.Text);
        Assert.True(raw2.OutputSeq > raw.OutputSeq);
        Assert.Equal(AgentPromptRules.Unknown, raw2.AgentStatus);

        client.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonServer_ListSessions_PopulatesDisplayNameForPinnedScratchAndProjects()
    {
        var tempRoot = Directory.CreateTempSubdirectory("pylon-daemon-name-").FullName;
        try
        {
            var scratchRoot = Path.Combine(tempRoot, "scratch");
            var pinnedDir = ScratchFolder.Create(scratchRoot, new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
            ScratchFolder.Pin(pinnedDir, "기획봇");
            var unpinnedDir = ScratchFolder.Create(scratchRoot, new DateTimeOffset(2026, 12, 21, 9, 1, 0, TimeSpan.Zero));
            var projectDir = Directory.CreateDirectory(Path.Combine(tempRoot, "actual-folder")).FullName;

            var statePath = Path.Combine(tempRoot, "state.json");
            var stateStore = new JsonAppStateStore(statePath);
            stateStore.Save(new AppPersistedState(
                SchemaVersion: AppPersistedState.CurrentSchemaVersion,
                SavedAt: DateTimeOffset.UtcNow,
                Bots: [],
                ProjectGroups: [],
                Projects: [new ProjectModel("p1", "커스텀프로젝트", projectDir, "main", string.Empty, IsRealPath: true)],
                Worktrees: [],
                Subtasks: [],
                Works: [],
                Ui: new AppUiState(AppThemeMode.Dark, null, true, [], null)));

            var pipeName = UniquePipe("display-name");
            var factory = new FakeDaemonInnerSessionFactory();
            using var server = new PylonTerminalDaemonServer(
                factory,
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                stateFilePath: statePath);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serverTask = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, () => false, fallbackFactory: null);
            var sPinned = (DaemonPowerShellSession)daemonFactory.Create(
                new PowerShellSessionOptions(pinnedDir, new Dictionary<string, string>(), SessionKey: "term:pinned"));
            var sUnpinned = (DaemonPowerShellSession)daemonFactory.Create(
                new PowerShellSessionOptions(unpinnedDir, new Dictionary<string, string>(), SessionKey: "term:unpinned"));
            var sProject = (DaemonPowerShellSession)daemonFactory.Create(
                new PowerShellSessionOptions(projectDir, new Dictionary<string, string>(), SessionKey: "term:project"));
            sPinned.Start();
            sUnpinned.Start();
            sProject.Start();

            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.Equal("기획봇", sessions.Single(s => s.SessionKey == "term:pinned").DisplayName);
            Assert.Null(sessions.Single(s => s.SessionKey == "term:unpinned").DisplayName);
            Assert.Equal("커스텀프로젝트", sessions.Single(s => s.SessionKey == "term:project").DisplayName);

            Assert.Equal("term:pinned", DaemonSessionResolver.Resolve(sessions, "기획봇").Session?.SessionKey);
            Assert.Equal("term:project", DaemonSessionResolver.Resolve(sessions, "커스텀프로젝트").Session?.SessionKey);

            // Renaming the pinned scratch pad on disk is picked up immediately by the daemon.
            Assert.True(ScratchFolder.Rename(pinnedDir, "리뷰봇"));
            var renamedSessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.Equal("리뷰봇", renamedSessions.Single(s => s.SessionKey == "term:pinned").DisplayName);
            Assert.Equal("term:pinned", DaemonSessionResolver.Resolve(renamedSessions, "리뷰봇").Session?.SessionKey);

            sPinned.Dispose();
            sUnpinned.Dispose();
            sProject.Dispose();
            Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
            await serverTask;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonSession_DisposeWhileConcurrentWritesInFlight_StillKillsSessionImmediately()
    {
        var pipeName = UniquePipe("concurrent-kill");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        for (var i = 0; i < 8; i++)
        {
            var key = $"ps:concurrent-kill-{i}";
            var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                Environment.CurrentDirectory,
                new Dictionary<string, string>(),
                SessionKey: key));
            client.Start();

            // Hammer writes right up to Dispose to catch unsynchronized StreamWriter / premature pipe close races.
            var writeTasks = Enumerable.Range(0, 12)
                .Select(n => Task.Run(async () =>
                {
                    client.Resize(100 + n, 30);
                    await client.SendInputAsync($"x{n}");
                }))
                .ToArray();

            client.Dispose();
            await Task.WhenAll(writeTasks);

            var remaining = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.DoesNotContain(remaining, s => string.Equals(s.SessionKey, key, StringComparison.OrdinalIgnoreCase));
        }

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task ClosingSplitPane_KillsDaemonSessionEvenWhenSecondClientIsAttached()
    {
        var pipeName = UniquePipe("split-shared-kill");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var root = new TerminalTabViewModel(
            "pwsh:shared-root",
            "Root",
            Environment.CurrentDirectory,
            daemonFactory,
            new ImmediateDispatcher(),
            new Dictionary<string, string>());

        root.SplitHorizontal();
        var split = root.SplitPaneTerminal!;

        // Wait until both panes have attached to the daemon.
        await WaitUntilAsync(async () =>
        {
            var list = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            return list.Count == 2;
        });

        // Simulate a second client (e.g., TUI mirroring the shared layout) attached to the split pane.
        var mirror = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: split.TabKey));
        mirror.Start();

        var beforeClose = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        Assert.Equal(2, beforeClose.Single(s => s.SessionKey == split.TabKey).ClientCount);

        // User closes the split pane in WPF: because layouts.json will also remove it from the TUI,
        // it must kill the daemon session immediately instead of detaching and leaving clients=0.
        split.CloseCurrentPane();

        await WaitUntilAsync(async () =>
        {
            var list = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            return list.All(s => !string.Equals(s.SessionKey, split.TabKey, StringComparison.OrdinalIgnoreCase));
        });

        mirror.Detach();
        root.OnClosed();
        await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Count == 0);

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task ClosingSinglePaneTab_KillsWhenOnlyClient_AndDetachesWhenAnotherClientRemains()
    {
        var pipeName = UniquePipe("single-tab-close");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);

        // Case 1: Only one client -> closing the tab immediately kills the daemon session.
        var solo = new TerminalTabViewModel(
            "pwsh:solo-tab",
            "Solo",
            Environment.CurrentDirectory,
            daemonFactory,
            new ImmediateDispatcher(),
            new Dictionary<string, string>());
        await WaitUntilAsync(async () =>
            (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Any(s => s.SessionKey == "pwsh:solo-tab"));

        solo.OnClosed();
        await WaitUntilAsync(async () =>
            (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).All(s => s.SessionKey != "pwsh:solo-tab"));

        // Case 2: Another window still shows the same session -> closing this tab only detaches.
        var shared = new TerminalTabViewModel(
            "pwsh:shared-tab",
            "Shared",
            Environment.CurrentDirectory,
            daemonFactory,
            new ImmediateDispatcher(),
            new Dictionary<string, string>());
        await WaitUntilAsync(async () =>
            (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Any(s => s.SessionKey == "pwsh:shared-tab"));

        var tuiMirror = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            SessionKey: "pwsh:shared-tab"));
        tuiMirror.Start();
        await WaitUntilAsync(async () =>
        {
            var list = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            return list.SingleOrDefault(s => s.SessionKey == "pwsh:shared-tab")?.ClientCount == 2;
        });

        shared.OnClosed();
        await WaitUntilAsync(async () =>
        {
            var list = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            return list.SingleOrDefault(s => s.SessionKey == "pwsh:shared-tab")?.ClientCount == 1;
        });

        tuiMirror.Dispose();
        await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Count == 0);

        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task DaemonReattach_CapturesSnapshotAtCurrentPtySize_BeforeResizingForNewSubscriber()
    {
        var pipeName = UniquePipe("snap-before-resize");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var key = "ps:snap-size";
        var first = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            InitialCols: 100,
            InitialRows: 30,
            SessionKey: key));
        first.Start();

        var inner = Assert.Single(factory.CreatedSessions);
        var wideLine = new string('A', 95) + "TAIL";
        inner.EmitOutput("\r\n" + wideLine);
        first.Detach();

        // New subscriber attaches with a narrower width (60): the snapshot must still be serialized at
        // the PTY's 100x30 size (not truncated to 60 before ConPTY has redrawn).
        var reattached = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            InitialCols: 60,
            InitialRows: 24,
            SessionKey: key));
        var replay = new StringBuilder();
        reattached.OutputReceived += (_, chunk) =>
        {
            lock (replay)
            {
                replay.Append(chunk);
            }
        };

        reattached.Start();
        Assert.True(reattached.WasReattached);
        Assert.Equal(100, reattached.SnapshotCols);
        Assert.Equal(30, reattached.SnapshotRows);
        Assert.Contains("TAIL", replay.ToString(), StringComparison.Ordinal);

        reattached.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task MainShellShutdown_KillsPlainShellAndStopsEmptyDaemon_WhilePreservingActiveAgentSession()
    {
        var root = Directory.CreateTempSubdirectory("pylon-shutdown-aplan-");
        var plainDir = Directory.CreateDirectory(Path.Combine(root.FullName, "PlainRepo")).FullName;
        var agentDir = Directory.CreateDirectory(Path.Combine(root.FullName, "AgentRepo")).FullName;
        var statePath = Path.Combine(root.FullName, "state.json");
        try
        {
            // Part 1: Only a plain shell open -> Shutdown kills it and stops the empty daemon immediately.
            {
                var pipe1 = UniquePipe("shutdown-plain");
                var innerFactory1 = new FakeDaemonInnerSessionFactory();
                using var server1 = new PylonTerminalDaemonServer(innerFactory1, pipe1, idleShutdownDelay: Timeout.InfiniteTimeSpan);
                using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var serverTask1 = server1.RunAsync(cts1.Token);
                await WaitForDaemonReadyAsync(pipe1);

                var daemonFactory1 = new DaemonPowerShellSessionFactory(pipe1, launchDaemon: () => false, fallbackFactory: null);
                var git = new FakeGitService();
                var dispatcher = new ImmediateDispatcher();
                var api = new DummyLocalApiInfo();
                var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
                var plainProj = await state.RegisterLocalProjectAsync(plainDir, activeWorkId: null);
                var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                    state, api, dispatcher,
                    new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new DummyFolderPicker()),
                    new WorkspaceTabsViewModel(daemonFactory1, dispatcher, new MarkdownRenderService(), api),
                    new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                    gitService: git);

                shell.Workspace.OpenOrFocusPowerShell(plainDir, "Plain", projectId: plainProj.Id);
                await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipe1)).Count == 1);

                shell.Shutdown();

                // Daemon must exit promptly even though idleShutdownDelay is Infinite!
                Assert.True(await serverTask1.WaitAsync(TimeSpan.FromSeconds(3)));
            }

            // Part 2: Plain shell + active agent -> Shutdown kills plain shell, detaches agent, keeps daemon alive.
            {
                var pipe2 = UniquePipe("shutdown-mixed");
                var innerFactory2 = new FakeDaemonInnerSessionFactory();
                using var server2 = new PylonTerminalDaemonServer(innerFactory2, pipe2, idleShutdownDelay: Timeout.InfiniteTimeSpan);
                using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var serverTask2 = server2.RunAsync(cts2.Token);
                await WaitForDaemonReadyAsync(pipe2);

                var daemonFactory2 = new DaemonPowerShellSessionFactory(pipe2, launchDaemon: () => false, fallbackFactory: null);
                var git = new FakeGitService();
                var dispatcher = new ImmediateDispatcher();
                var api = new DummyLocalApiInfo();
                var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
                var plainProj = await state.RegisterLocalProjectAsync(plainDir, activeWorkId: null);
                var agentProj = await state.RegisterLocalProjectAsync(agentDir, activeWorkId: null);
                var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                    state, api, dispatcher,
                    new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new DummyFolderPicker()),
                    new WorkspaceTabsViewModel(daemonFactory2, dispatcher, new MarkdownRenderService(), api),
                    new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                    gitService: git);

                var plainTab = shell.Workspace.OpenOrFocusPowerShell(plainDir, "Plain", projectId: plainProj.Id);
                var agentTab = shell.Workspace.OpenOrFocusPowerShell(agentDir, "Agent", startupCommand: "claude", projectId: agentProj.Id);
                await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipe2)).Count == 2);

                shell.Shutdown();

                var remaining = await PylonTerminalDaemonClient.ListSessionsAsync(pipe2);
                var kept = Assert.Single(remaining);
                Assert.Equal(agentTab.TabKey, kept.SessionKey);
                Assert.Equal(0, kept.ClientCount);
                Assert.DoesNotContain(remaining, s => s.SessionKey == plainTab.TabKey);
                Assert.False(serverTask2.IsCompleted);

                Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipe2));
                await serverTask2;
            }
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SidebarKillAgentActivity_KillsDetachedDaemonAgentSessionAndClearsSidebar()
    {
        var root = Directory.CreateTempSubdirectory("pylon-sidebar-kill-");
        var repoDir = Directory.CreateDirectory(Path.Combine(root.FullName, "AgentRepo")).FullName;
        var statePath = Path.Combine(root.FullName, "state.json");
        var pipeName = UniquePipe("sidebar-kill");
        var innerFactory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(innerFactory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        try
        {
            var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
            // Simulate a detached background agent session already running in the daemon (no open GUI tab).
            var bgSession = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                repoDir,
                new Dictionary<string, string>(),
                StartupCommand: "claude",
                SessionKey: "pwsh:bg-agent"));
            bgSession.Start();
            bgSession.Detach();

            var git = new FakeGitService();
            var dispatcher = new ImmediateDispatcher();
            var api = new DummyLocalApiInfo();
            var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
            var proj = await state.RegisterLocalProjectAsync(repoDir, activeWorkId: null);
            var sidebar = new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new DummyFolderPicker());
            var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
                state, api, dispatcher,
                sidebar,
                new WorkspaceTabsViewModel(daemonFactory, dispatcher, new MarkdownRenderService(), api),
                new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
                gitService: git);

            // Poll populates _daemonAgents in sidebar, showing the background agent under "대기 / 완료".
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            var map = Pylon.Core.ViewModels.Features.Sidebar.AgentActivityBoard.MapDaemonAgents(
                sessions, state.GetAllProjects(), state.GetAllWorktrees());
            sidebar.SyncDaemonAgents(map);

            var item = Assert.Single(sidebar.AgentActivityGroups.SelectMany(g => g.Items));
            Assert.Equal(proj.Id, item.ProjectId);

            // Clicking the sidebar X button must remove it immediately AND kill the daemon session.
            sidebar.KillAgentActivity(item);
            Assert.Empty(sidebar.AgentActivityGroups);

            // Even if an in-flight poll reports the stale map right away, suppression keeps it removed.
            sidebar.SyncDaemonAgents(map);
            Assert.Empty(sidebar.AgentActivityGroups);

            await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Count == 0);

            shell.Shutdown();
        }
        finally
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await serverTask;
            try { root.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonServer_PingAndListPolling_DoNotPreventEmptyIdleShutdown()
    {
        var pipeName = UniquePipe("poll-idle-exit");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(
            factory,
            pipeName,
            idleShutdownDelay: TimeSpan.FromMilliseconds(350));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        // Repeated read-only ping/list polls (like MainShellViewModel's 3s status polling) must not reset the timer.
        var pollTask = Task.Run(async () =>
        {
            while (!serverTask.IsCompleted && !cts.IsCancellationRequested)
            {
                _ = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName, timeoutMs: 200);
                _ = await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 200);
                await Task.Delay(75);
            }
        });

        var ran = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ran);
        await pollTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DaemonBackedSwitchAway_ClosesIdleAutoOpenedTerminal_KeepsChildProcess_AndAutoExitsEmptyDaemon()
    {
        var root = Directory.CreateTempSubdirectory("pylon-daemon-autoclose-");
        var idleDir = Directory.CreateDirectory(Path.Combine(root.FullName, "IdleRepo")).FullName;
        var busyDir = Directory.CreateDirectory(Path.Combine(root.FullName, "BusyRepo")).FullName;
        var scratchDir = Directory.CreateDirectory(Path.Combine(root.FullName, "ChatRepo")).FullName;
        var statePath = Path.Combine(root.FullName, "state.json");
        var pipeName = UniquePipe("daemon-autoclose");
        var innerFactory = new FakeDaemonInnerSessionFactory();

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var git = new FakeGitService();
        var dispatcher = new ImmediateDispatcher();
        var api = new DummyLocalApiInfo();
        var state = new WorkspaceStateService(git, seedData: null, appStateStore: new JsonAppStateStore(statePath));
        var idleProj = await state.RegisterLocalProjectAsync(idleDir, activeWorkId: null);
        var busyProj = await state.RegisterLocalProjectAsync(busyDir, activeWorkId: null);
        var chatProj = await state.RegisterLocalProjectAsync(scratchDir, activeWorkId: null);
        var shell = new Pylon.Core.ViewModels.Shell.MainShellViewModel(
            state, api, dispatcher,
            new Pylon.Core.ViewModels.Features.Sidebar.LeftSidebarViewModel(state, new DummyFolderPicker()),
            new WorkspaceTabsViewModel(daemonFactory, dispatcher, new MarkdownRenderService(), api),
            new Pylon.Core.ViewModels.Features.Inspector.RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git);
        await shell.InitializeAsync(restoreOpenTabs: false, autoOpenInitialTab: false);

        using var server = new PylonTerminalDaemonServer(
            innerFactory,
            pipeName,
            idleShutdownDelay: TimeSpan.FromMilliseconds(600));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        try
        {
            // Click IdleRepo -> auto-opens plain terminal in daemon.
            shell.Sidebar.SelectProjectCommand.Execute(idleProj);
            await WaitUntilAsync(() => Task.FromResult(shell.Workspace.ActiveTab is TerminalTabViewModel));
            var idleTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            await WaitUntilAsync(async () => (await PylonTerminalDaemonClient.ListSessionsAsync(pipeName)).Count == 1);

            // Switch to BusyRepo -> IdleRepo's idle terminal is closed and killed in daemon.
            shell.Sidebar.SelectProjectCommand.Execute(busyProj);
            await WaitUntilAsync(() => Task.FromResult(shell.Workspace.ActiveTab is TerminalTabViewModel t && !ReferenceEquals(t, idleTab)));
            var busyTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            await WaitUntilAsync(async () =>
            {
                var list = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
                return list.Count == 1 && list[0].SessionKey == busyTab.TabKey;
            });
            Assert.DoesNotContain(idleTab, shell.Workspace.Tabs);

            // Simulate a persistent child process (e.g. dev server) running inside BusyRepo's shell.
            var busyInner = innerFactory.CreatedSessions.First(s => s.Options.SessionKey == busyTab.TabKey);
            busyInner.HasActiveChildProcess = true;

            // Switch to ChatRepo in Chat mode -> BusyRepo's terminal MUST stay alive because of the child process.
            shell.IsCliInstalled = _ => true;
            shell.PickWorkspaceAgent = _ => "claude";
            shell.SetAgentOpenMode(Pylon.Core.ViewModels.Shell.MainShellViewModel.AgentOpenModeChat);
            shell.Sidebar.SelectProjectCommand.Execute(chatProj);
            await Task.Delay(200);
            Assert.Contains(busyTab, shell.Workspace.Tabs);
            var sessionsWhileBusy = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            var keptSession = Assert.Single(sessionsWhileBusy);
            Assert.Equal(busyTab.TabKey, keptSession.SessionKey);
            Assert.True(keptSession.HasActiveChildProcess);

            // Switch back to BusyRepo, stop the child process, then switch to ChatRepo -> terminal closes AND empty daemon auto-exits!
            shell.SetAgentOpenMode(Pylon.Core.ViewModels.Shell.MainShellViewModel.AgentOpenModeTerminal);
            shell.Sidebar.SelectProjectCommand.Execute(busyProj);
            busyInner.HasActiveChildProcess = false;

            shell.SetAgentOpenMode(Pylon.Core.ViewModels.Shell.MainShellViewModel.AgentOpenModeChat);
            shell.Sidebar.SelectProjectCommand.Execute(chatProj);

            await WaitUntilAsync(async () => !shell.Workspace.Tabs.Contains(busyTab));
            var daemonExited = await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(daemonExited);

            shell.Shutdown();
        }
        finally
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (await condition().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        Assert.True(await condition().ConfigureAwait(false), "Condition was not met before timeout.");
    }

    [Fact]
    public async Task ConcurrentAttachOrCreate_NeverDisposesStartingSession_AndSharesSingleSession()
    {
        var pipeName = UniquePipe("concurrent-start");
        var factory = new FakeDaemonInnerSessionFactory { StartDelayMs = 150 };

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var opts = new PowerShellSessionOptions(
            Environment.CurrentDirectory,
            new Dictionary<string, string>(),
            InitialCols: 100,
            InitialRows: 30,
            SessionKey: "pwsh:race-split");

        var client1 = (DaemonPowerShellSession)daemonFactory.Create(opts);
        var client2 = (DaemonPowerShellSession)daemonFactory.Create(opts);

        // Both GUI and TUI race to attach_or_create the exact same newly split key while Start() is still running.
        await Task.WhenAll(
            Task.Run(() => client1.Start()),
            Task.Run(() => client2.Start()));

        var inner = Assert.Single(factory.CreatedSessions);
        Assert.False(inner.WasDisposed);
        Assert.True(inner.IsRunning);
        Assert.True(client1.IsRunning);
        Assert.True(client2.IsRunning);
        Assert.NotEqual(client1.WasReattached, client2.WasReattached);

        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
        var live = Assert.Single(sessions);
        Assert.Equal(2, live.ClientCount);

        client1.Detach();
        client2.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task MultiClientResize_BroadcastsEffectiveSize_AndRedrawsRemainingClientOnDetach()
    {
        var pipeName = UniquePipe("effective-size-redraw");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var key = "pwsh:mirror-resize";

        // 1. Larger client (GUI: 140x40) attaches first.
        var guiClient = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), InitialCols: 140, InitialRows: 40, SessionKey: key));
        var guiSizes = new ConcurrentQueue<(int Cols, int Rows)>();
        guiClient.EffectiveSizeChanged += (_, sz) => guiSizes.Enqueue(sz);
        guiClient.Start();

        var inner = Assert.Single(factory.CreatedSessions);

        // 2. Smaller client (TUI: 100x30) attaches second -> effective PTY size becomes 100x30 and GUI is notified.
        var tuiClient = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), InitialCols: 100, InitialRows: 30, SessionKey: key));
        tuiClient.Start();

        Assert.Equal(100, tuiClient.EffectiveCols);
        Assert.Equal(30, tuiClient.EffectiveRows);
        await WaitUntilAsync(() => Task.FromResult(guiSizes.ToArray().Contains((100, 30))));

        // 3. Larger client (GUI) detaches leaving TUI as the last client: effective size stays 100x30,
        // so the daemon nudges ConPTY (99x30 -> 100x30) to trigger a clean redraw for TUI.
        while (inner.ResizeHistory.TryDequeue(out _)) { }
        guiClient.Detach();

        await WaitUntilAsync(() =>
        {
            var hist = inner.ResizeHistory.ToArray();
            return Task.FromResult(hist.Contains((99, 30)) && hist.LastOrDefault() == (100, 30));
        });

        // 4. Explicit RequestRedraw from TUI also nudges and restores 100x30.
        while (inner.ResizeHistory.TryDequeue(out _)) { }
        tuiClient.RequestRedraw();

        await WaitUntilAsync(() =>
        {
            var hist = inner.ResizeHistory.ToArray();
            return Task.FromResult(hist.Contains((99, 30)) && hist.LastOrDefault() == (100, 30));
        });

        tuiClient.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    [Fact]
    public async Task BurstOutput_PreservesStrictFifoOrderAcrossSubscribers()
    {
        var pipeName = UniquePipe("fifo-order");
        var factory = new FakeDaemonInnerSessionFactory();

        using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
        var client = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
            Environment.CurrentDirectory, new Dictionary<string, string>(), SessionKey: "pwsh:fifo"));
        var received = new StringBuilder();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OutputReceived += (_, chunk) =>
        {
            lock (received)
            {
                received.Append(chunk);
                if (received.ToString().Contains("<#199>", StringComparison.Ordinal))
                {
                    done.TrySetResult(true);
                }
            }
        };
        client.Start();

        var inner = Assert.Single(factory.CreatedSessions);
        var expected = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            var token = $"<#{i}>";
            expected.Append(token);
            inner.EmitOutput(token);
        }

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string actual;
        lock (received) actual = received.ToString();
        Assert.Contains(expected.ToString(), actual, StringComparison.Ordinal);

        client.Dispose();
        Assert.True(await PylonTerminalDaemonClient.StopDaemonAsync(pipeName));
        await serverTask;
    }

    private sealed class FakeDaemonInnerSessionFactory : IPowerShellSessionFactory
    {
        public int StartDelayMs { get; set; }
        public ConcurrentBag<FakeDaemonInnerSession> CreatedSessions { get; } = [];

        public IPowerShellSession Create(PowerShellSessionOptions options)
        {
            var session = new FakeDaemonInnerSession(options, StartDelayMs);
            CreatedSessions.Add(session);
            return session;
        }
    }

    private sealed class FakeDaemonInnerSession : IPowerShellSession
    {
        private readonly int _startDelayMs;

        public event EventHandler<string>? OutputReceived;
        public event EventHandler<int>? Exited { add { } remove { } }

        public PowerShellSessionOptions Options { get; }
        public bool IsRunning { get; private set; }
        public bool HasActiveChildProcess { get; set; }
        public bool WasDisposed { get; private set; }
        public string ShellDisplayName => "PowerShell 7";
        public ConcurrentQueue<(int Cols, int Rows)> ResizeHistory { get; } = new();
        public ConcurrentQueue<string> Inputs { get; } = new();

        public FakeDaemonInnerSession(PowerShellSessionOptions options, int startDelayMs = 0)
        {
            Options = options;
            _startDelayMs = startDelayMs;
        }

        public void Start()
        {
            if (_startDelayMs > 0)
            {
                Thread.Sleep(_startDelayMs);
            }

            IsRunning = true;
            OutputReceived?.Invoke(this, $"PS {Options.WorkingDirectory}> ");
        }

        public Task SendInputAsync(string data)
        {
            Inputs.Enqueue(data);
            OutputReceived?.Invoke(this, $"ECHO:{data}");
            return Task.CompletedTask;
        }

        public Task SendCommandAsync(string command) => SendInputAsync(command + "\r");
        public void Resize(int cols, int rows) => ResizeHistory.Enqueue((cols, rows));
        public void Restart() => Start();
        public void EmitOutput(string chunk) => OutputReceived?.Invoke(this, chunk);

        public void Dispose()
        {
            WasDisposed = true;
            IsRunning = false;
        }
    }

    private sealed class TrackingDetachSessionFactory : IPowerShellSessionFactory
    {
        public List<TrackingDetachSession> Sessions { get; } = [];

        public IPowerShellSession Create(PowerShellSessionOptions options)
        {
            var session = new TrackingDetachSession();
            Sessions.Add(session);
            return session;
        }
    }

    private sealed class TrackingDetachSession : IPowerShellSession
    {
        public event EventHandler<string>? OutputReceived { add { } remove { } }
        public event EventHandler<int>? Exited { add { } remove { } }

        public bool IsRunning { get; private set; }
        public string ShellDisplayName => "PowerShell";
        public bool WasDetached { get; private set; }
        public bool WasDisposed { get; private set; }

        public void Start() => IsRunning = true;
        public Task SendInputAsync(string data) => Task.CompletedTask;
        public Task SendCommandAsync(string command) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Restart() { }
        public void Detach()
        {
            WasDetached = true;
            IsRunning = false;
        }

        public void Dispose()
        {
            WasDisposed = true;
            IsRunning = false;
        }
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        private readonly object _sync = new();
        public void Invoke(Action action)
        {
            lock (_sync)
            {
                action();
            }
        }
    }

    [Fact]
    public async Task WorkspaceAutomation_OpensANewSession_EvenWhenTheFolderTerminalHasAClient()
    {
        var pipeName = UniquePipe("auto-busy");
        var factory = new FakeDaemonInnerSessionFactory();
        var folder = Directory.CreateTempSubdirectory("pylon-auto-busy-").FullName;
        try
        {
            using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var run = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
            var folderKey = TerminalSessionKey.ForFolder(folder);
            var user = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                folder, new Dictionary<string, string>(), SessionKey: folderKey));
            user.Start();

            var error = await server.StartWorkspaceAutomationAsync(folder, "app", "daily-brief", "claude -p");
            Assert.Null(error);

            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.Equal(2, sessions.Count);
            var automation = Assert.Single(sessions, s => TerminalSessionKey.IsAutomation(s.SessionKey));
            Assert.True(TerminalSessionKey.TryGetAutomationName(automation.SessionKey, out var name));
            Assert.Equal("daily-brief", name);
            Assert.Equal("daily-brief", automation.PaneName);
            Assert.Equal(folderKey, Assert.Single(sessions, s => s.SessionKey == folderKey).SessionKey);

            var userInner = Assert.Single(factory.CreatedSessions, s => s.Options.SessionKey == folderKey);
            Assert.DoesNotContain(userInner.Inputs, input => input.Contains("claude -p", StringComparison.Ordinal));
            var autoInner = Assert.Single(factory.CreatedSessions, s => TerminalSessionKey.IsAutomation(s.Options.SessionKey));
            Assert.Equal("claude -p", autoInner.Options.StartupCommand);

            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await run;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WorkspaceAutomation_DoesNotTypeIntoADetachedFolderSession()
    {
        var pipeName = UniquePipe("auto-detached");
        var factory = new FakeDaemonInnerSessionFactory();
        var folder = Directory.CreateTempSubdirectory("pylon-auto-detached-").FullName;
        try
        {
            using var server = new PylonTerminalDaemonServer(factory, pipeName, idleShutdownDelay: Timeout.InfiniteTimeSpan);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var run = server.RunAsync(cts.Token);
            await WaitForDaemonReadyAsync(pipeName);

            var daemonFactory = new DaemonPowerShellSessionFactory(pipeName, launchDaemon: () => false, fallbackFactory: null);
            var folderKey = TerminalSessionKey.ForFolder(folder);
            var user = (DaemonPowerShellSession)daemonFactory.Create(new PowerShellSessionOptions(
                folder, new Dictionary<string, string>(), SessionKey: folderKey));
            user.Start();
            user.Detach();

            Assert.Null(await server.StartWorkspaceAutomationAsync(folder, "app", "nightly", "codex exec"));

            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(pipeName);
            Assert.Equal(2, sessions.Count);
            Assert.Contains(sessions, s => s.SessionKey == folderKey);
            Assert.Single(sessions, s => TerminalSessionKey.IsAutomation(s.SessionKey));

            var userInner = Assert.Single(factory.CreatedSessions, s => s.Options.SessionKey == folderKey);
            Assert.Empty(userInner.Inputs);
            Assert.DoesNotContain("codex", userInner.Options.StartupCommand ?? string.Empty);

            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await run;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    private sealed class DummyLocalApiInfo : ILocalApiInfo
    {
        public string BaseUrl => string.Empty;
        public string SessionToken => "test-token";
        public bool IsRunning => true;
        public event EventHandler? Ready { add { } remove { } }
    }
}
