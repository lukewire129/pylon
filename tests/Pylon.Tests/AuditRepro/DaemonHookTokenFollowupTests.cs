using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #64 break-test findings:
/// 1) Pipe squatter before daemon startup blocks daemon bind (FirstPipeInstance) and never receives a token
/// 2) Rogue extra pipe instance while daemon is running never receives the daemon token
/// 3) Secret runtime files get Protected DACL + Medium Integrity Mandatory Label (NRNW) on Windows (0600 on Unix)
/// 4) Hook script daemon fallback resolves profile dir properly, passes HMAC challenge, and updates state.json when GUI is closed
/// </summary>
public sealed class DaemonHookTokenFollowupTests
{
    [Fact]
    public async Task PipeSquatter_BeforeDaemonStart_BlocksBindAndNeverReceivesToken()
    {
        var pipeName = "pylon-pr64-squat-" + Guid.NewGuid().ToString("N");
        var secretToken = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

        using var squatter = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var received = new List<string>();
        using var squatterCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var squatterTask = Task.Run(async () =>
        {
            try
            {
                await squatter.WaitForConnectionAsync(squatterCts.Token);
                using var reader = new StreamReader(squatter, PylonTerminalDaemonProtocol.Utf8NoBom, false, 4096, leaveOpen: true);
                var line = await reader.ReadLineAsync(squatterCts.Token);
                if (line is not null)
                {
                    received.Add(line);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        if (OperatingSystem.IsWindows())
        {
            using var daemon = new PylonTerminalDaemonServer(
                new PowerShellSessionFactory(),
                pipeName,
                idleShutdownDelay: Timeout.InfiniteTimeSpan,
                authToken: secretToken);
            var started = await daemon.RunAsync(squatterCts.Token);
            Assert.False(started);
        }

        // Client with no registered/running daemon must not send any token to the squatter.
        var ping = await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 400);
        Assert.Null(ping);

        squatterCts.Cancel();
        await squatterTask;
        Assert.All(received, line => Assert.DoesNotContain(secretToken, line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RogueExtraPipeInstance_WhileDaemonRunning_NeverReceivesToken()
    {
        var pipeName = "pylon-pr64-rogue-" + Guid.NewGuid().ToString("N");
        var secretToken = "deadbeefcafebabe0123456789abcdefdeadbeefcafebabe0123456789abcdef";

        using var server = new PylonTerminalDaemonServer(
            new PowerShellSessionFactory(),
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
            authToken: secretToken);
        using var daemonCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = server.RunAsync(daemonCts.Token);

        try
        {
            await WaitForDaemonReadyAsync(pipeName);

            // Create a rogue extra server instance on the same pipe name while the real daemon is running.
            using var roguePipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            var rogueReceived = new List<string>();
            using var rogueCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var rogueTask = Task.Run(async () =>
            {
                try
                {
                    await roguePipe.WaitForConnectionAsync(rogueCts.Token);
                    using var reader = new StreamReader(roguePipe, PylonTerminalDaemonProtocol.Utf8NoBom, false, 4096, leaveOpen: true);
                    using var writer = new StreamWriter(roguePipe, PylonTerminalDaemonProtocol.Utf8NoBom, 4096, leaveOpen: true)
                    {
                        AutoFlush = true,
                        NewLine = "\n"
                    };

                    var line1 = await reader.ReadLineAsync(rogueCts.Token);
                    if (line1 is not null)
                    {
                        rogueReceived.Add(line1);
                        // Rogue server cannot compute valid HMAC-SHA256 proof.
                        await writer.WriteLineAsync("""{"type":"auth_proof","data":"0000000000000000"}""");
                        var line2 = await reader.ReadLineAsync(rogueCts.Token);
                        if (line2 is not null)
                        {
                            rogueReceived.Add(line2);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            // Occupy the daemon's currently listening instance briefly so the next client hits the rogue instance.
            using var decoy = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await decoy.ConnectAsync(rogueCts.Token);

            // Client attempts PingAsync; if routed to rogue instance, it must reject the invalid proof without sending secretToken.
            _ = await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 500);

            rogueCts.Cancel();
            await rogueTask;

            foreach (var line in rogueReceived)
            {
                Assert.DoesNotContain(secretToken, line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("\"ping\"", line, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName, timeoutMs: 1000);
            daemonCts.Cancel();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
    }

    [Fact]
    public void WriteProtectedSecretFile_SetsStrictPermissionsAndMediumIntegrityNoReadUp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-pr64-acl-" + Guid.NewGuid().ToString("N"));
        var filePath = Path.Combine(dir, "daemon-runtime.json");
        try
        {
            foreach (var payload in new[] { """{"token":"test-secret-1","pid":1234}""", """{"token":"test-secret-2","pid":5678}""" })
            {
                NamedPipeSecurity.WriteProtectedSecretFile(filePath, payload);
                Assert.True(File.Exists(filePath));
                Assert.Equal(payload, File.ReadAllText(filePath));

                if (OperatingSystem.IsWindows())
                {
                    var acl = new FileInfo(filePath).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                    Assert.True(acl.AreAccessRulesProtected);

                    var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                    var systemSid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
                    var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier))
                        .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                        .ToList();
                    Assert.NotEmpty(rules);
                    foreach (var rule in rules)
                    {
                        Assert.False(rule.IsInherited);
                        Assert.True(
                            rule.IdentityReference.Equals(currentUser) || rule.IdentityReference.Equals(systemSid),
                            $"Unexpected ACL identity '{rule.IdentityReference}'.");
                    }

                    Assert.True(NamedPipeSecurity.TryGetMandatoryLabelSddl(filePath, out var labelSddl));
                    Assert.NotNull(labelSddl);
                    Assert.Contains("ML", labelSddl!, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("NR", labelSddl!, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("NW", labelSddl!, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("ME", labelSddl!, StringComparison.OrdinalIgnoreCase);
                }
                else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    var mode = File.GetUnixFileMode(filePath);
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HookScript_DaemonFallback_UpdatesStateWhenGuiIsClosed()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), "pylon-pr64-hook-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(tempHome, "repo");
        var pylonDir = Path.Combine(tempHome, ".pylon");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(pylonDir);

        var statePath = Path.Combine(pylonDir, "state.json");
        var daemonRtPath = Path.Combine(pylonDir, "daemon-runtime.json");
        var pipeName = "pylon-pr64-hook-" + Guid.NewGuid().ToString("N");
        var daemonToken = "11223344556677889900aabbccddeeff11223344556677889900aabbccddeeff";

        var stateStore = new JsonAppStateStore(statePath);
        stateStore.Save(MakeState(projectDir));

        var installer = new PylonPluginInstallerService(tempHome);
        installer.EnsureHookScript();
        var scriptPath = installer.HookScriptPath;
        var scriptText = File.ReadAllText(scriptPath);

        // Static check: script resolves profileDir via Get-PylonProfileDir and performs auth_challenge before hook_enqueue.
        Assert.Contains("function Get-PylonProfileDir", scriptText);
        Assert.Contains("$daemonProfileDir = Get-PylonProfileDir", scriptText);
        Assert.Contains("auth_challenge", scriptText);
        Assert.Contains("HMACSHA256", scriptText);

        if (!OperatingSystem.IsWindows())
        {
            try { Directory.Delete(tempHome, recursive: true); } catch { }
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var server = new PylonTerminalDaemonServer(
            new PowerShellSessionFactory(),
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan,
            stateFilePath: statePath,
            authToken: daemonToken);

        var runTask = server.RunAsync(cts.Token);
        try
        {
            await WaitForDaemonReadyAsync(pipeName);

            NamedPipeSecurity.WriteProtectedSecretFile(
                daemonRtPath,
                JsonSerializer.Serialize(new
                {
                    pipeName,
                    token = daemonToken,
                    pid = Environment.ProcessId,
                    updatedAt = DateTimeOffset.Now
                }));

            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = projectDir
            };
            foreach (var arg in new[]
                     {
                         "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
                         "-Agent", "claude", "-Event", "prompt_submit"
                     })
            {
                psi.ArgumentList.Add(arg);
            }

            psi.Environment["USERPROFILE"] = tempHome;
            psi.Environment["PYLON_PIPE_NAME"] = "pylon-hooks";
            psi.Environment.Remove("PYLON_API_TOKEN");

            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            var stdoutTask = proc!.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                session_id = "sess-pr64-1",
                cwd = projectDir,
                hook_event_name = "UserPromptSubmit"
            }));
            proc.StandardInput.Close();

            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await proc.WaitForExitAsync(waitCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Assert.True(proc.ExitCode == 0, $"powershell.exe exited with {proc.ExitCode}. stdout='{stdout}' stderr='{stderr}'");

            var updated = stateStore.Load();
            Assert.NotNull(updated);
            var proj = Assert.Single(updated!.Projects);
            Assert.Equal(WorktreeRunStatus.Running, proj.RunStatus);
        }
        finally
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName, timeoutMs: 1000);
            cts.Cancel();
            try { await runTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { Directory.Delete(tempHome, recursive: true); } catch { }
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
            if (await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 250) is not null)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Daemon pipe '{pipeName}' did not become ready.");
    }
}
