using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

/// <summary>
/// Tells Grove that a finished agent run was opened, so "검토 요청" clears everywhere.
/// Same delivery path as the agent hook script: the running Grove app (named pipe from runtime.json)
/// first, otherwise the terminal daemon, which writes state.json and buffers the event for the app.
/// </summary>
public static class AgentReviewNotifier
{
    public static Task<bool> NotifyReviewedAsync(string? worktreeId, string? projectId, CancellationToken cancellationToken = default) =>
        SendStateEventAsync(AgentReviewRules.ReviewedEvent, worktreeId, projectId, cancellationToken);

    /// <summary>Delivers a state event (reviewed / forget_worktree / forget_project) to whoever owns state.json right now.</summary>
    public static async Task<bool> SendStateEventAsync(string eventName, string? worktreeId, string? projectId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) && string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        if (await TrySendToAppAsync(eventName, worktreeId, projectId, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var raw = JsonSerializer.Serialize(new
        {
            @event = eventName,
            worktreeId,
            projectId
        });
        return await GroveTerminalDaemonClient.EnqueueBufferedHookAsync(raw, timeoutMs: 800, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TrySendToAppAsync(string eventName, string? worktreeId, string? projectId, CancellationToken cancellationToken) =>
        await SendToAppAsync(eventName, worktreeId, projectId, null, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// Sends an event to the running Grove app and returns its response, or null when the app isn't running
    /// (no runtime.json / pipe not reachable).
    /// </summary>
    public static Task<AgentHookEventResponse?> SendToAppAsync(
        string eventName,
        string? worktreeId,
        string? projectId,
        string? branchName,
        CancellationToken cancellationToken = default) =>
        SendRequestToAppAsync(new AgentHookEventRequest(eventName, WorktreeId: worktreeId, ProjectId: projectId, BranchName: branchName), cancellationToken);

    /// <summary>Sends a full request to the running app; null when the app isn't reachable.</summary>
    public static async Task<AgentHookEventResponse?> SendRequestToAppAsync(
        AgentHookEventRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(GrovePaths.RuntimeInfoFilePath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(GrovePaths.RuntimeInfoFilePath, cancellationToken).ConfigureAwait(false));
            var pipeName = doc.RootElement.TryGetProperty("pipeName", out var p) ? p.GetString() : null;
            var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(600, cancellationToken).ConfigureAwait(false);

            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await using var writer = new StreamWriter(pipe, utf8, 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, utf8, false, 4096, leaveOpen: true);

            var envelope = JsonSerializer.Serialize(new
            {
                token,
                @event = request.Event,
                agentType = request.AgentType,
                worktreeId = request.WorktreeId,
                projectId = request.ProjectId,
                branchName = request.BranchName,
                direction = request.Direction,
                originKey = request.OriginKey,
                handoffFile = request.HandoffFile
            });
            await writer.WriteLineAsync(envelope).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            return line is null
                ? null
                : JsonSerializer.Deserialize<AgentHookEventResponse>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch
        {
            return null;
        }
    }
}
