using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Workers;

/// <summary>
/// Where running screens that can host cards (the TUI; the desktop app has its own runtime.json) announce their pipe,
/// so `pylon card open` can find them. One small file per process; a file whose process is gone is dropped.
/// </summary>
public static class PylonFrontendRegistry
{
    public static string DefaultDirectory => Path.Combine(PylonPaths.UserRootDirectory, "frontends");

    public static void Write(string? directory, string kind, int pid, string pipeName, string token)
    {
        var dir = directory ?? DefaultDirectory;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(new { kind, pid, pipeName, token });
        File.WriteAllText(FilePath(dir, kind, pid), json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static void Remove(string? directory, string kind, int pid)
    {
        try
        {
            var path = FilePath(directory ?? DefaultDirectory, kind, pid);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort: a stale file is skipped later because its process is gone.
        }
    }

    /// <summary>The pipes of screens that are still running.</summary>
    public static IReadOnlyList<(string PipeName, string Token, int Pid)> Live(string? directory = null)
    {
        var dir = directory ?? DefaultDirectory;
        var live = new List<(string, string, int)>();
        if (!Directory.Exists(dir))
        {
            return live;
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var pipe = root.TryGetProperty("pipeName", out var p) ? p.GetString() : null;
                var token = root.TryGetProperty("token", out var t) ? t.GetString() : null;
                var pid = root.TryGetProperty("pid", out var i) && i.TryGetInt32(out var n) ? n : 0;
                if (string.IsNullOrWhiteSpace(pipe) || string.IsNullOrWhiteSpace(token))
                {
                    continue;
                }

                if (pid <= 0 || !IsRunning(pid))
                {
                    TryDelete(file);
                    continue;
                }

                live.Add((pipe, token, pid));
            }
            catch
            {
                // Unreadable or half-written: ignore this file.
            }
        }

        return live;
    }

    private static string FilePath(string directory, string kind, int pid) => Path.Combine(directory, $"{kind}-{pid}.json");

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}

/// <summary>
/// A named pipe a screen opens so `pylon card open` can ask it for a card. Same line protocol as the desktop app's
/// hook pipe (one JSON request line, one JSON response line, session token), but the handler is the screen's own.
/// </summary>
public sealed class PylonFrontendPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly Func<AgentHookEventRequest, Task<AgentHookEventResponse>> _handler;
    private readonly string _kind;
    private readonly string? _registryDirectory;
    private readonly int _pid = Environment.ProcessId;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public string PipeName { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public PylonFrontendPipeServer(
        Func<AgentHookEventRequest, Task<AgentHookEventResponse>> handler,
        string kind = "tui",
        string? registryDirectory = null,
        string? pipeName = null)
    {
        _handler = handler;
        _kind = kind;
        _registryDirectory = registryDirectory;
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? $"pylon-{kind}-{_pid}" : pipeName.Trim();
    }

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        // Create and arm the first pipe instance synchronously before returning or announcing the pipe,
        // so an immediate ConnectAsync cannot race ThreadPool scheduling under heavy CI load.
        var firstServer = CreateServerStream();
        var firstAccept = firstServer.WaitForConnectionAsync(_cts.Token);
        _loop = Task.Run(() => AcceptLoopAsync(firstServer, firstAccept, _cts.Token));
        try
        {
            PylonFrontendRegistry.Write(_registryDirectory, _kind, _pid, PipeName, Token);
        }
        catch
        {
            // Without the file `pylon card open` simply cannot find this screen.
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        PylonFrontendRegistry.Remove(_registryDirectory, _kind, _pid);
        _cts.Dispose();
    }

    private NamedPipeServerStream CreateServerStream() => NamedPipeSecurity.CreateUserOnlyServer(PipeName);

    private async Task AcceptLoopAsync(
        NamedPipeServerStream? pendingServer,
        Task? pendingAccept,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var server = pendingServer ?? CreateServerStream();
            var accept = pendingAccept;
            pendingServer = null;
            pendingAccept = null;
            try
            {
                await (accept ?? server.WaitForConnectionAsync(stoppingToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    pendingServer = CreateServerStream();
                    pendingAccept = pendingServer.WaitForConnectionAsync(stoppingToken);
                }
                catch
                {
                    if (pendingServer is not null)
                    {
                        await pendingServer.DisposeAsync().ConfigureAwait(false);
                        pendingServer = null;
                    }

                    pendingAccept = null;
                }
            }

            _ = Task.Run(() => HandleClientAsync(server, stoppingToken), CancellationToken.None);
        }

        if (pendingServer is not null)
        {
            try { await pendingServer.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (pendingAccept is not null)
        {
            try { await pendingAccept.ConfigureAwait(false); } catch { }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken stoppingToken)
    {
        await using (server)
        {
            try
            {
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                using var reader = new StreamReader(server, utf8, false, 4096, leaveOpen: true);
                await using var writer = new StreamWriter(server, utf8, 4096, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(stoppingToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var envelope = JsonSerializer.Deserialize<PipeHookEnvelope>(line, JsonOptions);
                AgentHookEventResponse response;
                if (envelope is null || !string.Equals(envelope.Token, Token, StringComparison.Ordinal))
                {
                    response = new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "Invalid session token.");
                }
                else
                {
                    try
                    {
                        response = await _handler(envelope.ToRequest()).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        response = new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"카드를 열지 못했습니다: {ex.Message}");
                    }
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions).AsMemory(), stoppingToken).ConfigureAwait(false);
            }
            catch
            {
                // A client that disconnected or sent garbage is not this screen's problem.
            }
        }
    }
}
