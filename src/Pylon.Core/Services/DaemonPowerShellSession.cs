using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Pylon.Core.Automation;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public sealed record DaemonReadResult(
    bool Ok,
    string? Text,
    bool IsRunning,
    string? ActiveAgent,
    string? Error,
    long IdleMs = 0,
    string? AgentStatus = null,
    long OutputSeq = 0);

public sealed record DaemonSendResult(bool Ok, string? Error);

/// <summary>
/// Control-plane helper for querying and controlling a running <see cref="PylonTerminalDaemonServer"/>.
/// </summary>
public static class PylonTerminalDaemonClient
{
    public static async Task<DaemonPingResult?> PingAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 400,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(pipeName, new DaemonClientMessage("ping"), timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        if (resp is null || !string.Equals(resp.Type, "pong", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new DaemonPingResult(
            resp.Pid ?? 0,
            resp.Version ?? string.Empty,
            resp.SessionCount ?? 0);
    }

    public static async Task<IReadOnlyList<DaemonSessionInfo>> ListSessionsAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        return await TryListSessionsAsync(pipeName, timeoutMs, cancellationToken).ConfigureAwait(false)
            ?? Array.Empty<DaemonSessionInfo>();
    }

    /// <summary>
    /// Returns the daemon's session list, or <see langword="null"/> when the daemon is unreachable or timed out.
    /// </summary>
    public static async Task<IReadOnlyList<DaemonSessionInfo>?> TryListSessionsAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(pipeName, new DaemonClientMessage("list"), timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        if (resp?.Sessions is null)
        {
            return null;
        }

        return resp.Sessions;
    }

    public static async Task<AutomationRuntimeSnapshot?> GetAutomationStatusAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 800,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(pipeName, new DaemonClientMessage("automation_status"), timeoutMs, cancellationToken)
            .ConfigureAwait(false);
        if (resp is null || string.IsNullOrWhiteSpace(resp.AutomationJson))
        {
            return new AutomationRuntimeStore().Read();
        }

        try
        {
            return JsonSerializer.Deserialize<AutomationRuntimeSnapshot>(resp.AutomationJson, PylonTerminalDaemonProtocol.JsonOptions);
        }
        catch (JsonException)
        {
            return new AutomationRuntimeStore().Read();
        }
    }

    public static async Task<bool> ResolveAutomationApprovalAsync(
        string key,
        bool accepted,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 2000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("automation_resolve", Key: key, Accepted: accepted),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<AutomationRunResult?> RunAutomationNowAsync(
        string name,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 120_000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("automation_run", Name: name),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);
        if (resp is null || string.IsNullOrWhiteSpace(resp.AutomationJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AutomationRunResult>(resp.AutomationJson, PylonTerminalDaemonProtocol.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<bool> EnsureDaemonRunningAsync(
        bool keepAlive = false,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        CancellationToken cancellationToken = default)
    {
        if (await PingAsync(pipeName, timeoutMs: 250, cancellationToken).ConfigureAwait(false) is not null)
        {
            return true;
        }

        if (!TryLaunchDaemonProcess(keepAlive))
        {
            return false;
        }

        var deadline = Environment.TickCount64 + 4000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            if (await PingAsync(pipeName, timeoutMs: 250, cancellationToken).ConfigureAwait(false) is not null)
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryLaunchDaemonProcess(bool keepAlive = false)
    {
        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            {
                return false;
            }

            var dir = Path.GetDirectoryName(currentExe);
            var daemonExe = currentExe;
            if (!string.Equals(Path.GetFileName(currentExe), "pylon.exe", StringComparison.OrdinalIgnoreCase) && dir is not null)
            {
                var sibling = Path.Combine(dir, "pylon.exe");
                if (File.Exists(sibling))
                {
                    daemonExe = sibling;
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = daemonExe,
                Arguments = keepAlive ? "--daemon --keep-alive" : "--daemon",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            return Process.Start(psi) is not null;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> StopDaemonAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(pipeName, new DaemonClientMessage("stop"), timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> KillSessionAsync(
        string sessionKey,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("kill", SessionKey: sessionKey),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads a session's recent output without attaching to it (plain text unless <paramref name="raw"/>).</summary>
    public static async Task<DaemonReadResult> ReadSessionAsync(
        string sessionKey,
        bool raw = false,
        int maxLines = PylonTerminalDaemonProtocol.DefaultReadMaxLines,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 2000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("read", SessionKey: sessionKey, Raw: raw, MaxLines: maxLines),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        if (resp is null)
        {
            return new DaemonReadResult(false, null, false, null, "Terminal daemon is not reachable.");
        }

        if (!string.Equals(resp.Type, "read", StringComparison.OrdinalIgnoreCase))
        {
            return new DaemonReadResult(false, null, false, null, DescribeFailure(resp));
        }

        return new DaemonReadResult(
            true,
            resp.Data ?? string.Empty,
            resp.IsRunning ?? false,
            resp.ActiveAgent,
            null,
            resp.IdleMs ?? 0,
            resp.AgentStatus,
            resp.OutputSeq ?? 0);
    }

    /// <summary>Types text into a session without attaching; <paramref name="submit"/> appends Enter in the same write.</summary>
    public static async Task<DaemonSendResult> SendToSessionAsync(
        string sessionKey,
        string text,
        bool submit = true,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 2000,
        CancellationToken cancellationToken = default,
        bool? paste = null)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("send", SessionKey: sessionKey, Data: text, Submit: submit, Paste: paste),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        if (resp is null)
        {
            return new DaemonSendResult(false, "Terminal daemon is not reachable.");
        }

        return string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase)
            ? new DaemonSendResult(true, null)
            : new DaemonSendResult(false, DescribeFailure(resp));
    }

    private static string DescribeFailure(DaemonServerMessage resp)
    {
        // The daemon outlives the app, so a freshly updated app can meet a daemon that predates read/send.
        if (resp.Error is { } error && error.StartsWith("Unknown command", StringComparison.OrdinalIgnoreCase))
        {
            return "The running terminal daemon is older than this app (no read/send support). Restart it to upgrade.";
        }

        return resp.Error ?? $"Unexpected daemon response '{resp.Type}'.";
    }

    public static async Task<bool> NoteAgentAsync(
        string sessionKey,
        AgentType agent,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return false;
        }

        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("note_agent", SessionKey: sessionKey.Trim(), Data: agent.ToString()),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> RenameSessionAsync(
        string sessionKey,
        string? paneName,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return false;
        }

        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("rename_session", SessionKey: sessionKey.Trim(), Data: paneName ?? string.Empty),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> EnqueueBufferedHookAsync(
        string rawHookJson,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 500,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawHookJson))
        {
            return false;
        }

        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("hook_enqueue", Data: rawHookJson),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        return resp is not null && string.Equals(resp.Type, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<IReadOnlyList<string>> DrainBufferedHooksAsync(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        int timeoutMs = 1000,
        CancellationToken cancellationToken = default)
    {
        var resp = await SendOneShotAsync(
            pipeName,
            new DaemonClientMessage("hook_drain"),
            timeoutMs,
            cancellationToken).ConfigureAwait(false);

        if (resp?.Hooks is null)
        {
            return Array.Empty<string>();
        }

        return resp.Hooks;
    }

    internal static async Task<bool> AuthenticateServerAsync(
        NamedPipeClientStream pipe,
        StreamWriter writer,
        StreamReader reader,
        string token,
        int? expectedPid,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (expectedPid is > 0 && !NamedPipeSecurity.TryVerifyServerProcessId(pipe, expectedPid.Value))
        {
            return false;
        }

        var nonce = PylonTerminalDaemonToken.GenerateNonce();
        var challengePayload = JsonSerializer.Serialize(
            new DaemonClientMessage("auth_challenge", Data: nonce),
            PylonTerminalDaemonProtocol.JsonOptions);
        await writer.WriteLineAsync(challengePayload.AsMemory(), cancellationToken).ConfigureAwait(false);

        var proofLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(proofLine))
        {
            return false;
        }

        var proofMessage = JsonSerializer.Deserialize<DaemonServerMessage>(proofLine, PylonTerminalDaemonProtocol.JsonOptions);
        if (proofMessage is null ||
            !string.Equals(proofMessage.Type, "auth_proof", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedProof = PylonTerminalDaemonToken.ComputeAuthProof(token, nonce);
        return PylonTerminalDaemonToken.FixedTimeEquals(proofMessage.Data, expectedProof);
    }

    private static async Task<DaemonServerMessage?> SendOneShotAsync(
        string pipeName,
        DaemonClientMessage message,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolved = PylonTerminalDaemonToken.ResolveWithPid(pipeName);
            var hasExplicitToken = !string.IsNullOrWhiteSpace(message.Token);
            var outboundToken = hasExplicitToken ? message.Token!.Trim() : resolved?.Token;
            if (string.IsNullOrWhiteSpace(outboundToken))
            {
                return null;
            }

            int? expectedPid = !hasExplicitToken
                ? resolved?.ExpectedPid
                : (resolved is { } r && PylonTerminalDaemonToken.FixedTimeEquals(outboundToken, r.Token) ? r.ExpectedPid : null);

            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 100, 10_000));

            await pipe.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

            using var writer = new StreamWriter(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };
            using var reader = new StreamReader(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            if (!await AuthenticateServerAsync(pipe, writer, reader, outboundToken, expectedPid, timeoutCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            var outbound = hasExplicitToken ? message : message with { Token = outboundToken };
            var payload = JsonSerializer.Serialize(outbound, PylonTerminalDaemonProtocol.JsonOptions);
            await writer.WriteLineAsync(payload.AsMemory(), timeoutCts.Token).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            return JsonSerializer.Deserialize<DaemonServerMessage>(line, PylonTerminalDaemonProtocol.JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// <see cref="IPowerShellSessionFactory"/> that attaches terminal tabs to the persistent
/// out-of-process <see cref="PylonTerminalDaemonServer"/>, auto-launching it on demand and
/// transparently falling back to an in-process <see cref="PowerShellSession"/> if unavailable.
/// </summary>
public sealed class DaemonPowerShellSessionFactory : IPowerShellSessionFactory
{
    private readonly string _pipeName;
    private readonly Func<bool>? _launchDaemon;
    private readonly IPowerShellSessionFactory? _fallbackFactory;
    private readonly SemaphoreSlim _launchLock = new(1, 1);
    private readonly int _connectTimeoutMs;
    private long _lastLaunchFailedTick;

    public string PipeName => _pipeName;

    public DaemonPowerShellSessionFactory(
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        Func<bool>? launchDaemon = null,
        IPowerShellSessionFactory? fallbackFactory = null,
        int connectTimeoutMs = 3000)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PylonTerminalDaemonProtocol.DefaultPipeName : pipeName.Trim();
        _launchDaemon = launchDaemon ?? LaunchDefaultDaemonProcess;
        _fallbackFactory = fallbackFactory ?? new PowerShellSessionFactory();
        _connectTimeoutMs = Math.Clamp(connectTimeoutMs, 500, 15_000);
    }

    public IPowerShellSession Create(PowerShellSessionOptions options)
    {
        return new DaemonPowerShellSession(
            options,
            _pipeName,
            EnsureDaemonRunningAsync,
            _fallbackFactory);
    }

    private async Task<bool> EnsureDaemonRunningAsync(CancellationToken cancellationToken)
    {
        var ping = await PylonTerminalDaemonClient.PingAsync(_pipeName, timeoutMs: 250, cancellationToken).ConfigureAwait(false);
        if (ping is not null)
        {
            return true;
        }

        await _launchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ping = await PylonTerminalDaemonClient.PingAsync(_pipeName, timeoutMs: 250, cancellationToken).ConfigureAwait(false);
            if (ping is not null)
            {
                return true;
            }

            if (_lastLaunchFailedTick > 0 && Environment.TickCount64 - _lastLaunchFailedTick < 10_000)
            {
                return false;
            }

            if (_launchDaemon is null || !_launchDaemon())
            {
                _lastLaunchFailedTick = Environment.TickCount64;
                return false;
            }

            var deadline = Environment.TickCount64 + _connectTimeoutMs;
            while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                ping = await PylonTerminalDaemonClient.PingAsync(_pipeName, timeoutMs: 250, cancellationToken).ConfigureAwait(false);
                if (ping is not null)
                {
                    _lastLaunchFailedTick = 0;
                    return true;
                }
            }

            _lastLaunchFailedTick = Environment.TickCount64;
            return false;
        }
        finally
        {
            _launchLock.Release();
        }
    }

    private static bool LaunchDefaultDaemonProcess()
    {
        try
        {
            var daemonExe = ResolveDaemonExecutable();
            if (string.IsNullOrWhiteSpace(daemonExe) || !File.Exists(daemonExe))
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = daemonExe,
                Arguments = "--daemon",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            return Process.Start(psi) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveDaemonExecutable()
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            return null;
        }

        // If already running from pylon.exe (CLI), use it directly.
        if (string.Equals(Path.GetFileName(currentExe), "pylon.exe", StringComparison.Ordinal))
        {
            return currentExe;
        }

        // Prefer lightweight pylon.exe over heavy WPF Pylon.exe so the UI binary stays unlocked and uses minimal RAM.
        var dir = Path.GetDirectoryName(currentExe);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var sibling = Path.Combine(dir, "pylon.exe");
            if (File.Exists(sibling) && !string.Equals(sibling, currentExe, StringComparison.OrdinalIgnoreCase))
            {
                return sibling;
            }

            // Bundled subfolder layout: {app}\cli\pylon.exe
            var nestedCli = Path.Combine(dir, "cli", "pylon.exe");
            if (File.Exists(nestedCli))
            {
                return nestedCli;
            }

            // Legacy Inno Setup layout: {app}\app\Pylon.exe -> {app}\cli\pylon.exe
            var installedCli = Path.GetFullPath(Path.Combine(dir, "..", "cli", "pylon.exe"));
            if (File.Exists(installedCli))
            {
                return installedCli;
            }

            // Dev repo layout: src/Pylon/bin/{Debug|Release}/net10.0-windows/Pylon.exe -> src/Pylon.Cli/bin/{Debug|Release}/net10.0/pylon.exe
            // Checked before global Velopack install so local dev builds never accidentally spawn an installed older daemon.
            foreach (var cfg in new[] { "Debug", "Release" })
            {
                var devCli = Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "Pylon.Cli", "bin", cfg, "net10.0", "pylon.exe"));
                if (File.Exists(devCli))
                {
                    return devCli;
                }
            }

            // Installed Velopack CLI layout: %LocalAppData%\PylonCli\current\pylon.exe
            var velopackCli = PylonUpdateConfig.FindInstalledCliExecutable();
            if (!string.IsNullOrWhiteSpace(velopackCli))
            {
                return velopackCli;
            }
        }

        return currentExe;
    }
}

/// <summary>
/// <see cref="IPowerShellSession"/> client backed by <see cref="PylonTerminalDaemonServer"/>.
/// <see cref="Detach"/> disconnects without terminating the ConPTY session (used on UI shutdown),
/// while <see cref="Dispose"/> kills the daemon session (used when closing a terminal tab).
/// </summary>
public sealed class DaemonPowerShellSession : IPowerShellSession
{
    private readonly PowerShellSessionOptions _options;
    private readonly string _pipeName;
    private readonly Func<CancellationToken, Task<bool>> _ensureDaemonRunning;
    private readonly IPowerShellSessionFactory? _fallbackFactory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _sync = new();

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private StreamReader? _reader;
    private CancellationTokenSource? _readCts;
    private ManualResetEventSlim? _readLoopEnded;
    private IPowerShellSession? _fallbackSession;
    private volatile bool _isRunning;
    private bool _closed;
    private bool _terminateOnClose;
    // Latest size asked for through Resize(). A resize that arrives before the daemon attach finishes has no pipe to
    // go through, so it is kept here and sent as soon as the pipe is up (first load: the view reports its real size
    // long before the daemon connection is ready).
    private int _requestedCols;
    private int _requestedRows;

    public event EventHandler<string>? OutputReceived;
    public event EventHandler<int>? Exited;
    /// <summary>Raised when the daemon changes the effective ConPTY size shared across attached clients.</summary>
    public event EventHandler<(int Cols, int Rows)>? EffectiveSizeChanged;

    public bool IsRunning => _fallbackSession is not null ? _fallbackSession.IsRunning : _isRunning;
    public bool HasActiveChildProcess => _fallbackSession?.HasActiveChildProcess ?? false;
    public string ShellDisplayName { get; private set; } = "PowerShell";
    public bool WasReattached { get; private set; }
    public string? InitialActiveAgent { get; private set; }
    /// <summary>PTY size the attach replay was laid out for. 0 when the daemon did not report one.</summary>
    public int SnapshotCols { get; private set; }
    /// <summary>PTY size the attach replay was laid out for. 0 when the daemon did not report one.</summary>
    public int SnapshotRows { get; private set; }
    /// <summary>Current effective ConPTY size reported by the daemon (may be smaller than requested when mirrored).</summary>
    public int EffectiveCols { get; private set; }
    /// <summary>Current effective ConPTY size reported by the daemon (may be smaller than requested when mirrored).</summary>
    public int EffectiveRows { get; private set; }
    public string SessionKey { get; }
    public string PipeName => _pipeName;

    public DaemonPowerShellSession(
        PowerShellSessionOptions options,
        string pipeName,
        Func<CancellationToken, Task<bool>> ensureDaemonRunning,
        IPowerShellSessionFactory? fallbackFactory = null)
    {
        _options = options;
        _pipeName = pipeName;
        _ensureDaemonRunning = ensureDaemonRunning;
        _fallbackFactory = fallbackFactory;
        SessionKey = string.IsNullOrWhiteSpace(options.SessionKey)
            ? $"term:{Guid.NewGuid():N}"
            : options.SessionKey.Trim();
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_closed || _isRunning || _fallbackSession is not null)
            {
                return;
            }
        }

        NamedPipeClientStream? pipe = null;
        StreamWriter? writer = null;
        StreamReader? reader = null;
        try
        {
            var ready = _ensureDaemonRunning(CancellationToken.None).GetAwaiter().GetResult();
            if (!ready)
            {
                StartFallbackSession();
                return;
            }

            var resolved = PylonTerminalDaemonToken.ResolveWithPid(_pipeName);
            if (resolved is null)
            {
                StartFallbackSession();
                return;
            }

            pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(3000);

            writer = new StreamWriter(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };
            reader = new StreamReader(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            using (var authCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(3000)))
            {
                var verified = PylonTerminalDaemonClient
                    .AuthenticateServerAsync(pipe, writer, reader, resolved.Value.Token, resolved.Value.ExpectedPid, authCts.Token)
                    .GetAwaiter()
                    .GetResult();
                if (!verified)
                {
                    DisposeTransientPipe(reader, writer, pipe);
                    reader = null;
                    writer = null;
                    pipe = null;
                    StartFallbackSession();
                    return;
                }
            }

            var attachReq = new DaemonClientMessage(
                "attach_or_create",
                SessionKey: SessionKey,
                WorkingDirectory: _options.WorkingDirectory,
                EnvironmentVariables: new Dictionary<string, string>(_options.EnvironmentVariables, StringComparer.OrdinalIgnoreCase),
                StartupCommand: _options.StartupCommand,
                // Without a measured size, send none: the daemon then leaves an already running session's
                // ConPTY at its size instead of bouncing it to a default the view will undo a moment later
                // (the agent would redraw at the default width and that frame would land garbled in xterm).
                Cols: InitialSizeOrNull(_options.InitialCols, _requestedCols),
                Rows: InitialSizeOrNull(_options.InitialRows, _requestedRows),
                Replace: _options.ReplaceExisting ? true : null,
                Token: resolved.Value.Token);

            writer.WriteLine(JsonSerializer.Serialize(attachReq, PylonTerminalDaemonProtocol.JsonOptions));

            var responseLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                DisposeTransientPipe(reader, writer, pipe);
                reader = null;
                writer = null;
                pipe = null;
                StartFallbackSession();
                return;
            }

            var response = JsonSerializer.Deserialize<DaemonServerMessage>(responseLine, PylonTerminalDaemonProtocol.JsonOptions);
            if (response is null || !string.Equals(response.Type, "attached", StringComparison.OrdinalIgnoreCase))
            {
                DisposeTransientPipe(reader, writer, pipe);
                reader = null;
                writer = null;
                pipe = null;
                StartFallbackSession();
                return;
            }

            StreamReader? activeReader = null;
            CancellationToken readToken = default;
            ManualResetEventSlim? readLoopEnded = null;
            var closedDuringStart = false;
            var terminateDuringStart = false;
            lock (_sync)
            {
                if (_closed)
                {
                    closedDuringStart = true;
                    terminateDuringStart = _terminateOnClose;
                }
                else
                {
                    _pipe = pipe;
                    _writer = writer;
                    _reader = reader;
                    activeReader = reader;
                    pipe = null;
                    writer = null;
                    reader = null;
                    _readCts = new CancellationTokenSource();
                    readToken = _readCts.Token;
                    readLoopEnded = new ManualResetEventSlim(initialState: false);
                    _readLoopEnded = readLoopEnded;
                    _isRunning = response.IsRunning ?? true;
                    WasReattached = response.Reattached ?? false;
                    InitialActiveAgent = response.ActiveAgent;
                    SnapshotCols = response.Cols ?? 0;
                    SnapshotRows = response.Rows ?? 0;
                    EffectiveCols = response.EffectiveCols is > 0 ? response.EffectiveCols.Value : SnapshotCols;
                    EffectiveRows = response.EffectiveRows is > 0 ? response.EffectiveRows.Value : SnapshotRows;
                    if (!string.IsNullOrWhiteSpace(response.ShellDisplayName))
                    {
                        ShellDisplayName = response.ShellDisplayName;
                    }
                }
            }

            if (closedDuringStart)
            {
                if (terminateDuringStart && writer is not null && reader is not null && pipe is { IsConnected: true })
                {
                    try
                    {
                        var killJson = JsonSerializer.Serialize(new DaemonClientMessage("kill", SessionKey: SessionKey), PylonTerminalDaemonProtocol.JsonOptions);
                        writer.WriteLine(killJson);
                        writer.Flush();
                        using var waitCts = new CancellationTokenSource(500);
                        while (reader.ReadLineAsync(waitCts.Token).GetAwaiter().GetResult() is not null)
                        {
                        }
                    }
                    catch
                    {
                        // Best-effort kill if closed before Start completed.
                    }
                }

                DisposeTransientPipe(reader, writer, pipe);
                reader = null;
                writer = null;
                pipe = null;
                return;
            }

            if (!string.IsNullOrEmpty(response.Replay))
            {
                OutputReceived?.Invoke(this, response.Replay);
            }

            _ = Task.Run(() => ReadLoopAsync(activeReader!, readLoopEnded!, readToken), CancellationToken.None);

            int pendingCols;
            int pendingRows;
            lock (_sync)
            {
                pendingCols = _requestedCols;
                pendingRows = _requestedRows;
            }

            if (pendingCols > 0 && pendingRows > 0)
            {
                _ = SendDaemonMessageAsync(new DaemonClientMessage("resize", SessionKey: SessionKey, Cols: pendingCols, Rows: pendingRows));
            }
        }
        catch
        {
            DisposeTransientPipe(reader, writer, pipe);
            StartFallbackSession();
        }
    }

    // A size the view already measured wins over the one given at creation; 0 means neither is known.
    private static int? InitialSizeOrNull(int initial, int requested) =>
        requested > 0 ? requested : initial > 0 ? initial : null;

    private static void DisposeTransientPipe(StreamReader? reader, StreamWriter? writer, NamedPipeClientStream? pipe)
    {
        try { reader?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        try { pipe?.Dispose(); } catch { }
    }

    public async Task SendInputAsync(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        if (_fallbackSession is not null)
        {
            await _fallbackSession.SendInputAsync(data).ConfigureAwait(false);
            return;
        }

        await SendDaemonMessageAsync(new DaemonClientMessage("input", SessionKey: SessionKey, Data: data))
            .ConfigureAwait(false);
    }

    public Task SendCommandAsync(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return Task.CompletedTask;
        }

        if (_fallbackSession is not null)
        {
            return _fallbackSession.SendCommandAsync(command);
        }

        return SendInputAsync(command.TrimEnd('\r', '\n') + "\r");
    }

    public void Resize(int cols, int rows)
    {
        if (cols > 0 && rows > 0)
        {
            lock (_sync)
            {
                _requestedCols = cols;
                _requestedRows = rows;
            }
        }

        if (_fallbackSession is not null)
        {
            _fallbackSession.Resize(cols, rows);
            return;
        }

        _ = SendDaemonMessageAsync(new DaemonClientMessage("resize", SessionKey: SessionKey, Cols: cols, Rows: rows));
    }

    public void RequestRedraw()
    {
        if (_fallbackSession is not null)
        {
            return;
        }

        _ = SendDaemonMessageAsync(new DaemonClientMessage("redraw", SessionKey: SessionKey));
    }

    public void Restart()
    {
        if (_fallbackSession is not null)
        {
            _fallbackSession.Restart();
            return;
        }

        _ = SendDaemonMessageAsync(new DaemonClientMessage("restart", SessionKey: SessionKey));
    }

    public void Detach()
    {
        CloseClient(terminateRemoteSession: false);
    }

    public void Dispose()
    {
        CloseClient(terminateRemoteSession: true);
    }

    private void CloseClient(bool terminateRemoteSession)
    {
        NamedPipeClientStream? pipe;
        StreamWriter? writer;
        CancellationTokenSource? readCts;
        ManualResetEventSlim? readLoopEnded;
        IPowerShellSession? fallback;

        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _terminateOnClose = terminateRemoteSession;
            _isRunning = false;
            pipe = _pipe;
            writer = _writer;
            readCts = _readCts;
            readLoopEnded = _readLoopEnded;
            fallback = _fallbackSession;

            _pipe = null;
            _writer = null;
            _reader = null;
            _readCts = null;
            _readLoopEnded = null;
            _fallbackSession = null;
        }

        if (fallback is not null)
        {
            fallback.OutputReceived -= OnFallbackOutput;
            fallback.Exited -= OnFallbackExited;
            fallback.Dispose();
            return;
        }

        if (writer is not null && pipe is { IsConnected: true })
        {
            var acquired = false;
            try
            {
                acquired = _writeLock.Wait(terminateRemoteSession ? 500 : 200);
                if (acquired && pipe.IsConnected)
                {
                    var cmd = terminateRemoteSession ? "kill" : "detach";
                    var json = JsonSerializer.Serialize(new DaemonClientMessage(cmd, SessionKey: SessionKey), PylonTerminalDaemonProtocol.JsonOptions);
                    writer.WriteLine(json);
                    writer.Flush();
                }
            }
            catch
            {
                // Best-effort control message before closing pipe.
            }
            finally
            {
                if (acquired)
                {
                    try { _writeLock.Release(); } catch { }
                }
            }

            // Wait briefly for the daemon to finish KillSession and close its end of the pipe
            // before we tear down the client handle; otherwise the daemon can see a broken pipe
            // and merely detach the session instead of killing it.
            if (terminateRemoteSession && readLoopEnded is not null)
            {
                try { readLoopEnded.Wait(500); } catch { }
            }
        }

        try { readCts?.Cancel(); } catch { }
        try { readCts?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        try { pipe?.Dispose(); } catch { }
    }

    private async Task SendDaemonMessageAsync(DaemonClientMessage message)
    {
        StreamWriter? writer;
        NamedPipeClientStream? pipe;
        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            writer = _writer;
            pipe = _pipe;
        }

        if (writer is null || pipe is null || !pipe.IsConnected)
        {
            return;
        }

        var json = JsonSerializer.Serialize(message, PylonTerminalDaemonProtocol.JsonOptions);
        try
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_closed && pipe.IsConnected)
                {
                    await writer.WriteLineAsync(json).ConfigureAwait(false);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // Pipe closed concurrently.
        }
    }

    private async Task ReadLoopAsync(StreamReader reader, ManualResetEventSlim readLoopEnded, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                DaemonServerMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<DaemonServerMessage>(line, PylonTerminalDaemonProtocol.JsonOptions);
                }
                catch
                {
                    continue;
                }

                if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
                {
                    continue;
                }

                switch (msg.Type.Trim().ToLowerInvariant())
                {
                    case "output":
                        if (!string.IsNullOrEmpty(msg.Data))
                        {
                            OutputReceived?.Invoke(this, msg.Data);
                        }
                        break;

                    case "resized":
                        if (msg.Cols is > 0 && msg.Rows is > 0)
                        {
                            EffectiveCols = msg.Cols.Value;
                            EffectiveRows = msg.Rows.Value;
                            EffectiveSizeChanged?.Invoke(this, (msg.Cols.Value, msg.Rows.Value));
                        }
                        break;

                    case "exited":
                        _isRunning = false;
                        Exited?.Invoke(this, msg.ExitCode ?? 0);
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on detach/dispose.
        }
        catch
        {
            // Pipe disconnected.
        }
        finally
        {
            readLoopEnded.Set();
        }
    }

    private void StartFallbackSession()
    {
        if (_fallbackFactory is null)
        {
            throw new InvalidOperationException("Pylon terminal daemon is unavailable and no fallback factory is configured.");
        }

        IPowerShellSession fallback;
        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            fallback = _fallbackFactory.Create(_options);
            fallback.OutputReceived += OnFallbackOutput;
            fallback.Exited += OnFallbackExited;
            _fallbackSession = fallback;
        }

        fallback.Start();
        ShellDisplayName = fallback.ShellDisplayName;

        int fallbackCols;
        int fallbackRows;
        lock (_sync)
        {
            fallbackCols = _requestedCols;
            fallbackRows = _requestedRows;
        }

        if (fallbackCols > 0 && fallbackRows > 0)
        {
            fallback.Resize(fallbackCols, fallbackRows);
        }
    }

    private void OnFallbackOutput(object? sender, string chunk) => OutputReceived?.Invoke(this, chunk);
    private void OnFallbackExited(object? sender, int exitCode) => Exited?.Invoke(this, exitCode);
}
