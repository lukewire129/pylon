using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Workers;

public sealed record PipeHookEnvelope(
    string? Token,
    string Event,
    string? AgentType = null,
    string? WorktreeId = null,
    string? Cwd = null,
    string? SessionId = null,
    string? TranscriptPath = null,
    string? SessionTitle = null,
    string? Summary = null,
    bool IsResume = false,
    string? ProjectId = null,
    string? BranchName = null,
    string? Direction = null,
    string? OriginKey = null,
    string? HandoffFile = null,
    // The Pylon terminal the hook ran in (the hook script sends PYLON_TERMINAL_KEY). Without it the app could
    // not tell two agents in one folder apart by terminal and fell back to their session ids.
    string? TerminalKey = null,
    string? PermissionMode = null,
    string? Model = null,
    string? Effort = null)
{
    public AgentHookEventRequest ToRequest() => new(
        Event, AgentType, WorktreeId, Cwd, SessionId, TranscriptPath, SessionTitle, Summary, IsResume, ProjectId, BranchName,
        Direction, OriginKey, HandoffFile, TerminalKey, PermissionMode, Model, Effort);
}

/// <summary>
/// Hook event processor used by Named Pipe IPC for agent lifecycle state reporting.
/// </summary>
public sealed class AgentHookProcessor
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly IWorktreeContextService _worktreeContextService;

    public AgentHookProcessor(
        IWorkspaceStateService workspaceState,
        IWorktreeContextService worktreeContextService)
    {
        _workspaceState = workspaceState;
        _worktreeContextService = worktreeContextService;
    }

    /// <summary>Set by the app: opens a card in the UI (the processor itself has no UI). Null in the daemon / tests.</summary>
    public Func<AgentHookEventRequest, AgentHookEventResponse>? CardOpener { get; set; }

    /// <summary>Set by the app: reloads scratch pads from disk after the CLI mutates them.</summary>
    public Func<AgentHookEventResponse>? ScratchRefresher { get; set; }

    /// <summary>Set by the app: reloads delegation state from disk after the CLI mutates it.</summary>
    public Func<AgentHookEventResponse>? DelegationRefresher { get; set; }

    /// <summary>
    /// Set by the app when the terminal daemon is enabled: reports the agent seen on a hook's terminal key
    /// so <c>pylon agent list</c> recognizes agents whose launch/title detection missed them (e.g. agy).
    /// </summary>
    public Action<string, AgentType>? AgentObserved { get; set; }

    /// <summary>
    /// Set by the app: reports permission mode / model / effort telemetry observed on a hook event
    /// so matching terminal panes update their bottom-right status footer immediately.
    /// </summary>
    public Action<string?, string?, string?, AgentType?, string?, string?, string?>? SessionTelemetryObserved { get; set; }

    public AgentHookEventResponse Handle(AgentHookEventRequest payload)
    {
        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.OpenCardEvent, StringComparison.OrdinalIgnoreCase))
        {
            return CardOpener is null
                ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "카드를 열려면 Pylon 앱이 실행 중이어야 합니다.")
                : CardOpener(payload);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.RefreshScratchEvent, StringComparison.OrdinalIgnoreCase))
        {
            return ScratchRefresher is null
                ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "Pylon 앱이 실행 중이 아닙니다.")
                : ScratchRefresher();
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.RefreshDelegationsEvent, StringComparison.OrdinalIgnoreCase))
        {
            return DelegationRefresher is null
                ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "Pylon 앱이 실행 중이 아닙니다.")
                : DelegationRefresher();
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.ReviewedEvent, StringComparison.OrdinalIgnoreCase))
        {
            var cleared = _workspaceState.MarkAgentRunReviewed(payload.WorktreeId, payload.ProjectId);
            return new AgentHookEventResponse(cleared, payload.WorktreeId, WorktreeRunStatus.Idle, Message: "reviewed", ProjectId: payload.ProjectId);
        }

        var facts = ToFacts(payload);
        if (!AgentRunRules.IsLifecycleEvent(facts.Event))
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"Unsupported hook event '{facts.Event}'.");
        }

        NotifyAgentObserved(payload.TerminalKey, facts);
        NotifySessionTelemetry(payload, facts);

        var (worktree, project) = AgentRunRules.ResolveTarget(
            payload.WorktreeId, payload.ProjectId, payload.Cwd, _workspaceState.GetAllWorktrees(), _workspaceState.GetAllProjects());
        if (worktree is null)
        {
            if (project is null)
            {
                return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "No matching Pylon worktree or project.");
            }

            return HandleProjectHookEvent(project, payload, facts);
        }

        var eventName = facts.Event;
        var agentType = facts.Agent ?? worktree.RunAgentType ?? AgentType.Claude;
        var updated = _workspaceState.ApplyAgentHook(worktree.Id, facts) ?? worktree;

        if (!string.IsNullOrWhiteSpace(payload.SessionTitle))
        {
            _workspaceState.UpdateWorktreeSessionTitle(updated.Id, payload.SessionTitle);
        }

        var effectiveTranscriptPath = !string.IsNullOrWhiteSpace(payload.TranscriptPath)
            ? payload.TranscriptPath
            : updated.RunTranscriptPath;
        if (eventName != AgentRunRules.ToolResumeEvent && !string.IsNullOrWhiteSpace(effectiveTranscriptPath))
        {
            _worktreeContextService.RecordUsageFromTranscript(updated.Id, agentType, updated.RunSessionId, effectiveTranscriptPath);
        }

        string? additionalContext = null;
        string? contextFilePath = null;

        if (eventName is "stop" or "turn_complete" or "completed")
        {
            var snapshot = _worktreeContextService.UpdateFromHook(
                updated,
                agentType,
                updated.RunSessionId,
                effectiveTranscriptPath,
                explicitSummary: payload.Summary);
            contextFilePath = snapshot.ContextFilePath;
        }
        else if (eventName == "session_start")
        {
            var work = _workspaceState.GetWork(updated.WorkId);
            var siblings = _workspaceState.GetWorktreesForWork(updated.WorkId)
                .Select(wt =>
                {
                    var projName = _workspaceState.GetProject(wt.ProjectId)?.Name ?? wt.ProjectId;
                    return (projName, wt);
                })
                .ToList();

            additionalContext = _worktreeContextService.BuildSessionStartContext(
                updated,
                agentType,
                payload.IsResume,
                work?.Title,
                siblings);
            contextFilePath = _worktreeContextService.GetSnapshot(updated.Id)?.ContextFilePath;
        }

        return new AgentHookEventResponse(
            Matched: true,
            WorktreeId: updated.Id,
            Status: updated.RunStatus,
            AdditionalContext: additionalContext,
            ContextFilePath: contextFilePath,
            Message: $"Hook '{eventName}' applied to worktree '{updated.Name}'.");
    }

    private AgentHookEventResponse HandleProjectHookEvent(ProjectModel project, AgentHookEventRequest payload, AgentHookFacts facts)
    {
        var eventName = facts.Event;
        var agentType = facts.Agent ?? project.RunAgentType ?? AgentType.Claude;
        var updated = _workspaceState.ApplyAgentHookToProject(project.Id, facts) ?? project;

        var syntheticWt = new WorktreeModel(
            $"proj-{updated.Id}",
            updated.Id,
            string.Empty,
            updated.Name,
            updated.DefaultBranch,
            updated.RootPath,
            string.Empty,
            updated.Description,
            WorkStatus.InProgress,
            0,
            0,
            updated.IsRealPath,
            RunStatus: updated.RunStatus,
            RunAgentType: updated.RunAgentType,
            RunSessionId: updated.RunSessionId,
            RunTranscriptPath: updated.RunTranscriptPath);

        var projTranscriptPath = !string.IsNullOrWhiteSpace(payload.TranscriptPath)
            ? payload.TranscriptPath
            : updated.RunTranscriptPath;
        if (eventName != AgentRunRules.ToolResumeEvent && !string.IsNullOrWhiteSpace(projTranscriptPath))
        {
            _worktreeContextService.RecordUsageFromTranscript(syntheticWt.Id, agentType, updated.RunSessionId, projTranscriptPath);
        }

        string? additionalContext = null;
        string? contextFilePath = null;
        var isScratch = ScratchFolder.IsScratch(updated.RootPath);
        if (eventName is "stop" or "turn_complete" or "completed")
        {
            var snapshot = _worktreeContextService.UpdateFromHook(
                syntheticWt,
                agentType,
                updated.RunSessionId,
                projTranscriptPath,
                explicitSummary: payload.Summary);
            contextFilePath = snapshot.ContextFilePath;
        }
        else if (eventName == "session_start" && isScratch)
        {
            additionalContext = ScratchContext.BuildSessionStartContext(updated.RootPath, payload.IsResume);
        }
        else if (eventName == "session_start")
        {
            additionalContext = _worktreeContextService.BuildSessionStartContext(
                syntheticWt,
                agentType,
                payload.IsResume,
                updated.Name);
            contextFilePath = _worktreeContextService.GetSnapshot(syntheticWt.Id)?.ContextFilePath;
        }

        return new AgentHookEventResponse(
            Matched: true,
            WorktreeId: null,
            Status: updated.RunStatus,
            AdditionalContext: additionalContext,
            ContextFilePath: contextFilePath,
            Message: $"Hook '{eventName}' applied to project '{updated.Name}'.",
            ProjectId: updated.Id);
    }

    /// <summary>
    /// Creates a new branch + worktree for a project and registers it (in-process helper for the desktop app).
    /// Does not run .pylon/setup.ps1. That file is whatever the new checkout contains, and this path has
    /// no confirmation UI, so the script stays unrun. The desktop shell is the only launcher, and it asks first.
    /// </summary>
    public static AgentHookEventResponse CreateWorktree(IWorkspaceStateService state, string? projectId, string? branchName)
    {
        var branch = branchName?.Trim();
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(branch))
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "프로젝트와 브랜치 이름이 필요합니다.");
        }

        var name = branch.Replace('/', '-').Replace('\\', '-');
        var (wt, git) = state.CreateGitWorktreeAsync(projectId, name, branch, createNewBranch: true,
            baseBranch: null, targetPath: null, purpose: null, workId: null).GetAwaiter().GetResult();
        return wt is null
            ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"워크트리를 만들지 못했습니다: {git.Message}", ProjectId: projectId)
            : new AgentHookEventResponse(true, wt.Id, WorktreeRunStatus.Idle, Message: $"워크트리 '{wt.Name}' ({wt.BranchName}) 생성 완료", ProjectId: projectId);
    }

    private void NotifyAgentObserved(string? terminalKey, AgentHookFacts facts)
    {
        if (AgentObserved is null ||
            string.IsNullOrWhiteSpace(terminalKey) ||
            facts.Agent is not { } agent ||
            facts.Event is AgentRunRules.SessionEndEvent or "exit" or AgentRunRules.ToolResumeEvent)
        {
            return;
        }

        AgentObserved(terminalKey.Trim(), agent);
    }

    private void NotifySessionTelemetry(AgentHookEventRequest payload, AgentHookFacts facts)
    {
        if (SessionTelemetryObserved is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(payload.PermissionMode) &&
            string.IsNullOrWhiteSpace(payload.Model) &&
            string.IsNullOrWhiteSpace(payload.Effort))
        {
            return;
        }

        SessionTelemetryObserved(
            payload.TerminalKey,
            payload.WorktreeId,
            payload.Cwd,
            facts.Agent,
            payload.PermissionMode,
            payload.Model,
            payload.Effort);
    }

    private static AgentHookFacts ToFacts(AgentHookEventRequest payload) =>
        AgentHookFacts.From(payload.Event, payload.AgentType, payload.SessionId, payload.TranscriptPath, payload.Summary, DateTimeOffset.Now, payload.TerminalKey);
}

/// <summary>
/// Port-free Windows Named Pipe IPC server (`\\.\pipe\pylon-hooks`) for agent lifecycle hooks.
/// Uses Byte-mode NDJSON streaming (no fixed packet size cap) so hooks work without binding any TCP port.
/// </summary>
public sealed class PylonHookPipeService : ILocalApiInfo, IDisposable
{
    public const string DefaultPipeName = "pylon-hooks";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly AgentHookProcessor _processor;
    private readonly bool _publishRuntimeFile;
    private readonly string _runtimeInfoFilePath;
    private Task? _executeTask;
    private CancellationTokenSource? _stoppingCts;

    public string PipeName { get; }
    public string BaseUrl => $"pipe://{PipeName}";
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning { get; private set; }

    /// <summary>The app's handler for `open_card` requests (see <see cref="AgentHookProcessor.CardOpener"/>).</summary>
    public Func<AgentHookEventRequest, AgentHookEventResponse>? CardOpener
    {
        get => _processor.CardOpener;
        set => _processor.CardOpener = value;
    }

    /// <summary>The app's handler for `refresh_scratch` requests from the CLI.</summary>
    public Func<AgentHookEventResponse>? ScratchRefresher
    {
        get => _processor.ScratchRefresher;
        set => _processor.ScratchRefresher = value;
    }

    /// <summary>The app's handler for `refresh_delegations` requests from the CLI.</summary>
    public Func<AgentHookEventResponse>? DelegationRefresher
    {
        get => _processor.DelegationRefresher;
        set => _processor.DelegationRefresher = value;
    }

    /// <summary>The app's handler for syncing hook-observed agents to the terminal daemon.</summary>
    public Action<string, AgentType>? AgentObserved
    {
        get => _processor.AgentObserved;
        set => _processor.AgentObserved = value;
    }

    /// <summary>The app's handler for hook-observed mode/model/effort telemetry.</summary>
    public Action<string?, string?, string?, AgentType?, string?, string?, string?>? SessionTelemetryObserved
    {
        get => _processor.SessionTelemetryObserved;
        set => _processor.SessionTelemetryObserved = value;
    }

    public event EventHandler? Ready;

    public PylonHookPipeService(
        IWorkspaceStateService workspaceState,
        IWorktreeContextService? worktreeContextService = null,
        string? pipeName = null,
        bool publishRuntimeFile = false,
        string? runtimeInfoFilePath = null)
    {
        _processor = new AgentHookProcessor(workspaceState, worktreeContextService ?? new WorktreeContextService());
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName.Trim();
        _publishRuntimeFile = publishRuntimeFile;
        _runtimeInfoFilePath = string.IsNullOrWhiteSpace(runtimeInfoFilePath)
            ? PylonPaths.RuntimeInfoFilePath
            : runtimeInfoFilePath.Trim();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stoppingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _executeTask = ExecuteAsync(_stoppingCts.Token);
        return _executeTask.IsCompleted ? _executeTask : Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_executeTask is null)
        {
            return;
        }

        try
        {
            _stoppingCts?.Cancel();
        }
        finally
        {
            var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(s => ((TaskCompletionSource<object>)s!).TrySetResult(null!), tcs);
            await Task.WhenAny(_executeTask, tcs.Task).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        try
        {
            _stoppingCts?.Cancel();
        }
        catch
        {
            // Ignore disposal races.
        }

        _stoppingCts?.Dispose();
    }

    private async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IsRunning = true;
        NamedPipeServerStream? pendingServer = null;
        Task? pendingAccept = null;

        try
        {
            // Arm the first listening pipe instance before announcing readiness or writing runtime.json,
            // so an immediate ConnectAsync cannot race server creation under heavy CI load.
            pendingServer = NamedPipeSecurity.CreateUserOnlyServer(PipeName);
            pendingAccept = pendingServer.WaitForConnectionAsync(stoppingToken);

            WriteRuntimeInfoIfEnabled();
            Ready?.Invoke(this, EventArgs.Empty);

            if (_publishRuntimeFile)
            {
                _ = Task.Run(() => DrainBufferedHooksAsync(cancellationToken: stoppingToken), CancellationToken.None);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var server = pendingServer ?? NamedPipeSecurity.CreateUserOnlyServer(PipeName);
                var accept = pendingAccept ?? server.WaitForConnectionAsync(stoppingToken);
                pendingServer = null;
                pendingAccept = null;

                try
                {
                    await accept.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    await Task.Delay(100, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // Arm the next listening instance BEFORE responding to the connected client so a
                // back-to-back request cannot observe zero listening instances under ThreadPool load.
                if (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        pendingServer = NamedPipeSecurity.CreateUserOnlyServer(PipeName);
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
        }
        catch (OperationCanceledException)
        {
            // Normal graceful shutdown
        }
        finally
        {
            if (pendingServer is not null)
            {
                try { await pendingServer.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            if (pendingAccept is not null)
            {
                try { await pendingAccept.ConfigureAwait(false); } catch { }
            }

            IsRunning = false;
            DeleteRuntimeInfoIfEnabled();
        }
    }

    public async Task<int> DrainBufferedHooksAsync(
        string daemonPipeName = PylonTerminalDaemonProtocol.DefaultPipeName,
        CancellationToken cancellationToken = default)
    {
        var buffered = await PylonTerminalDaemonClient
            .DrainBufferedHooksAsync(daemonPipeName, timeoutMs: 1000, cancellationToken)
            .ConfigureAwait(false);

        var applied = 0;
        // The daemon journaled these when they arrived. Replaying them now would date yesterday's work as today.
        using (SessionJournalRecording.Suppress())
        {
            foreach (var raw in buffered)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                try
                {
                    var envelope = JsonSerializer.Deserialize<PipeHookEnvelope>(raw, JsonOptions);
                    if (envelope is null)
                    {
                        continue;
                    }

                    var result = _processor.Handle(envelope.ToRequest());
                    if (result.Matched)
                    {
                        applied++;
                    }
                }
                catch
                {
                    // Skip malformed buffered hook payloads without breaking subsequent entries.
                }
            }
        }

        return applied;
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken stoppingToken)
    {
        await using (server)
        {
            try
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                using var reader = new StreamReader(server, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                await using var writer = new StreamWriter(server, utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(stoppingToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var envelope = JsonSerializer.Deserialize<PipeHookEnvelope>(line, JsonOptions);
                AgentHookEventResponse response;
                if (envelope is null || !string.Equals(envelope.Token, SessionToken, StringComparison.Ordinal))
                {
                    response = new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "Invalid session token.");
                }
                else
                {
                    response = _processor.Handle(envelope.ToRequest());
                }

                var responseJson = JsonSerializer.Serialize(response, JsonOptions);
                await writer.WriteLineAsync(responseJson.AsMemory(), stoppingToken).ConfigureAwait(false);
                await writer.FlushAsync(stoppingToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnected or malformed hook clients
            }
        }
    }

    private void WriteRuntimeInfoIfEnabled()
    {
        if (!_publishRuntimeFile)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_runtimeInfoFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new
            {
                pipeName = PipeName,
                token = SessionToken,
                pid = Environment.ProcessId,
                updatedAt = DateTimeOffset.Now
            });
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var tempPath = $"{_runtimeInfoFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json, utf8NoBom);
                File.Move(tempPath, _runtimeInfoFilePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                File.WriteAllText(_runtimeInfoFilePath, json, utf8NoBom);
            }
        }
        catch
        {
            // Best-effort runtime discovery file
        }
    }

    private void DeleteRuntimeInfoIfEnabled()
    {
        if (!_publishRuntimeFile)
        {
            return;
        }

        try
        {
            if (!File.Exists(_runtimeInfoFilePath))
            {
                return;
            }

            // Only remove runtime.json when it still belongs to this instance, so closing an older
            // GUI window never wipes out a newer running instance's discovery file.
            using var doc = JsonDocument.Parse(File.ReadAllText(_runtimeInfoFilePath, Encoding.UTF8));
            var fileToken = doc.RootElement.TryGetProperty("token", out var tokenProp) ? tokenProp.GetString() : null;
            if (!string.Equals(fileToken, SessionToken, StringComparison.Ordinal))
            {
                return;
            }

            File.Delete(_runtimeInfoFilePath);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
