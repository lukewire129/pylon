using System.IO.Pipes;
using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Issue #57: daemon pipe commands (attach_or_create, send, kill, stop, hook_enqueue, hook_drain,
/// read, list, note_agent, rename_session) must reject requests with a missing or wrong daemon token.
/// </summary>
public sealed class DaemonCommandTokenAuthTests
{
    [Theory]
    [InlineData("ping")]
    [InlineData("list")]
    [InlineData("attach_or_create")]
    [InlineData("send")]
    [InlineData("read")]
    [InlineData("kill")]
    [InlineData("stop")]
    [InlineData("hook_enqueue")]
    [InlineData("hook_drain")]
    [InlineData("note_agent")]
    [InlineData("rename_session")]
    public async Task DaemonCommand_WithoutOrWithWrongToken_IsRejected(string commandType)
    {
        var pipeName = "pylon-audit-57-" + Guid.NewGuid().ToString("N");
        using var server = new PylonTerminalDaemonServer(
            new PowerShellSessionFactory(),
            pipeName,
            idleShutdownDelay: Timeout.InfiniteTimeSpan,
            orphanIdleShutdownDelay: Timeout.InfiniteTimeSpan);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = server.RunAsync(cts.Token);
        await WaitForDaemonReadyAsync(pipeName);

        try
        {
            var missingResp = await SendRawAsync(pipeName, new DaemonClientMessage(
                commandType,
                SessionKey: "s1",
                Data: "echo pwned",
                Token: null));
            Assert.NotNull(missingResp);
            Assert.Equal("error", missingResp!.Type);
            Assert.Contains("token", missingResp.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var wrongResp = await SendRawAsync(pipeName, new DaemonClientMessage(
                commandType,
                SessionKey: "s1",
                Data: "echo pwned",
                Token: "wrong-daemon-token"));
            Assert.NotNull(wrongResp);
            Assert.Equal("error", wrongResp!.Type);
            Assert.Contains("token", wrongResp.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Even after an unauthenticated "stop" attempt, the daemon must still be alive.
            Assert.False(run.IsCompleted);
            Assert.NotNull(await PylonTerminalDaemonClient.PingAsync(pipeName, timeoutMs: 500));
        }
        finally
        {
            await PylonTerminalDaemonClient.StopDaemonAsync(pipeName);
            await run;
        }
    }

    private static async Task<DaemonServerMessage?> SendRawAsync(string pipeName, DaemonClientMessage msg)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(2000);
        using var writer = new StreamWriter(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
        using var reader = new StreamReader(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, false, 4096, leaveOpen: true);

        await writer.WriteLineAsync(JsonSerializer.Serialize(msg, PylonTerminalDaemonProtocol.JsonOptions));
        var line = await reader.ReadLineAsync();
        return string.IsNullOrWhiteSpace(line)
            ? null
            : JsonSerializer.Deserialize<DaemonServerMessage>(line, PylonTerminalDaemonProtocol.JsonOptions);
    }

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
