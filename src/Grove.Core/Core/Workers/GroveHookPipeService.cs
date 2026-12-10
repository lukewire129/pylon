using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Microsoft.Extensions.Hosting;

namespace Grove.Core.Core.Workers;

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
    string? BranchName = null)
{
    public AgentHookEventRequest ToRequest() => new(
        Event, AgentType, WorktreeId, Cwd, SessionId, TranscriptPath, SessionTitle, Summary, IsResume, ProjectId, BranchName);
}

/// <summary>
/// Shared hook event processor used by both Named Pipe IPC and HTTP hook endpoints.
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

    public AgentHookEventResponse Handle(AgentHookEventRequest payload)
    {
        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.ReviewedEvent, StringComparison.OrdinalIgnoreCase))
        {
            var cleared = _workspaceState.MarkAgentRunReviewed(payload.WorktreeId, payload.ProjectId);
            return new AgentHookEventResponse(cleared, payload.WorktreeId, WorktreeRunStatus.Idle, Message: "reviewed", ProjectId: payload.ProjectId);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.CreateWorktreeEvent, StringComparison.OrdinalIgnoreCase))
        {
            return CreateWorktree(_workspaceState, payload);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.ForgetWorktreeEvent, StringComparison.OrdinalIgnoreCase))
        {
            var removed = !string.IsNullOrWhiteSpace(payload.WorktreeId) && _workspaceState.DeleteWorktree(payload.WorktreeId);
            return new AgentHookEventResponse(removed, payload.WorktreeId, WorktreeRunStatus.Idle, Message: "forgotten");
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.ForgetProjectEvent, StringComparison.OrdinalIgnoreCase))
        {
            // Same guard as the cleanup check: never drop a project that still has worktrees.
            var removed = !string.IsNullOrWhiteSpace(payload.ProjectId) &&
                          _workspaceState.GetAllWorktrees().All(w => !string.Equals(w.ProjectId, payload.ProjectId, StringComparison.OrdinalIgnoreCase)) &&
                          _workspaceState.DeleteProject(payload.ProjectId);
            return new AgentHookEventResponse(removed, null, WorktreeRunStatus.Idle, Message: "forgotten", ProjectId: payload.ProjectId);
        }

        var worktree = ResolveWorktreeForHook(payload.WorktreeId, payload.Cwd);
        if (worktree is null)
        {
            var project = ResolveProjectForHook(payload.ProjectId, payload.Cwd);
            if (project is null)
            {
                return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "No matching Grove worktree or project.");
            }

            return HandleProjectHookEvent(project, payload);
        }

        var eventName = (payload.Event ?? string.Empty).Trim().ToLowerInvariant();
        var agentType = ParseHookAgentType(payload.AgentType) ?? worktree.RunAgentType ?? AgentType.Claude;
        var now = DateTimeOffset.Now;

        var nextStatus = eventName switch
        {
            "prompt_submit" or "user_prompt_submit" or "running" => WorktreeRunStatus.Running,
            "notification" or "waiting" or "blocked" => WorktreeRunStatus.Waiting,
            "stop" or "turn_complete" or "completed" => WorktreeRunStatus.Completed,
            "failed" or "error" => WorktreeRunStatus.Failed,
            "session_start" => worktree.RunStatus == WorktreeRunStatus.Running ? WorktreeRunStatus.Running : WorktreeRunStatus.Idle,
            _ => worktree.RunStatus
        };

        var workStatus = nextStatus switch
        {
            WorktreeRunStatus.Running => WorkStatus.InProgress,
            WorktreeRunStatus.Waiting => WorkStatus.PendingApproval,
            _ => (WorkStatus?)null
        };

        var updated = _workspaceState.UpdateWorktreeRunState(
            worktree.Id,
            nextStatus,
            // agent type and session id move together, so a resume never pairs one agent with another's id
            runAgentType: eventName == "session_start" ? null : agentType,
            runSessionId: AgentReviewRules.KeepUnlessSessionStart(eventName, payload.SessionId),
            runSummary: !string.IsNullOrWhiteSpace(payload.Summary) ? payload.Summary : null,
            runStartedAt: nextStatus == WorktreeRunStatus.Running ? now : null,
            runCompletedAt: nextStatus is WorktreeRunStatus.Completed or WorktreeRunStatus.Failed ? now : null,
            workStatus: workStatus,
            clearCompletedAt: nextStatus == WorktreeRunStatus.Running,
            persist: true,
            runTranscriptPath: AgentReviewRules.KeepUnlessSessionStart(eventName, payload.TranscriptPath)) ?? worktree;

        if (!string.IsNullOrWhiteSpace(payload.SessionTitle))
        {
            _workspaceState.UpdateWorktreeSessionTitle(updated.Id, payload.SessionTitle);
        }

        var effectiveTranscriptPath = !string.IsNullOrWhiteSpace(payload.TranscriptPath)
            ? payload.TranscriptPath
            : updated.RunTranscriptPath;
        if (!string.IsNullOrWhiteSpace(effectiveTranscriptPath))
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
            var work = _workspaceState.GetTicket(updated.TicketId);
            var siblings = _workspaceState.GetWorktreesForTicket(updated.TicketId)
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

    private AgentHookEventResponse HandleProjectHookEvent(ProjectModel project, AgentHookEventRequest payload)
    {
        var eventName = (payload.Event ?? string.Empty).Trim().ToLowerInvariant();
        var agentType = ParseHookAgentType(payload.AgentType) ?? project.RunAgentType ?? AgentType.Claude;

        var nextStatus = eventName switch
        {
            "prompt_submit" or "user_prompt_submit" or "running" => WorktreeRunStatus.Running,
            "notification" or "waiting" or "blocked" => WorktreeRunStatus.Waiting,
            "stop" or "turn_complete" or "completed" => WorktreeRunStatus.Completed,
            "failed" or "error" => WorktreeRunStatus.Failed,
            "session_start" => project.RunStatus == WorktreeRunStatus.Running ? WorktreeRunStatus.Running : WorktreeRunStatus.Idle,
            _ => project.RunStatus
        };

        var updated = _workspaceState.UpdateProjectRunState(
            project.Id,
            nextStatus,
            // agent type and session id move together, so a resume never pairs one agent with another's id
            runAgentType: eventName == "session_start" ? null : agentType,
            runSessionId: AgentReviewRules.KeepUnlessSessionStart(eventName, payload.SessionId),
            runTranscriptPath: AgentReviewRules.KeepUnlessSessionStart(eventName, payload.TranscriptPath),
            // Always persist: the `grove` TUI reads run status from state.json, not from this process.
            persist: true) ?? project;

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
        if (!string.IsNullOrWhiteSpace(projTranscriptPath))
        {
            _worktreeContextService.RecordUsageFromTranscript(syntheticWt.Id, agentType, updated.RunSessionId, projTranscriptPath);
        }

        string? additionalContext = null;
        string? contextFilePath = null;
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

    /// <summary>Creates a new branch + worktree for a project and registers it (shared with the TUI's offline path).</summary>
    public static AgentHookEventResponse CreateWorktree(IWorkspaceStateService state, AgentHookEventRequest payload)
    {
        var branch = payload.BranchName?.Trim();
        if (string.IsNullOrWhiteSpace(payload.ProjectId) || string.IsNullOrWhiteSpace(branch))
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "프로젝트와 브랜치 이름이 필요합니다.");
        }

        var name = branch.Replace('/', '-').Replace('\\', '-');
        var (wt, git) = state.CreateGitWorktreeAsync(payload.ProjectId, name, branch, createNewBranch: true,
            baseBranch: null, targetPath: null, purpose: null, ticketId: null).GetAwaiter().GetResult();
        return wt is null
            ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"워크트리를 만들지 못했습니다: {git.Message}", ProjectId: payload.ProjectId)
            : new AgentHookEventResponse(true, wt.Id, WorktreeRunStatus.Idle, Message: $"워크트리 '{wt.Name}' ({wt.BranchName}) 생성 완료", ProjectId: payload.ProjectId);
    }

    private WorktreeModel? ResolveWorktreeForHook(string? worktreeId, string? cwd)
    {
        if (!string.IsNullOrWhiteSpace(worktreeId))
        {
            var byId = _workspaceState.GetWorktree(worktreeId.Trim());
            if (byId is not null)
            {
                return byId;
            }
        }

        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        string normalizedCwd;
        try
        {
            normalizedCwd = Path.GetFullPath(cwd.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }

        WorktreeModel? bestMatch = null;
        var bestLength = -1;
        foreach (var wt in _workspaceState.GetAllWorktrees())
        {
            if (string.IsNullOrWhiteSpace(wt.Path))
            {
                continue;
            }

            try
            {
                var normalizedWt = Path.GetFullPath(wt.Path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var isExact = string.Equals(normalizedCwd, normalizedWt, StringComparison.OrdinalIgnoreCase);
                var isSubdir = normalizedCwd.StartsWith(normalizedWt + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if ((isExact || isSubdir) && normalizedWt.Length > bestLength)
                {
                    bestMatch = wt;
                    bestLength = normalizedWt.Length;
                }
            }
            catch
            {
                // Ignore invalid paths
            }
        }

        return bestMatch;
    }

    private ProjectModel? ResolveProjectForHook(string? projectId, string? cwd)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var byId = _workspaceState.GetProject(projectId.Trim());
            if (byId is not null)
            {
                return byId;
            }
        }

        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        string normalizedCwd;
        try
        {
            normalizedCwd = Path.GetFullPath(cwd.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }

        ProjectModel? bestMatch = null;
        var bestLength = -1;
        foreach (var proj in _workspaceState.GetAllProjects())
        {
            if (string.IsNullOrWhiteSpace(proj.RootPath))
            {
                continue;
            }

            try
            {
                var normalizedRoot = Path.GetFullPath(proj.RootPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var isExact = string.Equals(normalizedCwd, normalizedRoot, StringComparison.OrdinalIgnoreCase);
                var isSubdir = normalizedCwd.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if ((isExact || isSubdir) && normalizedRoot.Length > bestLength)
                {
                    bestMatch = proj;
                    bestLength = normalizedRoot.Length;
                }
            }
            catch
            {
                // Ignore invalid paths
            }
        }

        return bestMatch;
    }

    private static AgentType? ParseHookAgentType(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "claude" or "claude-code" => AgentType.Claude,
            "codex" or "openai-codex" => AgentType.Codex,
            "agy" or "antigravity" or "antigravity-cli" => AgentType.Agy,
            "copilot" => AgentType.Copilot,
            _ => null
        };
    }
}

/// <summary>
/// Port-free Windows Named Pipe IPC server (`\\.\pipe\grove-hooks`) for agent lifecycle hooks.
/// Uses Byte-mode NDJSON streaming (no fixed packet size cap) so hooks work without binding any TCP port.
/// </summary>
public sealed class GroveHookPipeService : BackgroundService, ILocalApiInfo
{
    public const string DefaultPipeName = "grove-hooks";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly AgentHookProcessor _processor;
    private readonly bool _publishRuntimeFile;

    public string PipeName { get; }
    public string BaseUrl => $"pipe://{PipeName}";
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning { get; private set; }

    public event EventHandler? Ready;

    public GroveHookPipeService(
        IWorkspaceStateService workspaceState,
        IWorktreeContextService? worktreeContextService = null,
        string? pipeName = null,
        bool publishRuntimeFile = false)
    {
        _processor = new AgentHookProcessor(workspaceState, worktreeContextService ?? new WorktreeContextService());
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName.Trim();
        _publishRuntimeFile = publishRuntimeFile;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IsRunning = true;
        WriteRuntimeInfoIfEnabled();
        Ready?.Invoke(this, EventArgs.Empty);

        if (_publishRuntimeFile)
        {
            _ = Task.Run(() => DrainBufferedHooksAsync(cancellationToken: stoppingToken), CancellationToken.None);
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                try
                {
                    await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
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

                _ = HandleClientAsync(server, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal graceful shutdown
        }
        finally
        {
            IsRunning = false;
            DeleteRuntimeInfoIfEnabled();
        }
    }

    public async Task<int> DrainBufferedHooksAsync(
        string daemonPipeName = GroveTerminalDaemonProtocol.DefaultPipeName,
        CancellationToken cancellationToken = default)
    {
        var buffered = await GroveTerminalDaemonClient
            .DrainBufferedHooksAsync(daemonPipeName, timeoutMs: 1000, cancellationToken)
            .ConfigureAwait(false);

        var applied = 0;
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
            var dir = Path.GetDirectoryName(GrovePaths.RuntimeInfoFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new
            {
                pipeName = PipeName,
                token = SessionToken,
                updatedAt = DateTimeOffset.Now
            });
            File.WriteAllText(GrovePaths.RuntimeInfoFilePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
            if (File.Exists(GrovePaths.RuntimeInfoFilePath))
            {
                File.Delete(GrovePaths.RuntimeInfoFilePath);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
