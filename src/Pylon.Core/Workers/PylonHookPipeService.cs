using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Microsoft.Extensions.Hosting;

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
    string? TerminalKey = null)
{
    public AgentHookEventRequest ToRequest() => new(
        Event, AgentType, WorktreeId, Cwd, SessionId, TranscriptPath, SessionTitle, Summary, IsResume, ProjectId, BranchName,
        Direction, OriginKey, HandoffFile, TerminalKey);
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

    /// <summary>Set by the app: opens a card in the UI (the processor itself has no UI). Null in the daemon / tests.</summary>
    public Func<AgentHookEventRequest, AgentHookEventResponse>? CardOpener { get; set; }

    /// <summary>
    /// Set by the app when the terminal daemon is enabled: reports the agent seen on a hook's terminal key
    /// so <c>pylon agent list</c> recognizes agents whose launch/title detection missed them (e.g. agy).
    /// </summary>
    public Action<string, AgentType>? AgentObserved { get; set; }

    public AgentHookEventResponse Handle(AgentHookEventRequest payload)
    {
        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.OpenCardEvent, StringComparison.OrdinalIgnoreCase))
        {
            return CardOpener is null
                ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "카드를 열려면 Pylon 앱이 실행 중이어야 합니다.")
                : CardOpener(payload);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.ReviewedEvent, StringComparison.OrdinalIgnoreCase))
        {
            var cleared = _workspaceState.MarkAgentRunReviewed(payload.WorktreeId, payload.ProjectId);
            return new AgentHookEventResponse(cleared, payload.WorktreeId, WorktreeRunStatus.Idle, Message: "reviewed", ProjectId: payload.ProjectId);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.CreateWorktreeEvent, StringComparison.OrdinalIgnoreCase))
        {
            return CreateWorktree(_workspaceState, payload);
        }

        if (string.Equals(payload.Event?.Trim(), AgentReviewRules.AddWorkspaceEvent, StringComparison.OrdinalIgnoreCase))
        {
            return AddWorkspace(_workspaceState, payload);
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

        var facts = ToFacts(payload);
        NotifyAgentObserved(payload.TerminalKey, facts);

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
    /// Registers the folder in <see cref="AgentHookEventRequest.Cwd"/> as a workspace, the way the desktop's
    /// "작업공간 추가" does (shared with the TUI's offline path). The folder must be an absolute path that exists:
    /// the sender resolves it, because a relative path would mean something else in this process.
    /// A folder that is already a workspace or a worktree is answered with that one, so the caller can open it.
    /// </summary>
    public static AgentHookEventResponse AddWorkspace(IWorkspaceStateService state, AgentHookEventRequest payload)
    {
        static AgentHookEventResponse Fail(string message) => new(false, null, WorktreeRunStatus.Idle, Message: message);

        var folder = payload.Cwd?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            return Fail("작업공간으로 추가할 폴더의 전체 경로가 필요합니다.");
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail($"폴더 경로가 올바르지 않습니다: {folder}");
        }

        if (!Directory.Exists(full))
        {
            return Fail($"폴더가 없습니다: {full}");
        }

        if (state.GetAllWorktrees().FirstOrDefault(w => WorkspacePath.IsSame(w.Path, full)) is { } worktree)
        {
            return new AgentHookEventResponse(true, worktree.Id, WorktreeRunStatus.Idle,
                Message: $"'{worktree.Name}'은(는) 이미 등록된 워크트리입니다.", ProjectId: worktree.ProjectId);
        }

        var known = state.GetAllProjects().Any(p => WorkspacePath.IsSame(p.RootPath, full));
        try
        {
            var project = state.RegisterLocalProjectAsync(full, activeWorkId: null).GetAwaiter().GetResult();
            return new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle,
                Message: known ? $"'{project.Name}'은(는) 이미 작업공간입니다." : $"작업공간 '{project.Name}'을(를) 추가했습니다.",
                ProjectId: project.Id);
        }
        catch (Exception ex)
        {
            return Fail($"작업공간을 추가하지 못했습니다: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates a new branch + worktree for a project and registers it (shared with the TUI's offline path).
    /// Does not run .pylon/setup.ps1. That file is whatever the new checkout contains, and this path has
    /// no confirmation UI, so the script stays unrun. The desktop shell is the only launcher, and it asks first.
    /// </summary>
    public static AgentHookEventResponse CreateWorktree(IWorkspaceStateService state, AgentHookEventRequest payload)
    {
        var branch = payload.BranchName?.Trim();
        if (string.IsNullOrWhiteSpace(payload.ProjectId) || string.IsNullOrWhiteSpace(branch))
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: "프로젝트와 브랜치 이름이 필요합니다.");
        }

        var name = branch.Replace('/', '-').Replace('\\', '-');
        var (wt, git) = state.CreateGitWorktreeAsync(payload.ProjectId, name, branch, createNewBranch: true,
            baseBranch: null, targetPath: null, purpose: null, workId: null).GetAwaiter().GetResult();
        return wt is null
            ? new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: $"워크트리를 만들지 못했습니다: {git.Message}", ProjectId: payload.ProjectId)
            : new AgentHookEventResponse(true, wt.Id, WorktreeRunStatus.Idle, Message: $"워크트리 '{wt.Name}' ({wt.BranchName}) 생성 완료", ProjectId: payload.ProjectId);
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

    private static AgentHookFacts ToFacts(AgentHookEventRequest payload) =>
        AgentHookFacts.From(payload.Event, payload.AgentType, payload.SessionId, payload.TranscriptPath, payload.Summary, DateTimeOffset.Now, payload.TerminalKey);
}

/// <summary>
/// Port-free Windows Named Pipe IPC server (`\\.\pipe\pylon-hooks`) for agent lifecycle hooks.
/// Uses Byte-mode NDJSON streaming (no fixed packet size cap) so hooks work without binding any TCP port.
/// </summary>
public sealed class PylonHookPipeService : BackgroundService, ILocalApiInfo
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

    /// <summary>The app's handler for syncing hook-observed agents to the terminal daemon.</summary>
    public Action<string, AgentType>? AgentObserved
    {
        get => _processor.AgentObserved;
        set => _processor.AgentObserved = value;
    }

    public event EventHandler? Ready;

    public PylonHookPipeService(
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
            var dir = Path.GetDirectoryName(PylonPaths.RuntimeInfoFilePath);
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
            File.WriteAllText(PylonPaths.RuntimeInfoFilePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
            if (File.Exists(PylonPaths.RuntimeInfoFilePath))
            {
                File.Delete(PylonPaths.RuntimeInfoFilePath);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
