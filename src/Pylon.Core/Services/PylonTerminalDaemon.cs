using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Scratch;
using Pylon.Core.Terminal;

namespace Pylon.Core.Services;

public static class PylonTerminalDaemonProtocol
{
    public const string DefaultPipeName = "pylon-pty-daemon";
    // 1.1: one-shot "read" / "send" commands so another process (an agent) can look at / type into a session
    // without attaching (attaching would join the resize negotiation and the client count).
    public const string ProtocolVersion = "1.1";
    public const int DefaultReadMaxLines = 200;
    public const int MaxReadMaxLines = 5000;
    public const int DefaultReplayBufferChars = 131_072;

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string GetMutexName(string pipeName)
    {
        var sb = new StringBuilder("Local\\PylonPtyDaemon_");
        foreach (var ch in pipeName)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return sb.ToString();
    }
}

internal static class PylonTerminalDaemonToken
{
    internal readonly record struct ResolvedToken(string Token, int? ExpectedPid);

    private static readonly ConcurrentDictionary<string, ResolvedToken> InProcessTokens = new(StringComparer.OrdinalIgnoreCase);

    public static string Generate() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string GenerateNonce() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string ComputeAuthProof(string token, string nonce)
    {
        var keyBytes = Encoding.UTF8.GetBytes(token);
        var msgBytes = Encoding.UTF8.GetBytes("pylon-daemon-auth:" + nonce);
        return Convert.ToHexString(HMACSHA256.HashData(keyBytes, msgBytes)).ToLowerInvariant();
    }

    public static void Register(string pipeName, string token, int? pid = null)
    {
        if (!string.IsNullOrWhiteSpace(pipeName) && !string.IsNullOrWhiteSpace(token))
        {
            InProcessTokens[pipeName.Trim()] = new ResolvedToken(token, pid ?? Environment.ProcessId);
        }
    }

    public static void Unregister(string pipeName, string token)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return;
        }

        var key = pipeName.Trim();
        if (InProcessTokens.TryGetValue(key, out var current) && FixedTimeEquals(current.Token, token))
        {
            InProcessTokens.TryRemove(key, out _);
        }
    }

    public static string? Resolve(string pipeName) => ResolveWithPid(pipeName)?.Token;

    public static ResolvedToken? ResolveWithPid(string pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            return null;
        }

        var key = pipeName.Trim();
        if (InProcessTokens.TryGetValue(key, out var inProc))
        {
            return inProc;
        }

        if (string.Equals(key, PylonTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
        {
            return TryReadTokenAndPidFromFile(PylonPaths.DaemonRuntimeInfoFilePath);
        }

        return null;
    }

    public static string? TryReadTokenFromFile(string path) => TryReadTokenAndPidFromFile(path)?.Token;

    public static ResolvedToken? TryReadTokenAndPidFromFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? token = null;
            int? pid = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "token", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    var value = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        token = value.Trim();
                    }
                }
                else if (string.Equals(prop.Name, "pid", StringComparison.OrdinalIgnoreCase) &&
                         prop.Value.ValueKind == JsonValueKind.Number &&
                         prop.Value.TryGetInt32(out var parsedPid) &&
                         parsedPid > 0)
                {
                    pid = parsedPid;
                }
            }

            return token is not null ? new ResolvedToken(token, pid) : null;
        }
        catch
        {
            // Best-effort token discovery.
        }

        return null;
    }

    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}

public sealed record DaemonSessionInfo(
    string SessionKey,
    string WorkingDirectory,
    bool IsRunning,
    string ShellDisplayName,
    int ClientCount,
    DateTimeOffset CreatedAt,
    // Agent currently running in this session ("Claude"/"Codex"/"Agy"), from its terminal title.
    // Lets every client (WPF, TUI) list the same live agents regardless of who opened the terminal.
    string? ActiveAgent = null,
    // Lifecycle status for the running agent ("idle"/"working"/"blocked"/"done"/"unknown"), when known.
    string? AgentStatus = null,
    // Human-friendly workspace name (pinned scratch pad name, worktree name, or project name), when known.
    string? DisplayName = null,
    // True when the shell currently owns a running child process (dev server, watcher, agent CLI, etc.).
    bool HasActiveChildProcess = false,
    // Optional user-assigned pane alias within a workspace (e.g. "review", "api"), addressable as "project/pane".
    string? PaneName = null);

public sealed record DaemonPingResult(
    int Pid,
    string Version,
    int SessionCount);

public sealed record DaemonClientMessage(
    string Type,
    string? SessionKey = null,
    string? WorkingDirectory = null,
    Dictionary<string, string>? EnvironmentVariables = null,
    string? StartupCommand = null,
    int? Cols = null,
    int? Rows = null,
    string? Data = null,
    // "read": raw=true returns the untouched replay buffer (escape sequences included); maxLines trims the plain text.
    bool? Raw = null,
    int? MaxLines = null,
    // "send": append Enter after Data, as one write. Paste wraps Data in bracketed-paste markers so a
    // multi-line message arrives as one paste instead of one submitted line per newline. Left unset it is
    // chosen by the daemon: pasted when an agent runs in the session, typed otherwise (see the "send" case).
    bool? Submit = null,
    bool? Paste = null,
    // "attach_or_create": end a session already running under SessionKey and create a new one (terminal restart).
    bool? Replace = null,
    string? BotFolder = null,
    string? Name = null,
    string? Key = null,
    bool? Accepted = null,
    string? Token = null);

public sealed record DaemonServerMessage(
    string Type,
    string? SessionKey = null,
    bool? Reattached = null,
    bool? IsRunning = null,
    string? ShellDisplayName = null,
    string? Replay = null,
    string? Data = null,
    int? ExitCode = null,
    int? Pid = null,
    string? Version = null,
    int? SessionCount = null,
    List<DaemonSessionInfo>? Sessions = null,
    List<string>? Hooks = null,
    string? Error = null,
    string? ActiveAgent = null,
    // "read": milliseconds since the session last produced output or received input (drives `pylon agent wait`).
    long? IdleMs = null,
    // "read": lifecycle status ("idle"/"working"/"blocked"/"done"/"unknown") and monotonic output counter.
    string? AgentStatus = null,
    long? OutputSeq = null,
    // "attached": the size the screen snapshot in Replay is laid out for (the PTY's size).
    int? Cols = null,
    int? Rows = null,
    // "attached": effective PTY size after registering this subscriber (may differ from Cols/Rows when
    // the new subscriber changed the multi-client minimum size).
    int? EffectiveCols = null,
    int? EffectiveRows = null,
    string? AutomationJson = null);

/// <summary>
/// Out-of-process ConPTY terminal daemon over Windows Named Pipes (NDJSON).
/// Keeps terminal sessions alive across UI restarts, supports multi-client mirroring,
/// enforces single-instance via OS mutex, and auto-exits when idle with zero active sessions.
/// </summary>
public sealed class PylonTerminalDaemonServer : IDisposable
{
    private const int MaxBufferedHooks = 500;
    private readonly IPowerShellSessionFactory _sessionFactory;
    private readonly string _pipeName;
    private readonly string _authToken;
    private readonly string? _daemonRuntimeFilePath;
    private readonly TimeSpan _idleShutdownDelay;
    private readonly TimeSpan? _explicitOrphanIdleShutdownDelay;
    private readonly int _replayBufferMaxChars;
    private readonly JsonAppStateStore? _stateStore;
    private readonly bool _keepAlive;
    private readonly bool _hostAutomations;
    private AutomationBackgroundHost? _automationHost;
    private readonly ConcurrentDictionary<string, ManagedDaemonSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionKeyLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _bufferedHooks = new();
    private readonly ConcurrentDictionary<string, bool> _runningHookTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _idleSync = new();

    private CancellationTokenSource? _shutdownCts;
    private CancellationTokenSource? _idleTimerCts;
    private CancellationTokenSource? _orphanTimerCts;
    private bool _disposed;

    public string PipeName => _pipeName;
    public string AuthToken => _authToken;
    public int ActiveSessionCount => _sessions.Count;
    public int TotalClientCount => _sessions.Values.Sum(s => s.ClientCount);

    public PylonTerminalDaemonServer(
        IPowerShellSessionFactory? sessionFactory = null,
        string pipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        TimeSpan? idleShutdownDelay = null,
        int replayBufferMaxChars = PylonTerminalDaemonProtocol.DefaultReplayBufferChars,
        TimeSpan? orphanIdleShutdownDelay = null,
        string? stateFilePath = null,
        bool keepAlive = false,
        bool? hostAutomations = null,
        string? authToken = null)
    {
        _sessionFactory = sessionFactory ?? new PowerShellSessionFactory();
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PylonTerminalDaemonProtocol.DefaultPipeName : pipeName.Trim();
        _authToken = string.IsNullOrWhiteSpace(authToken) ? PylonTerminalDaemonToken.Generate() : authToken.Trim();
        _daemonRuntimeFilePath = string.Equals(_pipeName, PylonTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase)
            ? PylonPaths.DaemonRuntimeInfoFilePath
            : null;
        _idleShutdownDelay = idleShutdownDelay ?? TimeSpan.FromSeconds(30);
        _explicitOrphanIdleShutdownDelay = orphanIdleShutdownDelay;
        _replayBufferMaxChars = Math.Clamp(replayBufferMaxChars, 4096, 2_097_152);
        _keepAlive = keepAlive;
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            _stateStore = new JsonAppStateStore(stateFilePath);
        }
        else if (string.Equals(_pipeName, PylonTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
        {
            _stateStore = new JsonAppStateStore();
        }

        // Isolated test pipes stay terminal-only. The real daemon is the single owner of automation scheduling.
        _hostAutomations = hostAutomations ?? string.Equals(_pipeName, PylonTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Runs the daemon accept loop until stopped, cancelled, or idle-shutdown fires.
    /// Returns false immediately if another daemon instance already holds the mutex.
    /// </summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken = default)
    {
        using var mutex = new Mutex(initiallyOwned: true, PylonTerminalDaemonProtocol.GetMutexName(_pipeName), out var createdNew);
        if (!createdNew)
        {
            return false;
        }

        var firstOptions = OperatingSystem.IsWindows()
            ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance
            : PipeOptions.Asynchronous;
        NamedPipeServerStream? firstPipe;
        try
        {
            firstPipe = NamedPipeSecurity.CreateUserOnlyServer(_pipeName, options: firstOptions);
        }
        catch
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released on another thread.
            }

            return false;
        }

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _shutdownCts.Token;

        PylonTerminalDaemonToken.Register(_pipeName, _authToken, Environment.ProcessId);
        WriteDaemonRuntimeInfoIfEnabled();
        StartAutomationHost();
        ResetIdleShutdownTimerIfEmpty();

        try
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    if (firstPipe is not null)
                    {
                        pipe = firstPipe;
                        firstPipe = null;
                    }
                    else
                    {
                        pipe = NamedPipeSecurity.CreateUserOnlyServer(_pipeName);
                    }

                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    var connectedPipe = pipe;
                    pipe = null;

                    _ = Task.Run(() => HandleClientAsync(connectedPipe, token), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    break;
                }
                catch
                {
                    pipe?.Dispose();
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during clean shutdown.
        }
        finally
        {
            firstPipe?.Dispose();
            CancelIdleTimer();
            StopAutomationHost();
            DisposeAllSessions();
            DeleteDaemonRuntimeInfoIfEnabled();
            PylonTerminalDaemonToken.Unregister(_pipeName, _authToken);
            try
            {
                mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released on another thread.
            }
        }

        return true;
    }

    private void WriteDaemonRuntimeInfoIfEnabled()
    {
        if (string.IsNullOrWhiteSpace(_daemonRuntimeFilePath))
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(new
            {
                pipeName = _pipeName,
                token = _authToken,
                pid = Environment.ProcessId,
                updatedAt = DateTimeOffset.Now
            });
            NamedPipeSecurity.WriteProtectedSecretFile(_daemonRuntimeFilePath, json);
        }
        catch
        {
            // Best-effort runtime discovery file.
        }
    }

    private void DeleteDaemonRuntimeInfoIfEnabled()
    {
        if (string.IsNullOrWhiteSpace(_daemonRuntimeFilePath))
        {
            return;
        }

        try
        {
            if (!File.Exists(_daemonRuntimeFilePath))
            {
                return;
            }

            var fileToken = PylonTerminalDaemonToken.TryReadTokenFromFile(_daemonRuntimeFilePath);
            if (!PylonTerminalDaemonToken.FixedTimeEquals(fileToken, _authToken))
            {
                return;
            }

            File.Delete(_daemonRuntimeFilePath);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private bool IsValidDaemonToken(string? candidateToken) =>
        PylonTerminalDaemonToken.FixedTimeEquals(candidateToken, _authToken);

    private bool IsAuthenticatedHookPayload(string rawHookJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawHookJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? hookToken = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "token", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    hookToken = prop.Value.GetString();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(hookToken))
            {
                return false;
            }

            if (PylonTerminalDaemonToken.FixedTimeEquals(hookToken, _authToken))
            {
                return true;
            }

            var guiRuntimePath = ResolveGuiRuntimePath();
            var guiToken = string.IsNullOrWhiteSpace(guiRuntimePath)
                ? null
                : PylonTerminalDaemonToken.TryReadTokenFromFile(guiRuntimePath);
            return PylonTerminalDaemonToken.FixedTimeEquals(hookToken, guiToken);
        }
        catch
        {
            return false;
        }
    }

    private string? ResolveGuiRuntimePath()
    {
        if (_stateStore is not null)
        {
            var dir = Path.GetDirectoryName(_stateStore.StateFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return Path.Combine(dir, "runtime.json");
            }
        }

        return string.Equals(_pipeName, PylonTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase)
            ? PylonPaths.RuntimeInfoFilePath
            : null;
    }

    public void RequestStop()
    {
        try
        {
            _shutdownCts?.Cancel();
        }
        catch
        {
            // Ignore if already disposed.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RequestStop();
        CancelIdleTimer();
        StopAutomationHost();
        DisposeAllSessions();
        _shutdownCts?.Dispose();
    }

    private bool ShouldKeepAlive() => _keepAlive || _automationHost?.ShouldStayResident == true;

    private void StartAutomationHost()
    {
        if (!_hostAutomations)
        {
            return;
        }

        var statePath = _stateStore?.StateFilePath;
        _automationHost = new AutomationBackgroundHost(statePath, keepAlive: _keepAlive);
        _automationHost.Terminal = new DaemonAutomationTerminal(StartWorkspaceAutomationAsync);
        _automationHost.TryStart();
        CancelIdleTimer();
    }

    private void StopAutomationHost()
    {
        _automationHost?.Dispose();
        _automationHost = null;
    }

    private string SerializeAutomationStatus()
    {
        var snapshot = _automationHost?.ReadSnapshot()
            ?? new AutomationRuntimeStore().Read();
        return JsonSerializer.Serialize(snapshot, PylonTerminalDaemonProtocol.JsonOptions);
    }

    /// <summary>
    /// Opens a new daemon session for this automation run. Existing folder terminals, attached or detached,
    /// are left alone: the command starts only in the new session.
    /// </summary>
    public async Task<string?> StartWorkspaceAutomationAsync(
        string workingDirectory,
        string displayName,
        string automationName,
        string launchCommand,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(workingDirectory))
        {
            return $"작업공간 폴더가 없습니다: {workingDirectory}";
        }

        var sessionKey = TerminalSessionKey.ForAutomation(workingDirectory, automationName, Guid.NewGuid().ToString("N")[..8]);
        var (session, _) = await GetOrCreateSessionAsync(
            sessionKey,
            new DaemonClientMessage("attach_or_create", SessionKey: sessionKey, WorkingDirectory: workingDirectory, StartupCommand: launchCommand),
            replace: false,
            cancellationToken).ConfigureAwait(false);
        session.SetPaneName(string.IsNullOrWhiteSpace(automationName) ? displayName : automationName);
        return null;
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        using var pipeScope = pipe;
        using var reader = new StreamReader(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, PylonTerminalDaemonProtocol.Utf8NoBom, bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
        var writeLock = new SemaphoreSlim(1, 1);

        ManagedDaemonSession? attachedSession = null;
        DaemonClientSubscriber? subscriber = null;

        try
        {
            var firstLine = await reader.ReadLineAsync(serverToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                return;
            }

            var initial = JsonSerializer.Deserialize<DaemonClientMessage>(firstLine, PylonTerminalDaemonProtocol.JsonOptions);
            if (initial is null || string.IsNullOrWhiteSpace(initial.Type))
            {
                await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Invalid request."), serverToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(initial.Type.Trim(), "auth_challenge", StringComparison.OrdinalIgnoreCase))
            {
                var nonce = initial.Data?.Trim();
                if (string.IsNullOrEmpty(nonce) || nonce.Length > 128)
                {
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Invalid auth challenge."), serverToken).ConfigureAwait(false);
                    return;
                }

                var proof = PylonTerminalDaemonToken.ComputeAuthProof(_authToken, nonce);
                await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("auth_proof", Data: proof), serverToken).ConfigureAwait(false);

                var nextLine = await reader.ReadLineAsync(serverToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(nextLine))
                {
                    return;
                }

                initial = JsonSerializer.Deserialize<DaemonClientMessage>(nextLine, PylonTerminalDaemonProtocol.JsonOptions);
                if (initial is null || string.IsNullOrWhiteSpace(initial.Type))
                {
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Invalid request."), serverToken).ConfigureAwait(false);
                    return;
                }
            }

            if (!IsValidDaemonToken(initial.Token))
            {
                await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Invalid daemon token."), serverToken).ConfigureAwait(false);
                return;
            }

            switch (initial.Type.Trim().ToLowerInvariant())
            {
                case "ping":
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(
                            "pong",
                            Pid: Environment.ProcessId,
                            Version: PylonTerminalDaemonProtocol.ProtocolVersion,
                            SessionCount: _sessions.Count),
                        serverToken).ConfigureAwait(false);
                    return;

                case "list":
                    var listState = LoadStateSafe();
                    var list = _sessions.Values
                        .Select(s => s.ToInfo(ResolveAgentStatus(s, listState), ResolveDisplayName(s, listState)))
                        .OrderBy(s => s.CreatedAt)
                        .ToList();
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage("sessions", Sessions: list),
                        serverToken).ConfigureAwait(false);
                    return;

                case "kill":
                    if (!string.IsNullOrWhiteSpace(initial.SessionKey))
                    {
                        KillSession(initial.SessionKey);
                    }
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    return;

                case "stop":
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    RequestStop();
                    return;

                case "automation_status":
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage("automation_status", AutomationJson: SerializeAutomationStatus()),
                        serverToken).ConfigureAwait(false);
                    return;

                case "automation_run":
                {
                    AutomationRunResult? result = null;
                    if (_automationHost is not null && !string.IsNullOrWhiteSpace(initial.Name))
                    {
                        result = await _automationHost.RunNowAsync(initial.Name, serverToken).ConfigureAwait(false);
                    }

                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(
                            result is null ? "error" : "ok",
                            Error: result is null ? "자동화를 실행하지 못했습니다." : null,
                            AutomationJson: result is null ? null : JsonSerializer.Serialize(result, PylonTerminalDaemonProtocol.JsonOptions)),
                        serverToken).ConfigureAwait(false);
                    return;
                }

                case "automation_resolve":
                {
                    var ok = _automationHost is not null
                             && !string.IsNullOrWhiteSpace(initial.Key)
                             && _automationHost.ResolveApproval(initial.Key, initial.Accepted == true);
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(ok ? "ok" : "error", Error: ok ? null : "승인 요청을 처리하지 못했습니다."),
                        serverToken).ConfigureAwait(false);
                    return;
                }

                case "hook_enqueue":
                    if (!string.IsNullOrWhiteSpace(initial.Data) && IsAuthenticatedHookPayload(initial.Data))
                    {
                        _bufferedHooks.Enqueue(initial.Data);
                        while (_bufferedHooks.Count > MaxBufferedHooks && _bufferedHooks.TryDequeue(out _))
                        {
                        }

                        TrackBufferedHookState(initial.Data);
                        EvaluateOrphanIdleShutdown();
                    }
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    return;

                case "note_agent":
                    if (!string.IsNullOrWhiteSpace(initial.SessionKey) &&
                        (AgentRunRules.ParseAgent(initial.Data) ?? (Enum.TryParse<AgentType>(initial.Data, ignoreCase: true, out var parsedNoteAgent) ? parsedNoteAgent : (AgentType?)null)) is { } notedAgent)
                    {
                        NoteSessionAgent(initial.SessionKey, notedAgent);
                    }
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    return;

                case "rename_session":
                    if (!string.IsNullOrWhiteSpace(initial.SessionKey))
                    {
                        RenameSession(initial.SessionKey, initial.Data);
                    }
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    return;

                case "hook_drain":
                {
                    var drained = new List<string>();
                    while (_bufferedHooks.TryDequeue(out var item))
                    {
                        drained.Add(item);
                    }
                    _runningHookTargets.Clear();
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage("hooks", Hooks: drained),
                        serverToken).ConfigureAwait(false);
                    return;
                }

                case "read":
                {
                    if (string.IsNullOrWhiteSpace(initial.SessionKey) ||
                        !_sessions.TryGetValue(initial.SessionKey.Trim(), out var readTarget) ||
                        readTarget.IsDisposed)
                    {
                        await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Session not found."), serverToken).ConfigureAwait(false);
                        return;
                    }

                    var maxLines = Math.Clamp(initial.MaxLines ?? PylonTerminalDaemonProtocol.DefaultReadMaxLines, 1, PylonTerminalDaemonProtocol.MaxReadMaxLines);
                    var text = readTarget.ReadText(initial.Raw == true, maxLines);
                    var readStatus = ResolveAgentStatus(readTarget, LoadStateSafe());
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(
                            "read",
                            SessionKey: readTarget.SessionKey,
                            IsRunning: readTarget.IsRunning,
                            Data: text,
                            ActiveAgent: readTarget.ActiveAgent?.ToString(),
                            IdleMs: readTarget.IdleMs,
                            AgentStatus: readStatus,
                            OutputSeq: readTarget.OutputSeq),
                        serverToken).ConfigureAwait(false);
                    return;
                }

                case "send":
                {
                    if (string.IsNullOrWhiteSpace(initial.SessionKey) ||
                        !_sessions.TryGetValue(initial.SessionKey.Trim(), out var sendTarget) ||
                        sendTarget.IsDisposed)
                    {
                        await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Session not found."), serverToken).ConfigureAwait(false);
                        return;
                    }

                    if (!sendTarget.IsRunning)
                    {
                        await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Session is not running."), serverToken).ConfigureAwait(false);
                        return;
                    }

                    if (string.IsNullOrEmpty(initial.Data))
                    {
                        await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Nothing to send."), serverToken).ConfigureAwait(false);
                        return;
                    }

                    // Text and Enter go out as ONE write so a keystroke from an attached client cannot land between them.
                    // Terminals send a pasted newline as CR. With LF, PSReadLine (pwsh 7) reverses the order of the
                    // pasted lines, so normalise to CR the way a real paste would arrive.
                    // An agent TUI (Claude Code) reads text and a CR that arrive in one chunk as a paste and swallows
                    // the CR, so the message sits unsent in its input box. Inside paste markers the CR after the end
                    // marker is a real Enter. A plain shell has no such handling and just gets the typed text.
                    var asPaste = initial.Paste ?? sendTarget.ActiveAgent is not null;
                    var payload = asPaste
                        ? "\u001b[200~" + initial.Data.Replace("\r\n", "\n").Replace('\n', '\r') + "\u001b[201~"
                        : initial.Data;
                    await sendTarget.SendInputAsync(initial.Submit == true ? payload + "\r" : payload).ConfigureAwait(false);
                    await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("ok"), serverToken).ConfigureAwait(false);
                    return;
                }

                case "attach_or_create":
                {
                    var key = string.IsNullOrWhiteSpace(initial.SessionKey)
                        ? $"term:{Guid.NewGuid():N}"
                        : initial.SessionKey.Trim();

                    var (session, reattached) = await GetOrCreateSessionAsync(key, initial, initial.Replace == true, serverToken).ConfigureAwait(false);
                    attachedSession = session;
                    subscriber = new DaemonClientSubscriber(writer, writeLock);

                    // Hold writeLock across AttachSubscriber + writing "attached" so live output from
                    // OnOutputReceived cannot arrive on the pipe before the attach handshake completes.
                    await writeLock.WaitAsync(serverToken).ConfigureAwait(false);
                    try
                    {
                        var (replay, replayCols, replayRows, effectiveCols, effectiveRows, isRunning, shellName) =
                            session.AttachSubscriber(subscriber, initial.Cols ?? 0, initial.Rows ?? 0);
                        CancelOrphanIdleTimer();

                        var attachedJson = JsonSerializer.Serialize(
                            new DaemonServerMessage(
                                "attached",
                                SessionKey: key,
                                Reattached: reattached,
                                IsRunning: isRunning,
                                ShellDisplayName: shellName,
                                Replay: replay,
                                ActiveAgent: session.ActiveAgent?.ToString(),
                                Cols: replayCols,
                                Rows: replayRows,
                                EffectiveCols: effectiveCols,
                                EffectiveRows: effectiveRows),
                            PylonTerminalDaemonProtocol.JsonOptions);
                        await writer.WriteLineAsync(attachedJson.AsMemory(), serverToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeLock.Release();
                    }

                    // Drain queued live output / resize / exit messages in strict FIFO order after "attached".
                    subscriber.StartPump();

                    // Enter streaming loop until client disconnects, detaches, or kills.
                    // Do not check pipe.IsConnected here: the client may close its handle right after flushing
                    // "kill", and ReadLineAsync will still drain buffered bytes before returning null/EOF.
                    while (!serverToken.IsCancellationRequested)
                    {
                        string? line;
                        try
                        {
                            line = await reader.ReadLineAsync(serverToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (IOException)
                        {
                            break;
                        }

                        if (line is null)
                        {
                            break;
                        }

                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        DaemonClientMessage? msg;
                        try
                        {
                            msg = JsonSerializer.Deserialize<DaemonClientMessage>(line, PylonTerminalDaemonProtocol.JsonOptions);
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
                            case "input":
                                if (!string.IsNullOrEmpty(msg.Data))
                                {
                                    await session.SendInputAsync(msg.Data).ConfigureAwait(false);
                                }
                                break;

                            case "resize":
                                if (msg.Cols.HasValue && msg.Rows.HasValue)
                                {
                                    session.ResizeForSubscriber(subscriber, msg.Cols.Value, msg.Rows.Value);
                                }
                                break;

                            case "redraw":
                                session.RequestRedraw();
                                break;

                            case "restart":
                                session.Restart();
                                break;

                            case "detach":
                                return;

                            case "kill":
                                // Only the session this pipe is attached to: a restart may already have put a new one under the key.
                                KillSession(key, session);
                                return;
                        }
                    }

                    return;
                }

                default:
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage("error", Error: $"Unknown command '{initial.Type}'."),
                        serverToken).ConfigureAwait(false);
                    return;
            }
        }
        catch
        {
            // Client disconnected abruptly; detach cleanly without killing the session.
        }
        finally
        {
            if (attachedSession is not null && subscriber is not null)
            {
                attachedSession.DetachSubscriber(subscriber.Id);
                EvaluateOrphanIdleShutdown();
            }

            if (subscriber is not null)
            {
                await subscriber.StopAsync().ConfigureAwait(false);
            }

            writeLock.Dispose();
        }
    }

    private async Task<(ManagedDaemonSession Session, bool Reattached)> GetOrCreateSessionAsync(
        string sessionKey,
        DaemonClientMessage request,
        bool replace,
        CancellationToken cancellationToken)
    {
        var keyGate = _sessionKeyLocks.GetOrAdd(sessionKey, _ => new SemaphoreSlim(1, 1));
        await keyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (replace && _sessions.TryRemove(sessionKey, out var replaced))
            {
                replaced.Dispose();
            }

            if (_sessions.TryGetValue(sessionKey, out var existing))
            {
                if (!existing.IsDisposed && existing.IsRunning)
                {
                    CancelIdleTimer();
                    return (existing, true);
                }

                // Existing session has truly exited or been disposed; remove before creating a replacement.
                if (_sessions.TryRemove(new KeyValuePair<string, ManagedDaemonSession>(sessionKey, existing)))
                {
                    existing.Dispose();
                }
            }

            var workingDir = !string.IsNullOrWhiteSpace(request.WorkingDirectory) && Directory.Exists(request.WorkingDirectory)
                ? request.WorkingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var env = request.EnvironmentVariables is not null
                ? new Dictionary<string, string>(request.EnvironmentVariables, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Lets a process inside this terminal know which session it is (`pylon agent` refuses to message itself).
            env["PYLON_TERMINAL_KEY"] = sessionKey;

            var options = new PowerShellSessionOptions(
                workingDir,
                env,
                StartupCommand: request.StartupCommand,
                InitialCols: request.Cols is > 0 ? request.Cols.Value : 120,
                InitialRows: request.Rows is > 0 ? request.Rows.Value : 30,
                SessionKey: sessionKey);

            var inner = _sessionFactory.Create(options);
            var created = new ManagedDaemonSession(
                sessionKey,
                workingDir,
                inner,
                _replayBufferMaxChars,
                onSessionExited: OnManagedSessionExited,
                onAgentEnded: (dir, agent) => ReportAgentEnded(dir, agent, sessionKey),
                initialCols: options.InitialCols,
                initialRows: options.InitialRows);
            created.NoteLaunchCommand(request.StartupCommand);

            CancelIdleTimer();
            try
            {
                created.Start();
            }
            catch
            {
                created.Dispose();
                throw;
            }

            _sessions[sessionKey] = created;
            return (created, false);
        }
        finally
        {
            keyGate.Release();
        }
    }

    private void OnManagedSessionExited(string sessionKey, int exitCode)
    {
        if (_sessions.TryRemove(sessionKey, out var removed))
        {
            removed.Dispose();
            ResetIdleShutdownTimerIfEmpty();
        }
    }

    private void KillSession(string sessionKey, ManagedDaemonSession? expected = null)
    {
        var removed = expected is null
            ? _sessions.TryRemove(sessionKey, out var session)
            : _sessions.TryRemove(new KeyValuePair<string, ManagedDaemonSession>(sessionKey, session = expected));
        if (removed && session is not null)
        {
            // A client killed it: the user closed its terminal, which ends the agent running there.
            if (session.ActiveAgent is { } agent)
            {
                ReportAgentEnded(session.WorkingDirectory, agent, sessionKey);
            }

            session.Dispose();
            ResetIdleShutdownTimerIfEmpty();
        }
    }

    /// <summary>
    /// Records that the user ended the agent in <paramref name="workingDirectory"/> (it quit, or its terminal was
    /// closed), so the workspace opens a plain terminal next time instead of resuming. Not sent when the daemon
    /// or the app just stops: an agent cut off that way is resumed. Delivered like a hook: to the running app,
    /// which owns state.json, otherwise buffered here and written to state.json.
    /// </summary>
    private void ReportAgentEnded(string workingDirectory, AgentType agent, string terminalKey)
    {
        _ = Task.Run(async () =>
        {
            var state = _stateStore?.Load();
            var (worktree, project) = state is null
                ? (null, null)
                : AgentRunRules.ResolveTarget(null, null, workingDirectory, state.Worktrees, state.Projects);
            if (worktree is null && project is null)
            {
                return;
            }

            var request = new AgentHookEventRequest(AgentRunRules.SessionEndEvent,
                WorktreeId: worktree?.Id, ProjectId: project?.Id, TerminalKey: terminalKey);
            if (await AgentReviewNotifier.SendRequestToAppAsync(request).ConfigureAwait(false) is not null)
            {
                return;
            }

            var raw = JsonSerializer.Serialize(new
            {
                @event = AgentRunRules.SessionEndEvent,
                agentType = AgentTypeMetadata.ToBadgeText(agent),
                worktreeId = worktree?.Id,
                projectId = project?.Id,
                cwd = workingDirectory,
                terminalKey,
                token = _authToken
            });
            _bufferedHooks.Enqueue(raw);
            TrackBufferedHookState(raw);
        });
    }

    private void DisposeAllSessions()
    {
        foreach (var key in _sessions.Keys.ToList())
        {
            if (_sessions.TryRemove(key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private void ResetIdleShutdownTimerIfEmpty()
    {
        if (_idleShutdownDelay == Timeout.InfiniteTimeSpan || _idleShutdownDelay < TimeSpan.Zero)
        {
            return;
        }

        lock (_idleSync)
        {
            _idleTimerCts?.Cancel();
            _idleTimerCts?.Dispose();
            _idleTimerCts = null;

            if (!_sessions.IsEmpty || _disposed || ShouldKeepAlive())
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _idleTimerCts = cts;
            var delay = _idleShutdownDelay;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                    if (!cts.Token.IsCancellationRequested && _sessions.IsEmpty && !ShouldKeepAlive())
                    {
                        RequestStop();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled because a new session started or activity occurred.
                }
            });
        }
    }

    private void CancelIdleTimer()
    {
        lock (_idleSync)
        {
            _idleTimerCts?.Cancel();
            _idleTimerCts?.Dispose();
            _idleTimerCts = null;

            _orphanTimerCts?.Cancel();
            _orphanTimerCts?.Dispose();
            _orphanTimerCts = null;
        }
    }

    private void CancelOrphanIdleTimer()
    {
        lock (_idleSync)
        {
            _orphanTimerCts?.Cancel();
            _orphanTimerCts?.Dispose();
            _orphanTimerCts = null;
        }
    }

    private AppPersistedState? LoadStateSafe()
    {
        if (_stateStore is null)
        {
            return null;
        }

        try
        {
            return _stateStore.Load();
        }
        catch
        {
            return null;
        }
    }

    private void NoteSessionAgent(string? sessionKey, AgentType agent)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return;
        }

        if (_sessions.TryGetValue(sessionKey.Trim(), out var session) && !session.IsDisposed)
        {
            session.NoteHookAgent(agent);
        }
    }

    private void RenameSession(string? sessionKey, string? paneName)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return;
        }

        if (_sessions.TryGetValue(sessionKey.Trim(), out var session) && !session.IsDisposed)
        {
            session.SetPaneName(paneName);
        }
    }

    private string? ResolveAgentStatus(ManagedDaemonSession session, AppPersistedState? state)
    {
        if (session.ActiveAgent is null)
        {
            return null;
        }

        if (state is not null && !string.IsNullOrWhiteSpace(session.WorkingDirectory))
        {
            var (worktree, project) = AgentRunRules.ResolveTarget(
                null, null, session.WorkingDirectory, state.Worktrees, state.Projects);
            var runLive = worktree?.RunLive ?? project?.RunLive;
            if (!string.IsNullOrWhiteSpace(runLive) &&
                AgentLiveRuns.Parse(runLive).TryGetValue(session.SessionKey, out var ownStatus))
            {
                return AgentPromptRules.FromRunStatus(ownStatus);
            }

            var sameDirAgents = _sessions.Values.Count(s =>
                !s.IsDisposed &&
                s.ActiveAgent is not null &&
                WorkspacePath.IsSame(s.WorkingDirectory, session.WorkingDirectory));

            if (sameDirAgents == 1)
            {
                if (worktree is not null)
                {
                    return AgentPromptRules.FromRunStatus(worktree.RunStatus);
                }

                if (project is not null)
                {
                    return AgentPromptRules.FromRunStatus(project.RunStatus);
                }
            }
        }

        return AgentPromptRules.Unknown;
    }

    private static string? ResolveDisplayName(ManagedDaemonSession session, AppPersistedState? state)
    {
        if (string.IsNullOrWhiteSpace(session.WorkingDirectory))
        {
            return null;
        }

        // For scratch folders, .memory/bot.json on disk is the source of truth so renames/pins take effect immediately.
        if (ScratchFolder.IsScratch(session.WorkingDirectory))
        {
            var info = ScratchFolder.ReadInfo(session.WorkingDirectory);
            return info is { Pinned: true, Name: { Length: > 0 } pinnedName }
                ? pinnedName.Trim()
                : null;
        }

        if (state is not null)
        {
            var (worktree, project) = AgentRunRules.ResolveTarget(
                null, null, session.WorkingDirectory, state.Worktrees, state.Projects);
            if (!string.IsNullOrWhiteSpace(worktree?.Name))
            {
                return worktree.Name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(project?.Name))
            {
                return project.Name.Trim();
            }
        }

        return null;
    }

    private void TrackBufferedHookState(string rawHookJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawHookJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            string? evtRaw = null;
            string? wtId = null;
            string? projId = null;
            string? cwd = null;
            string? agentTypeRaw = null;
            string? sessionId = null;
            string? summary = null;
            string? transcriptPath = null;
            string? terminalKey = null;
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (string.Equals(prop.Name, "event", StringComparison.OrdinalIgnoreCase))
                {
                    evtRaw = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "worktreeId", StringComparison.OrdinalIgnoreCase))
                {
                    wtId = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "projectId", StringComparison.OrdinalIgnoreCase))
                {
                    projId = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "cwd", StringComparison.OrdinalIgnoreCase))
                {
                    cwd = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "agentType", StringComparison.OrdinalIgnoreCase))
                {
                    agentTypeRaw = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "sessionId", StringComparison.OrdinalIgnoreCase))
                {
                    sessionId = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "summary", StringComparison.OrdinalIgnoreCase))
                {
                    summary = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "transcriptPath", StringComparison.OrdinalIgnoreCase))
                {
                    transcriptPath = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "terminalKey", StringComparison.OrdinalIgnoreCase))
                {
                    terminalKey = prop.Value.GetString();
                }
            }

            var evt = (evtRaw ?? string.Empty).Trim().ToLowerInvariant();
            var targetKey = wtId ?? projId ?? cwd ?? "default";

            if (evt is "prompt_submit" or "user_prompt_submit" or "running" or "notification" or "waiting" or "blocked")
            {
                _runningHookTargets[targetKey] = true;
            }
            // "idle_prompt" is in neither list: Claude sends it about a minute after a turn ended, so it must not
            // start protecting a finished session again. Once its run counts as waiting, the saved status protects it.
            else if (evt is "stop" or "turn_complete" or "completed" or "failed" or "error" or "session_end")
            {
                _runningHookTargets[targetKey] = false;
            }

            if (evt is not (AgentRunRules.SessionEndEvent or "exit" or AgentRunRules.ToolResumeEvent) &&
                AgentRunRules.ParseAgent(agentTypeRaw) is { } hookAgent)
            {
                NoteSessionAgent(terminalKey, hookAgent);
            }

            ApplyHookToPersistedState(evt, wtId, projId, cwd, agentTypeRaw, sessionId, summary, transcriptPath, terminalKey);
        }
        catch
        {
            // Ignore malformed hook JSON.
        }
    }

    private void ApplyHookToPersistedState(
        string evt,
        string? wtId,
        string? projId,
        string? cwd,
        string? agentTypeRaw,
        string? sessionId,
        string? summary,
        string? transcriptPath,
        string? terminalKey = null)
    {
        if (_stateStore is null || string.IsNullOrWhiteSpace(evt) || IsGuiRuntimeActive(_stateStore.StateFilePath))
        {
            return;
        }

        if (evt == AgentReviewRules.ReviewedEvent)
        {
            _stateStore.Update(state =>
            {
                if (!string.IsNullOrWhiteSpace(wtId))
                {
                    var wts = state.Worktrees.ToList();
                    var i = wts.FindIndex(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase));
                    if (i < 0 || !wts[i].RunNeedsReview) return null;
                    wts[i] = wts[i] with { RunNeedsReview = false };
                    return state with { Worktrees = wts };
                }

                var ps = state.Projects.ToList();
                var j = ps.FindIndex(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase));
                if (j < 0 || !ps[j].RunNeedsReview) return null;
                ps[j] = ps[j] with { RunNeedsReview = false };
                return state with { Projects = ps };
            });
            return;
        }

        var facts = AgentHookFacts.From(evt, agentTypeRaw, sessionId, transcriptPath, summary, DateTimeOffset.Now, terminalKey);
        HookTrackingRecord? noted = null;
        var changed = _stateStore.Update(state =>
        {
            var (worktree, project) = AgentRunRules.ResolveTarget(wtId, projId, cwd, state.Worktrees, state.Projects);
            if (worktree is not null)
            {
                var updated = AgentRunRules.Apply(worktree, facts);
                if (Equals(updated, worktree)) return null;
                var projectName = state.Projects.FirstOrDefault(p => string.Equals(p.Id, updated.ProjectId, StringComparison.OrdinalIgnoreCase))?.Name;
                noted = HookTracking.FromWorktree(updated, projectName, facts);
                var worktrees = state.Worktrees.ToList();
                worktrees[worktrees.IndexOf(worktree)] = updated;
                return state with { Worktrees = worktrees };
            }

            if (project is not null)
            {
                var updated = AgentRunRules.Apply(project, facts);
                if (Equals(updated, project)) return null;
                noted = HookTracking.FromProject(updated, facts);
                var projects = state.Projects.ToList();
                projects[projects.IndexOf(project)] = updated;
                return state with { Projects = projects };
            }

            return null;
        });

        // The UI is closed, so this process is the one that saw the hook at the time it happened.
        if (changed && noted is not null)
        {
            try
            {
                SessionJournalStore.TryAppend(_stateStore.StateFilePath, noted);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsGuiRuntimeActive(string stateFilePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(stateFilePath);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return false;
            }

            var runtimePath = Path.Combine(dir, "runtime.json");
            if (!File.Exists(runtimePath))
            {
                return false;
            }

            using var stream = new FileStream(runtimePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("pid", out var pidProp) || !pidProp.TryGetInt32(out var pid) || pid <= 0 || pid == Environment.ProcessId)
            {
                return false;
            }

            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private bool HasRunningHookTarget() => _runningHookTargets.Values.Any(v => v);

    private bool HasProtectedActiveAgent()
    {
        if (HasRunningHookTarget())
        {
            return true;
        }

        var state = LoadStateSafe();
        if (state is null)
        {
            return false;
        }

        foreach (var session in _sessions.Values)
        {
            if (session.IsDisposed || !session.IsRunning || session.ActiveAgent is null)
            {
                continue;
            }

            var status = ResolveAgentStatus(session, state);
            if (status is AgentPromptRules.Working or AgentPromptRules.Blocked)
            {
                return true;
            }
        }

        return false;
    }

    private TimeSpan ResolveOrphanIdleShutdownDelay()
    {
        if (_explicitOrphanIdleShutdownDelay.HasValue)
        {
            return _explicitOrphanIdleShutdownDelay.Value;
        }

        var minutes = LoadStateSafe()?.Ui?.DaemonOrphanIdleMinutes;
        return minutes is > 0
            ? TimeSpan.FromMinutes(minutes.Value)
            : Timeout.InfiniteTimeSpan;
    }

    private void EvaluateOrphanIdleShutdown()
    {
        var delay = ResolveOrphanIdleShutdownDelay();
        if (delay == Timeout.InfiniteTimeSpan || delay <= TimeSpan.Zero)
        {
            CancelOrphanIdleTimer();
            return;
        }

        lock (_idleSync)
        {
            _orphanTimerCts?.Cancel();
            _orphanTimerCts?.Dispose();
            _orphanTimerCts = null;

            if (_disposed || _sessions.IsEmpty || TotalClientCount > 0 || HasProtectedActiveAgent() || ShouldKeepAlive())
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _orphanTimerCts = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.Token.IsCancellationRequested)
                    {
                        if (_sessions.IsEmpty || TotalClientCount > 0 || HasProtectedActiveAgent() || ShouldKeepAlive())
                        {
                            return;
                        }

                        var latestActivity = _sessions.Values
                            .Select(s => s.LastActivityUtc)
                            .DefaultIfEmpty(DateTimeOffset.UtcNow)
                            .Max();
                        var elapsed = DateTimeOffset.UtcNow - latestActivity;
                        var remaining = delay - elapsed;

                        if (remaining <= TimeSpan.Zero)
                        {
                            if (!cts.Token.IsCancellationRequested &&
                                !_sessions.IsEmpty &&
                                TotalClientCount == 0 &&
                                !HasProtectedActiveAgent() &&
                                !ShouldKeepAlive())
                            {
                                RequestStop();
                            }
                            return;
                        }

                        var waitStep = remaining < TimeSpan.FromMilliseconds(50)
                            ? TimeSpan.FromMilliseconds(50)
                            : remaining;
                        await Task.Delay(waitStep, cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled because a client reattached or a new hook/session arrived.
                }
            });
        }
    }

    internal static async Task WriteMessageAsync(
        StreamWriter writer,
        SemaphoreSlim writeLock,
        DaemonServerMessage message,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(message, PylonTerminalDaemonProtocol.JsonOptions);
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private sealed class DaemonClientSubscriber
    {
        private readonly Channel<DaemonServerMessage> _outbound = Channel.CreateUnbounded<DaemonServerMessage>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private volatile bool _ready;
        private int _started;
        private Task? _pumpTask;

        public Guid Id { get; } = Guid.NewGuid();
        public StreamWriter Writer { get; }
        public SemaphoreSlim WriteLock { get; }
        public int Cols { get; set; }
        public int Rows { get; set; }
        public Action? OnDisconnected { get; set; }

        public DaemonClientSubscriber(StreamWriter writer, SemaphoreSlim writeLock)
        {
            Writer = writer;
            WriteLock = writeLock;
        }

        public void Enqueue(DaemonServerMessage message)
        {
            if (_outbound.Writer.TryWrite(message) && _ready)
            {
                EnsurePumpStarted();
            }
        }

        public void Complete() => _outbound.Writer.TryComplete();

        public void StartPump()
        {
            _ready = true;
            if (_outbound.Reader.TryPeek(out _))
            {
                EnsurePumpStarted();
            }
        }

        private void EnsurePumpStarted()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
            {
                return;
            }

            _pumpTask = Task.Run(PumpAsync);
        }

        public async Task StopAsync()
        {
            Complete();
            if (_pumpTask is { } task)
            {
                try
                {
                    await task.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore timeout/pipe close during shutdown.
                }
            }
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var message in _outbound.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (!await TrySendAsync(message).ConfigureAwait(false))
                    {
                        Complete();
                        OnDisconnected?.Invoke();
                        return;
                    }
                }
            }
            catch
            {
                Complete();
                OnDisconnected?.Invoke();
            }
        }

        public async Task<bool> TrySendAsync(DaemonServerMessage message)
        {
            try
            {
                await WriteMessageAsync(Writer, WriteLock, message, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private sealed class ManagedDaemonSession : IDisposable
    {
        private readonly IPowerShellSession _session;
        private readonly int _replayBufferMaxChars;
        private readonly Action<string, int> _onSessionExited;
        private readonly object _bufferSync = new();
        private readonly StringBuilder _replayBuffer = new();
        // The terminal as it stands, kept live at the PTY's size. A client that attaches gets this snapshot
        // instead of the raw log: the log is capped (its start, with the modes the program set, falls off)
        // and was laid out for whatever sizes the PTY had over time, so replaying it garbles the screen.
        private readonly VtScreenBuffer _screen;
        private readonly ConcurrentDictionary<Guid, DaemonClientSubscriber> _subscribers = new();
        // Size the PTY was last set to; the replay stream was laid out for it, so a read re-plays it at the same size.
        private int _ptyCols;
        private int _ptyRows;
        private bool _disposed;

        public string SessionKey { get; }
        public string WorkingDirectory { get; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastActivityUtc { get; private set; } = DateTimeOffset.UtcNow;
        public int ClientCount => _subscribers.Count;
        public bool IsRunning => !_disposed && _session.IsRunning;
        public bool IsDisposed => _disposed;
        public long IdleMs => Math.Max(0, (long)(DateTimeOffset.UtcNow - LastActivityUtc).TotalMilliseconds);
        public string ShellDisplayName => _session.ShellDisplayName;

        public ManagedDaemonSession(
            string sessionKey,
            string workingDirectory,
            IPowerShellSession session,
            int replayBufferMaxChars,
            Action<string, int> onSessionExited,
            Action<string, AgentType>? onAgentEnded = null,
            int initialCols = 120,
            int initialRows = 30)
        {
            _ptyCols = initialCols > 0 ? initialCols : 120;
            _ptyRows = initialRows > 0 ? initialRows : 30;
            _screen = new VtScreenBuffer(ScreenCols(_ptyCols), ScreenRows(_ptyRows), SnapshotScrollbackLines);
            SessionKey = sessionKey;
            WorkingDirectory = workingDirectory;
            _session = session;
            _replayBufferMaxChars = replayBufferMaxChars;
            _onSessionExited = onSessionExited;
            _onAgentEnded = onAgentEnded;

            _session.OutputReceived += OnOutputReceived;
            _session.Exited += OnExited;
        }

        public void Start()
        {
            LastActivityUtc = DateTimeOffset.UtcNow;
            _session.Start();
        }

        public (string Replay, int Cols, int Rows, int EffectiveCols, int EffectiveRows, bool IsRunning, string ShellDisplayName) AttachSubscriber(
            DaemonClientSubscriber subscriber,
            int cols = 0,
            int rows = 0)
        {
            lock (_bufferSync)
            {
                // Capture the snapshot at the PTY's current size BEFORE applying the new subscriber's size:
                // resizing _screen first would truncate/pad existing cells before ConPTY emits its redraw.
                var replay = _screen.Serialize();
                var snapCols = _screen.Cols;
                var snapRows = _screen.Rows;

                if (cols > 0) subscriber.Cols = cols;
                if (rows > 0) subscriber.Rows = rows;
                subscriber.OnDisconnected = () => DetachSubscriber(subscriber.Id);
                _subscribers[subscriber.Id] = subscriber;
                ApplyEffectiveSizeLocked(excludeFromResizedBroadcast: subscriber.Id);
                return (replay, snapCols, snapRows, ScreenCols(_ptyCols), ScreenRows(_ptyRows), _session.IsRunning, _session.ShellDisplayName);
            }
        }

        // History sent with the snapshot. Every live session keeps its model in the daemon, so this stays well
        // under the client's own scrollback (xterm.js keeps 5000 lines while attached).
        private const int SnapshotScrollbackLines = 2000;

        // The sizes ConPTY actually takes (PowerShellSession clamps the same way), so the model matches it.
        private static int ScreenCols(int cols) => Math.Clamp(cols, 20, 500);
        private static int ScreenRows(int rows) => Math.Clamp(rows, 5, 200);

        public void DetachSubscriber(Guid subscriberId)
        {
            var shouldRedraw = false;
            lock (_bufferSync)
            {
                if (_subscribers.TryRemove(subscriberId, out var removed))
                {
                    removed.Complete();
                }

                var sizeChanged = ApplyEffectiveSizeLocked();
                // When another client (e.g. GUI) detaches leaving TUI as the remaining client and the
                // effective size did not change, ConPTY will not repaint on its own — nudge a clean redraw.
                shouldRedraw = !sizeChanged && !_subscribers.IsEmpty && IsRunning;
            }

            if (shouldRedraw)
            {
                RequestRedraw();
            }
        }

        public void ResizeForSubscriber(DaemonClientSubscriber subscriber, int cols, int rows)
        {
            if (cols <= 0 || rows <= 0) return;
            lock (_bufferSync)
            {
                subscriber.Cols = cols;
                subscriber.Rows = rows;
                ApplyEffectiveSizeLocked();
            }
        }

        private bool ApplyEffectiveSizeLocked(Guid? excludeFromResizedBroadcast = null)
        {
            var sized = _subscribers.Values.Where(s => s.Cols > 0 && s.Rows > 0).ToList();
            if (sized.Count == 0)
            {
                return false;
            }

            // tmux-style multi-client mirroring: fit ConPTY to the smallest attached viewport
            // so neither WPF UI nor TUI clips or loses lines when both mirror the same session.
            var minCols = ScreenCols(sized.Min(s => s.Cols));
            var minRows = ScreenRows(sized.Min(s => s.Rows));
            var changed = minCols != ScreenCols(_ptyCols) || minRows != ScreenRows(_ptyRows);
            _ptyCols = minCols;
            _ptyRows = minRows;
            _screen.Resize(minCols, minRows);
            _session.Resize(minCols, minRows);

            if (changed)
            {
                var resizedMsg = new DaemonServerMessage("resized", SessionKey: SessionKey, Cols: minCols, Rows: minRows);
                foreach (var sub in _subscribers.Values)
                {
                    if (excludeFromResizedBroadcast.HasValue && sub.Id == excludeFromResizedBroadcast.Value)
                    {
                        continue;
                    }

                    sub.Enqueue(resizedMsg);
                }
            }

            return changed;
        }

        private int _redrawGeneration;

        /// <summary>
        /// Forces ConPTY and any full-screen TUI inside it to repaint cleanly at the current effective size
        /// by briefly nudging the width by 1 column and restoring it.
        /// </summary>
        public void RequestRedraw()
        {
            if (_disposed || !IsRunning)
            {
                return;
            }

            var gen = Interlocked.Increment(ref _redrawGeneration);
            _ = Task.Run(async () =>
            {
                try
                {
                    lock (_bufferSync)
                    {
                        if (_disposed || !IsRunning || _subscribers.IsEmpty || gen != Volatile.Read(ref _redrawGeneration))
                        {
                            return;
                        }

                        var cols = ScreenCols(_ptyCols);
                        var rows = ScreenRows(_ptyRows);
                        var nudgeCols = cols > 21 ? cols - 1 : cols + 1;
                        _session.Resize(nudgeCols, rows);
                    }

                    await Task.Delay(40).ConfigureAwait(false);

                    lock (_bufferSync)
                    {
                        if (_disposed || !IsRunning || gen != Volatile.Read(ref _redrawGeneration))
                        {
                            return;
                        }

                        var settledCols = ScreenCols(_ptyCols);
                        var settledRows = ScreenRows(_ptyRows);
                        _screen.Resize(settledCols, settledRows);
                        _session.Resize(settledCols, settledRows);
                    }
                }
                catch
                {
                    // Ignore shutdown/exit races during redraw nudge.
                }
            });
        }

        public Task SendInputAsync(string data)
        {
            LastActivityUtc = DateTimeOffset.UtcNow;
            _agentPresence.OnInput(data);
            return _session.SendInputAsync(data);
        }

        public void Resize(int cols, int rows)
        {
            if (cols > 0 && rows > 0)
            {
                lock (_bufferSync)
                {
                    _ptyCols = cols;
                    _ptyRows = rows;
                    _screen.Resize(ScreenCols(cols), ScreenRows(rows));
                }
            }

            _session.Resize(cols, rows);
        }

        /// <summary>
        /// Recent output without attaching. Plain mode re-plays the replay buffer through a screen buffer of the
        /// PTY's size, so cursor-addressed TUIs come out as the lines the user saw instead of escape-code noise.
        /// </summary>
        public string ReadText(bool raw, int maxLines)
        {
            string snapshot;
            int cols, rows;
            lock (_bufferSync)
            {
                snapshot = _replayBuffer.ToString();
                cols = _ptyCols;
                rows = _ptyRows;
            }

            if (raw)
            {
                return snapshot;
            }

            var screen = new VtScreenBuffer(cols, rows);
            screen.Feed(snapshot);
            return screen.GetPlainText(maxLines);
        }

        public void Restart()
        {
            lock (_bufferSync)
            {
                _replayBuffer.Clear();
                _screen.Reset();
            }

            _session.Restart();
        }

        public DaemonSessionInfo ToInfo(string? agentStatus = null, string? displayName = null) => new(
            SessionKey,
            WorkingDirectory,
            IsRunning,
            ShellDisplayName,
            _subscribers.Count,
            CreatedAt,
            _agentPresence.ActiveAgent?.ToString(),
            agentStatus,
            displayName,
            _session.HasActiveChildProcess,
            PaneName);

        private readonly AgentPresenceTracker _agentPresence = new(AgentPresenceTracker.DefaultPromptResetGracePeriod);
        private readonly Action<string, AgentType>? _onAgentEnded;
        private long _outputSeq;

        public string? PaneName { get; private set; }
        public AgentType? ActiveAgent => _agentPresence.ActiveAgent;
        public long OutputSeq => Interlocked.Read(ref _outputSeq);

        public void SetPaneName(string? name) => PaneName = DaemonSessionResolver.NormalizePaneName(name);
        public void NoteLaunchCommand(string? startupCommand) => _agentPresence.OnLaunchCommand(startupCommand);
        public void NoteHookAgent(AgentType agent) => _agentPresence.OnHookAgent(agent);

        private void OnOutputReceived(object? sender, string chunk)
        {
            if (string.IsNullOrEmpty(chunk))
            {
                return;
            }

            var agentBefore = _agentPresence.ActiveAgent;
            _agentPresence.OnOutput(chunk);
            if (agentBefore is { } ended && _agentPresence.ActiveAgent is null)
            {
                _onAgentEnded?.Invoke(WorkingDirectory, ended); // back at the shell prompt: the user quit the agent
            }

            lock (_bufferSync)
            {
                Interlocked.Increment(ref _outputSeq);
                LastActivityUtc = DateTimeOffset.UtcNow;
                _screen.Feed(chunk);
                _replayBuffer.Append(chunk);
                if (_replayBuffer.Length > _replayBufferMaxChars)
                {
                    var cut = _replayBuffer.Length - _replayBufferMaxChars;
                    // Never slice mid-ANSI-escape or mid-line: advance to the next newline (up to 4KB ahead).
                    var searchLimit = Math.Min(_replayBuffer.Length, cut + 4096);
                    var newlineIdx = -1;
                    for (var i = cut; i < searchLimit; i++)
                    {
                        if (_replayBuffer[i] == '\n')
                        {
                            newlineIdx = i + 1;
                            break;
                        }
                    }

                    if (newlineIdx > cut && newlineIdx < _replayBuffer.Length)
                    {
                        cut = newlineIdx;
                    }
                    else
                    {
                        // Fallback: if we landed inside an ESC sequence, advance past its final byte.
                        var escSearch = Math.Min(_replayBuffer.Length, cut + 64);
                        for (var i = cut; i < escSearch; i++)
                        {
                            if (_replayBuffer[i] == '\x1b')
                            {
                                cut = i;
                                break;
                            }
                        }
                    }

                    _replayBuffer.Remove(0, cut);
                }

                // Enqueue inside _bufferSync right after _screen.Feed(chunk) so every subscriber
                // receives chunks in strict FIFO order aligned with AttachSubscriber's snapshot.
                if (!_subscribers.IsEmpty)
                {
                    var msg = new DaemonServerMessage("output", SessionKey: SessionKey, Data: chunk);
                    foreach (var sub in _subscribers.Values)
                    {
                        sub.Enqueue(msg);
                    }
                }
            }
        }

        private void OnExited(object? sender, int exitCode)
        {
            var msg = new DaemonServerMessage("exited", SessionKey: SessionKey, ExitCode: exitCode);
            foreach (var sub in _subscribers.Values)
            {
                sub.Enqueue(msg);
                sub.Complete();
            }

            _onSessionExited(SessionKey, exitCode);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _session.OutputReceived -= OnOutputReceived;
            _session.Exited -= OnExited;
            foreach (var sub in _subscribers.Values)
            {
                sub.Complete();
            }
            _subscribers.Clear();
            _session.Dispose();
        }
    }
}
