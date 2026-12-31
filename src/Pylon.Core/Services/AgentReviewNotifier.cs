using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Workers;

namespace Pylon.Core.Services;

/// <summary>
/// Tells Pylon that a finished agent run was opened, so "검토 요청" clears everywhere.
/// Same delivery path as the agent hook script: the running Pylon app (named pipe from runtime.json)
/// first, otherwise the terminal daemon, which writes state.json and buffers the event for the app.
/// </summary>
public static class AgentReviewNotifier
{
    public static Task<bool> NotifyReviewedAsync(string? worktreeId, string? projectId, CancellationToken cancellationToken = default) =>
        SendStateEventAsync(AgentReviewRules.ReviewedEvent, worktreeId, projectId, cancellationToken);

    /// <summary>Delivers a review-state event (<see cref="AgentReviewRules.ReviewedEvent"/>) to whoever owns state.json right now.</summary>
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

        var daemonToken = PylonTerminalDaemonToken.Resolve(PylonTerminalDaemonProtocol.DefaultPipeName);
        var raw = JsonSerializer.Serialize(new
        {
            token = daemonToken,
            @event = eventName,
            worktreeId,
            projectId
        });
        return await PylonTerminalDaemonClient.EnqueueBufferedHookAsync(raw, timeoutMs: 800, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TrySendToAppAsync(string eventName, string? worktreeId, string? projectId, CancellationToken cancellationToken) =>
        await SendToAppAsync(eventName, worktreeId, projectId, null, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// Sends an event to the running Pylon app and returns its response, or null when the app isn't running
    /// (no runtime.json / pipe not reachable).
    /// </summary>
    public static Task<AgentHookEventResponse?> SendToAppAsync(
        string eventName,
        string? worktreeId,
        string? projectId,
        string? branchName,
        CancellationToken cancellationToken = default) =>
        SendRequestToAppAsync(new AgentHookEventRequest(eventName, WorktreeId: worktreeId, ProjectId: projectId, BranchName: branchName), cancellationToken);

    // The pipe servers answer with enums as camelCase strings; reading them with plain Web options throws.
    private static readonly JsonSerializerOptions ResponseOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Sends a full request to the running desktop app; null when the app isn't reachable.</summary>
    public static async Task<AgentHookEventResponse?> SendRequestToAppAsync(
        AgentHookEventRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(PylonPaths.RuntimeInfoFilePath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(PylonPaths.RuntimeInfoFilePath, cancellationToken).ConfigureAwait(false));
            var pipeName = doc.RootElement.TryGetProperty("pipeName", out var p) ? p.GetString() : null;
            var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            return await SendToPipeAsync(pipeName, token, request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Asks every running screen that can host cards (the desktop app, then each TUI) to open the card and returns
    /// the first answer that took it. A screen that does not show the asking card says so
    /// (<see cref="AgentReviewRules.OriginNotHereMessage"/>); any other refusal does not stop the search either, because
    /// an older or broken screen can refuse for nothing while another one owns the card. If none took it, the answer is
    /// the first real refusal, else the "not here" one; null when no screen is running.
    /// <paramref name="trace"/> gets one line per screen asked, for telling the person who said what.
    /// </summary>
    public static async Task<AgentHookEventResponse?> SendRequestToFrontendsAsync(
        AgentHookEventRequest request,
        string? frontendsDirectory = null,
        bool includeApp = true,
        CancellationToken cancellationToken = default,
        List<string>? trace = null)
    {
        AgentHookEventResponse? realRefusal = null;
        AgentHookEventResponse? notHere = null;

        void Note(string who, AgentHookEventResponse? response)
        {
            trace?.Add(response is null ? $"{who}: no answer" : $"{who}: {(response.Matched ? "opened" : response.Message)}");
            if (response is null || response.Matched)
            {
                return;
            }

            if (IsNotHere(response))
            {
                notHere ??= response;
            }
            else
            {
                realRefusal ??= response;
            }
        }

        if (includeApp)
        {
            var app = await SendRequestToAppAsync(request, cancellationToken).ConfigureAwait(false);
            if (app is not null)
            {
                if (app.Matched)
                {
                    trace?.Add("desktop app: opened");
                    return app;
                }

                Note("desktop app", app);
            }
        }

        foreach (var (pipeName, token, pid) in PylonFrontendRegistry.Live(frontendsDirectory))
        {
            var response = await SendToPipeAsync(pipeName, token, request, cancellationToken).ConfigureAwait(false);
            if (response is { Matched: true })
            {
                trace?.Add($"tui (pid {pid}): opened");
                return response;
            }

            Note($"tui (pid {pid})", response);
        }

        return realRefusal ?? notHere;
    }

    private static bool IsNotHere(AgentHookEventResponse response) =>
        string.Equals(response.Message, AgentReviewRules.OriginNotHereMessage, StringComparison.Ordinal);

    /// <summary>One request/response over a hook-style named pipe; null when it cannot be reached or answered.</summary>
    public static async Task<AgentHookEventResponse?> SendToPipeAsync(
        string pipeName,
        string token,
        AgentHookEventRequest request,
        CancellationToken cancellationToken = default,
        int connectTimeoutMs = 600)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);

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
                : JsonSerializer.Deserialize<AgentHookEventResponse>(line, ResponseOptions);
        }
        catch
        {
            return null;
        }
    }
}
