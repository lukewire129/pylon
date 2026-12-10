using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

public static class GroveTerminalDaemonProtocol
{
    public const string DefaultPipeName = "grove-pty-daemon";
    public const string ProtocolVersion = "1.0";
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
        var sb = new StringBuilder("Local\\GrovePtyDaemon_");
        foreach (var ch in pipeName)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return sb.ToString();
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
    string? ActiveAgent = null);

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
    string? Data = null);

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
    string? Error = null);

/// <summary>
/// Out-of-process ConPTY terminal daemon over Windows Named Pipes (NDJSON).
/// Keeps terminal sessions alive across UI restarts, supports multi-client mirroring,
/// enforces single-instance via OS mutex, and auto-exits when idle with zero active sessions.
/// </summary>
public sealed class GroveTerminalDaemonServer : IDisposable
{
    private const int MaxBufferedHooks = 500;
    private readonly IPowerShellSessionFactory _sessionFactory;
    private readonly string _pipeName;
    private readonly TimeSpan _idleShutdownDelay;
    private readonly TimeSpan _orphanIdleShutdownDelay;
    private readonly int _replayBufferMaxChars;
    private readonly JsonAppStateStore? _stateStore;
    private readonly ConcurrentDictionary<string, ManagedDaemonSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _bufferedHooks = new();
    private readonly ConcurrentDictionary<string, bool> _runningHookTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _idleSync = new();

    private CancellationTokenSource? _shutdownCts;
    private CancellationTokenSource? _idleTimerCts;
    private CancellationTokenSource? _orphanTimerCts;
    private bool _disposed;

    public string PipeName => _pipeName;
    public int ActiveSessionCount => _sessions.Count;
    public int TotalClientCount => _sessions.Values.Sum(s => s.ClientCount);

    public GroveTerminalDaemonServer(
        IPowerShellSessionFactory? sessionFactory = null,
        string pipeName = GroveTerminalDaemonProtocol.DefaultPipeName,
        TimeSpan? idleShutdownDelay = null,
        int replayBufferMaxChars = GroveTerminalDaemonProtocol.DefaultReplayBufferChars,
        TimeSpan? orphanIdleShutdownDelay = null,
        string? stateFilePath = null)
    {
        _sessionFactory = sessionFactory ?? new PowerShellSessionFactory();
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? GroveTerminalDaemonProtocol.DefaultPipeName : pipeName.Trim();
        _idleShutdownDelay = idleShutdownDelay ?? TimeSpan.FromMinutes(3);
        _orphanIdleShutdownDelay = orphanIdleShutdownDelay ?? TimeSpan.FromMinutes(3);
        _replayBufferMaxChars = Math.Clamp(replayBufferMaxChars, 4096, 2_097_152);
        if (!string.IsNullOrWhiteSpace(stateFilePath))
        {
            _stateStore = new JsonAppStateStore(stateFilePath);
        }
        else if (string.Equals(_pipeName, GroveTerminalDaemonProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase))
        {
            _stateStore = new JsonAppStateStore();
        }
    }

    /// <summary>
    /// Runs the daemon accept loop until stopped, cancelled, or idle-shutdown fires.
    /// Returns false immediately if another daemon instance already holds the mutex.
    /// </summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken = default)
    {
        using var mutex = new Mutex(initiallyOwned: true, GroveTerminalDaemonProtocol.GetMutexName(_pipeName), out var createdNew);
        if (!createdNew)
        {
            return false;
        }

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _shutdownCts.Token;

        ResetIdleShutdownTimerIfEmpty();

        try
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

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
            CancelIdleTimer();
            DisposeAllSessions();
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
        DisposeAllSessions();
        _shutdownCts?.Dispose();
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        using var pipeScope = pipe;
        using var reader = new StreamReader(pipe, GroveTerminalDaemonProtocol.Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, GroveTerminalDaemonProtocol.Utf8NoBom, bufferSize: 4096, leaveOpen: true)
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

            var initial = JsonSerializer.Deserialize<DaemonClientMessage>(firstLine, GroveTerminalDaemonProtocol.JsonOptions);
            if (initial is null || string.IsNullOrWhiteSpace(initial.Type))
            {
                await WriteMessageAsync(writer, writeLock, new DaemonServerMessage("error", Error: "Invalid request."), serverToken).ConfigureAwait(false);
                return;
            }

            switch (initial.Type.Trim().ToLowerInvariant())
            {
                case "ping":
                    ResetIdleShutdownTimerIfEmpty();
                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(
                            "pong",
                            Pid: Environment.ProcessId,
                            Version: GroveTerminalDaemonProtocol.ProtocolVersion,
                            SessionCount: _sessions.Count),
                        serverToken).ConfigureAwait(false);
                    return;

                case "list":
                    ResetIdleShutdownTimerIfEmpty();
                    var list = _sessions.Values
                        .Select(s => s.ToInfo())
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

                case "hook_enqueue":
                    if (!string.IsNullOrWhiteSpace(initial.Data))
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

                case "attach_or_create":
                {
                    var key = string.IsNullOrWhiteSpace(initial.SessionKey)
                        ? $"term:{Guid.NewGuid():N}"
                        : initial.SessionKey.Trim();

                    var (session, reattached) = GetOrCreateSession(key, initial);
                    attachedSession = session;
                    subscriber = new DaemonClientSubscriber(writer, writeLock);

                    var (replay, isRunning, shellName) = session.AttachSubscriber(subscriber, initial.Cols ?? 0, initial.Rows ?? 0);
                    CancelOrphanIdleTimer();

                    await WriteMessageAsync(
                        writer,
                        writeLock,
                        new DaemonServerMessage(
                            "attached",
                            SessionKey: key,
                            Reattached: reattached,
                            IsRunning: isRunning,
                            ShellDisplayName: shellName,
                            Replay: replay),
                        serverToken).ConfigureAwait(false);

                    // Enter streaming loop until client disconnects, detaches, or kills.
                    while (!serverToken.IsCancellationRequested && pipe.IsConnected)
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
                            msg = JsonSerializer.Deserialize<DaemonClientMessage>(line, GroveTerminalDaemonProtocol.JsonOptions);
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

                            case "restart":
                                session.Restart();
                                break;

                            case "detach":
                                return;

                            case "kill":
                                KillSession(key);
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

            writeLock.Dispose();
        }
    }

    private (ManagedDaemonSession Session, bool Reattached) GetOrCreateSession(string sessionKey, DaemonClientMessage request)
    {
        if (_sessions.TryGetValue(sessionKey, out var existing) && !existing.IsDisposed && existing.IsRunning)
        {
            CancelIdleTimer();
            return (existing, true);
        }

        // Remove stale exited session if present.
        if (existing is not null && _sessions.TryRemove(sessionKey, out var stale))
        {
            stale.Dispose();
        }

        var workingDir = !string.IsNullOrWhiteSpace(request.WorkingDirectory) && Directory.Exists(request.WorkingDirectory)
            ? request.WorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var env = request.EnvironmentVariables is not null
            ? new Dictionary<string, string>(request.EnvironmentVariables, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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
            onSessionExited: OnManagedSessionExited);
        created.NoteLaunchCommand(request.StartupCommand);

        if (!_sessions.TryAdd(sessionKey, created))
        {
            created.Dispose();
            if (_sessions.TryGetValue(sessionKey, out var winner))
            {
                CancelIdleTimer();
                return (winner, true);
            }
        }

        CancelIdleTimer();
        created.Start();
        return (created, false);
    }

    private void OnManagedSessionExited(string sessionKey, int exitCode)
    {
        if (_sessions.TryRemove(sessionKey, out var removed))
        {
            removed.Dispose();
        }

        ResetIdleShutdownTimerIfEmpty();
    }

    private void KillSession(string sessionKey)
    {
        if (_sessions.TryRemove(sessionKey, out var session))
        {
            session.Dispose();
        }

        ResetIdleShutdownTimerIfEmpty();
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

            if (!_sessions.IsEmpty || _disposed)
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
                    if (!cts.Token.IsCancellationRequested && _sessions.IsEmpty)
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
            }

            var evt = (evtRaw ?? string.Empty).Trim().ToLowerInvariant();
            var targetKey = wtId ?? projId ?? cwd ?? "default";

            if (evt is "prompt_submit" or "user_prompt_submit" or "running")
            {
                _runningHookTargets[targetKey] = true;
            }
            else if (evt is "stop" or "turn_complete" or "completed" or "failed" or "error" or "notification" or "waiting" or "blocked")
            {
                _runningHookTargets[targetKey] = false;
            }

            ApplyHookToPersistedState(evt, wtId, projId, cwd, agentTypeRaw, sessionId, summary, transcriptPath);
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
        string? transcriptPath)
    {
        if (_stateStore is null || string.IsNullOrWhiteSpace(evt))
        {
            return;
        }

        if (evt == AgentReviewRules.ForgetWorktreeEvent && !string.IsNullOrWhiteSpace(wtId))
        {
            _stateStore.Update(state =>
            {
                var wts = state.Worktrees.ToList();
                return wts.RemoveAll(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase)) > 0
                    ? state with { Worktrees = wts }
                    : null;
            });
            return;
        }

        if (evt == AgentReviewRules.ForgetProjectEvent && !string.IsNullOrWhiteSpace(projId))
        {
            _stateStore.Update(state =>
            {
                if (state.Worktrees.Any(w => string.Equals(w.ProjectId, projId, StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                var ps = state.Projects.ToList();
                return ps.RemoveAll(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase)) > 0
                    ? state with { Projects = ps }
                    : null;
            });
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

        var isSessionStart = evt == "session_start";
        // A session ending (agent quit, daemon stopped) only means "not running" now: the last agent,
        // session id and transcript stay so the folder can still be resumed later.

        WorktreeRunStatus? nextStatus = evt switch
        {
            "prompt_submit" or "user_prompt_submit" or "running" => WorktreeRunStatus.Running,
            "notification" or "waiting" or "blocked" => WorktreeRunStatus.Waiting,
            "stop" or "turn_complete" or "completed" => WorktreeRunStatus.Completed,
            "failed" or "error" => WorktreeRunStatus.Failed,
            "session_end" or "exit" => WorktreeRunStatus.Idle,
            _ => null
        };

        if (!nextStatus.HasValue && !isSessionStart)
        {
            return;
        }

        // A just-started agent has no conversation yet: keep the last real one as the resume target.
        sessionId = AgentReviewRules.KeepUnlessSessionStart(evt, sessionId);
        transcriptPath = AgentReviewRules.KeepUnlessSessionStart(evt, transcriptPath);
        // Agent type and session id move together, so a resume never pairs one agent with another's id.
        var parsedAgent = isSessionStart ? null : ParseAgentType(agentTypeRaw);
        var normCwd = NormalizeHookPath(cwd);
        var now = DateTimeOffset.Now;

        _stateStore.Update(state =>
        {
            var worktrees = state.Worktrees.ToList();
            var wtIndex = -1;
            if (!string.IsNullOrWhiteSpace(wtId))
            {
                wtIndex = worktrees.FindIndex(w => string.Equals(w.Id, wtId, StringComparison.OrdinalIgnoreCase));
            }
            if (wtIndex < 0 && !string.IsNullOrEmpty(normCwd))
            {
                wtIndex = worktrees.FindIndex(w => !string.IsNullOrWhiteSpace(w.Path) &&
                    string.Equals(NormalizeHookPath(w.Path), normCwd, StringComparison.OrdinalIgnoreCase));
            }

            if (wtIndex >= 0)
            {
                var wt = worktrees[wtIndex];
                var resolvedStatus = isSessionStart
                    ? (wt.RunStatus == WorktreeRunStatus.Running ? WorktreeRunStatus.Running : WorktreeRunStatus.Idle)
                    : nextStatus!.Value;
                worktrees[wtIndex] = wt with
                {
                    RunStatus = resolvedStatus,
                    RunNeedsReview = AgentReviewRules.Next(wt.RunNeedsReview, wt.RunStatus, resolvedStatus),
                    RunAgentType = parsedAgent ?? wt.RunAgentType,
                    RunSessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : wt.RunSessionId,
                    RunSummary = !string.IsNullOrWhiteSpace(summary) ? summary : wt.RunSummary,
                    RunTranscriptPath = !string.IsNullOrWhiteSpace(transcriptPath) ? transcriptPath : wt.RunTranscriptPath,
                    RunStartedAt = resolvedStatus == WorktreeRunStatus.Running ? now : wt.RunStartedAt,
                    RunCompletedAt = resolvedStatus is WorktreeRunStatus.Completed or WorktreeRunStatus.Failed
                        ? now
                        : (resolvedStatus == WorktreeRunStatus.Running ? null : wt.RunCompletedAt)
                };
                return state with { Worktrees = worktrees };
            }

            var projects = state.Projects.ToList();
            var projIndex = -1;
            if (!string.IsNullOrWhiteSpace(projId))
            {
                projIndex = projects.FindIndex(p => string.Equals(p.Id, projId, StringComparison.OrdinalIgnoreCase));
            }
            if (projIndex < 0 && !string.IsNullOrEmpty(normCwd))
            {
                projIndex = projects.FindIndex(p => !string.IsNullOrWhiteSpace(p.RootPath) &&
                    string.Equals(NormalizeHookPath(p.RootPath), normCwd, StringComparison.OrdinalIgnoreCase));
            }

            if (projIndex >= 0)
            {
                var proj = projects[projIndex];
                var resolvedStatus = isSessionStart
                    ? (proj.RunStatus == WorktreeRunStatus.Running ? WorktreeRunStatus.Running : WorktreeRunStatus.Idle)
                    : nextStatus!.Value;
                projects[projIndex] = proj with
                {
                    RunStatus = resolvedStatus,
                    RunNeedsReview = AgentReviewRules.Next(proj.RunNeedsReview, proj.RunStatus, resolvedStatus),
                    RunAgentType = parsedAgent ?? proj.RunAgentType,
                    RunSessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : proj.RunSessionId,
                    // Buffered hooks come from the Grove-filtered hook script, so a new id here is Grove-owned.
                    RunSessionFromGrove = !string.IsNullOrWhiteSpace(sessionId) || proj.RunSessionFromGrove,
                    RunTranscriptPath = !string.IsNullOrWhiteSpace(transcriptPath) ? transcriptPath : proj.RunTranscriptPath
                };
                return state with { Projects = projects };
            }

            return null;
        });
    }

    private static AgentType? ParseAgentType(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "claude" => AgentType.Claude,
        "codex" => AgentType.Codex,
        "antigravity" or "agy" => AgentType.Agy,
        _ => null
    };

    private static string NormalizeHookPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private bool HasRunningHookTarget() => _runningHookTargets.Values.Any(v => v);

    private void EvaluateOrphanIdleShutdown()
    {
        if (_orphanIdleShutdownDelay == Timeout.InfiniteTimeSpan || _orphanIdleShutdownDelay <= TimeSpan.Zero)
        {
            return;
        }

        lock (_idleSync)
        {
            _orphanTimerCts?.Cancel();
            _orphanTimerCts?.Dispose();
            _orphanTimerCts = null;

            if (_disposed || _sessions.IsEmpty || TotalClientCount > 0 || HasRunningHookTarget())
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _orphanTimerCts = cts;
            var delay = _orphanIdleShutdownDelay;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.Token.IsCancellationRequested)
                    {
                        if (_sessions.IsEmpty || TotalClientCount > 0 || HasRunningHookTarget())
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
                                !HasRunningHookTarget())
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
        var json = JsonSerializer.Serialize(message, GroveTerminalDaemonProtocol.JsonOptions);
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
        public Guid Id { get; } = Guid.NewGuid();
        public StreamWriter Writer { get; }
        public SemaphoreSlim WriteLock { get; }
        public int Cols { get; set; }
        public int Rows { get; set; }

        public DaemonClientSubscriber(StreamWriter writer, SemaphoreSlim writeLock)
        {
            Writer = writer;
            WriteLock = writeLock;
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
        private readonly ConcurrentDictionary<Guid, DaemonClientSubscriber> _subscribers = new();
        private bool _disposed;

        public string SessionKey { get; }
        public string WorkingDirectory { get; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastActivityUtc { get; private set; } = DateTimeOffset.UtcNow;
        public int ClientCount => _subscribers.Count;
        public bool IsRunning => !_disposed && _session.IsRunning;
        public bool IsDisposed => _disposed;
        public string ShellDisplayName => _session.ShellDisplayName;

        public ManagedDaemonSession(
            string sessionKey,
            string workingDirectory,
            IPowerShellSession session,
            int replayBufferMaxChars,
            Action<string, int> onSessionExited)
        {
            SessionKey = sessionKey;
            WorkingDirectory = workingDirectory;
            _session = session;
            _replayBufferMaxChars = replayBufferMaxChars;
            _onSessionExited = onSessionExited;

            _session.OutputReceived += OnOutputReceived;
            _session.Exited += OnExited;
        }

        public void Start()
        {
            LastActivityUtc = DateTimeOffset.UtcNow;
            _session.Start();
        }

        public (string Replay, bool IsRunning, string ShellDisplayName) AttachSubscriber(DaemonClientSubscriber subscriber, int cols = 0, int rows = 0)
        {
            lock (_bufferSync)
            {
                if (cols > 0) subscriber.Cols = cols;
                if (rows > 0) subscriber.Rows = rows;
                _subscribers[subscriber.Id] = subscriber;
                ApplyEffectiveSizeLocked();
                return (_replayBuffer.ToString(), _session.IsRunning, _session.ShellDisplayName);
            }
        }

        public void DetachSubscriber(Guid subscriberId)
        {
            lock (_bufferSync)
            {
                _subscribers.TryRemove(subscriberId, out _);
                ApplyEffectiveSizeLocked();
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

        private void ApplyEffectiveSizeLocked()
        {
            var sized = _subscribers.Values.Where(s => s.Cols > 0 && s.Rows > 0).ToList();
            if (sized.Count == 0)
            {
                return;
            }

            // tmux-style multi-client mirroring: fit ConPTY to the smallest attached viewport
            // so neither WPF UI nor TUI clips or loses lines when both mirror the same session.
            var minCols = sized.Min(s => s.Cols);
            var minRows = sized.Min(s => s.Rows);
            _session.Resize(minCols, minRows);
        }

        public Task SendInputAsync(string data)
        {
            LastActivityUtc = DateTimeOffset.UtcNow;
            _agentPresence.OnInput(data);
            return _session.SendInputAsync(data);
        }

        public void Resize(int cols, int rows) => _session.Resize(cols, rows);

        public void Restart()
        {
            lock (_bufferSync)
            {
                _replayBuffer.Clear();
            }

            _session.Restart();
        }

        public DaemonSessionInfo ToInfo() => new(
            SessionKey,
            WorkingDirectory,
            IsRunning,
            ShellDisplayName,
            _subscribers.Count,
            CreatedAt,
            _agentPresence.ActiveAgent?.ToString());

        private readonly AgentPresenceTracker _agentPresence = new();

        public void NoteLaunchCommand(string? startupCommand) => _agentPresence.OnLaunchCommand(startupCommand);

        private void OnOutputReceived(object? sender, string chunk)
        {
            if (string.IsNullOrEmpty(chunk))
            {
                return;
            }

            _agentPresence.OnOutput(chunk);

            List<DaemonClientSubscriber> targets;
            lock (_bufferSync)
            {
                LastActivityUtc = DateTimeOffset.UtcNow;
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

                targets = _subscribers.Values.ToList();
            }

            if (targets.Count == 0)
            {
                return;
            }

            var msg = new DaemonServerMessage("output", SessionKey: SessionKey, Data: chunk);
            foreach (var sub in targets)
            {
                _ = SendOrPruneAsync(sub, msg);
            }
        }

        private void OnExited(object? sender, int exitCode)
        {
            var msg = new DaemonServerMessage("exited", SessionKey: SessionKey, ExitCode: exitCode);
            foreach (var sub in _subscribers.Values.ToList())
            {
                _ = SendOrPruneAsync(sub, msg);
            }

            _onSessionExited(SessionKey, exitCode);
        }

        private async Task SendOrPruneAsync(DaemonClientSubscriber sub, DaemonServerMessage msg)
        {
            if (!await sub.TrySendAsync(msg).ConfigureAwait(false))
            {
                _subscribers.TryRemove(sub.Id, out _);
            }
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
            _subscribers.Clear();
            _session.Dispose();
        }
    }
}
