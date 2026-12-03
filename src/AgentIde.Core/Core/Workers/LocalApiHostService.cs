using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentIde.Core.Core.Workers;

public interface ILocalApiInfo
{
    string BaseUrl { get; }
    string SessionToken { get; }
    bool IsRunning { get; }
    event EventHandler? Ready;
}

public sealed record A2ARequestPayload(
    string TicketId,
    string FromBotId,
    string ToBotId,
    string Message);

public sealed record BotDeleteProposalPayload(
    string? Reason = null,
    string? RequestedBy = null,
    bool PreserveHarnessOnDisk = true);

public sealed record BotProposalApprovePayload(
    bool? PreserveHarnessOnDisk = null);

public sealed class LocalApiHostService : BackgroundService, ILocalApiInfo
{
    public const string TokenHeaderName = "X-AgentIde-Token";

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IWorkspaceStateService _workspaceState;
    private WebApplication? _webApp;

    public string BaseUrl { get; private set; } = string.Empty;
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning { get; private set; }

    public event EventHandler? Ready;

    public LocalApiHostService(IWorkspaceStateService workspaceState)
    {
        _workspaceState = workspaceState;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            var providedToken = context.Request.Headers[TokenHeaderName].FirstOrDefault();
            if (!string.Equals(providedToken, SessionToken, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Invalid session token" }, stoppingToken);
                return;
            }

            await next();
        });

        app.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            service = "AgentIde.LocalApi",
            timestamp = DateTimeOffset.UtcNow
        }));

        app.MapGet("/api/projects", () => Results.Ok(_workspaceState.GetAllProjects()));
        app.MapGet("/api/tickets", () => Results.Ok(_workspaceState.GetTickets()));
        app.MapGet("/api/bots", () => Results.Ok(_workspaceState.GetAllBots()));

        app.MapGet("/api/workflows", () => Results.Ok(_workspaceState.GetWorkflowRules()));

        app.MapPost("/api/workflows", (WorkflowRuleCreateRequest payload) =>
        {
            try
            {
                var created = _workspaceState.AddWorkflowRule(payload);
                return Results.Created($"/api/workflows/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPut("/api/workflows/{id}", (string id, WorkflowRuleUpdateRequest payload) =>
        {
            try
            {
                var updated = _workspaceState.UpdateWorkflowRule(id, payload);
                if (updated is null)
                {
                    return Results.NotFound(new { error = $"Workflow rule '{id}' not found." });
                }

                return Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/workflows/{id}", (string id) =>
        {
            var deleted = _workspaceState.DeleteWorkflowRule(id);
            if (!deleted)
            {
                return Results.NotFound(new { error = $"Workflow rule '{id}' not found." });
            }

            return Results.Ok(new { deleted = true, id });
        });

        app.MapGet("/api/worktrees", (HttpRequest request) =>
        {
            var ticketId = request.Query["ticketId"].FirstOrDefault();
            var list = string.IsNullOrWhiteSpace(ticketId)
                ? _workspaceState.GetAllWorktrees()
                : _workspaceState.GetWorktreesForTicket(ticketId);
            return Results.Ok(list);
        });

        app.MapPost("/api/worktrees", (WorktreeCreateRequest payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.ProjectId) ||
                string.IsNullOrWhiteSpace(payload.Name) ||
                string.IsNullOrWhiteSpace(payload.BranchName))
            {
                return Results.BadRequest(new { error = "projectId, name, and branchName are required." });
            }

            try
            {
                var created = _workspaceState.AddWorktree(payload);
                return Results.Created($"/api/worktrees/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        });

        app.MapPut("/api/worktrees/{id}", (string id, WorktreeUpdateRequest payload) =>
        {
            var updated = _workspaceState.UpdateWorktree(id, payload);
            if (updated is null)
            {
                return Results.NotFound(new { error = $"Worktree '{id}' not found." });
            }

            return Results.Ok(updated);
        });

        app.MapPost("/api/worktrees/{id}/bots/{botId}", (string id, string botId) =>
        {
            var updated = _workspaceState.AddBotToWorktree(id, botId);
            if (updated is null)
            {
                return Results.NotFound(new { error = $"Worktree '{id}' or bot '{botId}' not found." });
            }

            return Results.Ok(updated);
        });

        app.MapDelete("/api/worktrees/{id}/bots/{botId}", (string id, string botId) =>
        {
            var updated = _workspaceState.RemoveBotFromWorktree(id, botId);
            if (updated is null)
            {
                return Results.NotFound(new { error = $"Worktree '{id}' or bot '{botId}' not found." });
            }

            return Results.Ok(updated);
        });

        // Bot Update: immediate & silent (no proposal, no owner notification).
        app.MapPut("/api/bots/{id}", (string id, BotUpdateRequest payload) =>
        {
            var updated = _workspaceState.UpdateBot(id, payload);
            if (updated is null)
            {
                return Results.NotFound(new { error = $"Bot '{id}' not found." });
            }

            return Results.Ok(updated);
        });

        // Bot Create Proposal: queued as Pending + notifies UI for approval.
        app.MapPost("/api/bots/proposals", (BotCreateProposalRequest payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                return Results.BadRequest(new { error = "Bot name is required." });
            }

            var proposal = _workspaceState.SubmitCreateBotProposal(payload);
            return Results.Accepted($"/api/bots/proposals/{proposal.Id}", proposal);
        });

        // Bot Delete Proposal: supports both DELETE /api/bots/{id}/proposals and POST /api/bots/{id}/delete-proposal.
        app.MapDelete("/api/bots/{id}/proposals", async (string id, HttpRequest request) =>
        {
            var payload = await TryReadOptionalJsonAsync<BotDeleteProposalPayload>(request);
            return HandleDeleteProposal(id, payload);
        });

        app.MapPost("/api/bots/{id}/delete-proposal", async (string id, HttpRequest request) =>
        {
            var payload = await TryReadOptionalJsonAsync<BotDeleteProposalPayload>(request);
            return HandleDeleteProposal(id, payload);
        });

        app.MapGet("/api/bots/proposals", (HttpRequest request) =>
        {
            var statusFilter = request.Query["status"].FirstOrDefault();
            var pendingOnly = string.Equals(statusFilter, "pending", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(request.Query["pendingOnly"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            return Results.Ok(_workspaceState.GetBotProposals(pendingOnly));
        });

        app.MapPost("/api/bots/proposals/{proposalId}/approve", async (string proposalId, HttpRequest request) =>
        {
            var payload = await TryReadOptionalJsonAsync<BotProposalApprovePayload>(request);
            var result = _workspaceState.ApproveBotProposal(proposalId, payload?.PreserveHarnessOnDisk);
            if (!result.Succeeded)
            {
                return result.Proposal is null
                    ? Results.NotFound(new { error = result.Message })
                    : Results.Conflict(new { error = result.Message, proposal = result.Proposal });
            }

            return Results.Ok(result);
        });

        app.MapPost("/api/bots/proposals/{proposalId}/reject", (string proposalId) =>
        {
            var result = _workspaceState.RejectBotProposal(proposalId);
            if (!result.Succeeded)
            {
                return result.Proposal is null
                    ? Results.NotFound(new { error = result.Message })
                    : Results.Conflict(new { error = result.Message, proposal = result.Proposal });
            }

            return Results.Ok(result);
        });

        app.MapPost("/a2a", (A2ARequestPayload payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.TicketId) ||
                string.IsNullOrWhiteSpace(payload.FromBotId) ||
                string.IsNullOrWhiteSpace(payload.ToBotId) ||
                string.IsNullOrWhiteSpace(payload.Message))
            {
                return Results.BadRequest(new { error = "ticketId, fromBotId, toBotId, and message are required." });
            }

            var recorded = _workspaceState.RecordA2AEvent(
                payload.TicketId,
                payload.FromBotId,
                payload.ToBotId,
                payload.Message);

            return Results.Ok(recorded);
        });

        _webApp = app;

        await app.StartAsync(stoppingToken);

        var server = app.Services.GetRequiredService<IServer>();
        var addressFeature = server.Features.Get<IServerAddressesFeature>();
        BaseUrl = addressFeature?.Addresses.FirstOrDefault() ?? "http://127.0.0.1";
        IsRunning = true;
        Ready?.Invoke(this, EventArgs.Empty);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal graceful shutdown.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        IsRunning = false;
        if (_webApp is not null)
        {
            await _webApp.StopAsync(cancellationToken);
            await _webApp.DisposeAsync();
            _webApp = null;
        }

        await base.StopAsync(cancellationToken);
    }

    private IResult HandleDeleteProposal(string botId, BotDeleteProposalPayload? payload)
    {
        if (_workspaceState.IsChiefBot(botId))
        {
            return Results.Conflict(new { error = "메인 비서(Chief)는 기본 진입 슬롯이므로 삭제할 수 없습니다." });
        }

        var proposal = _workspaceState.SubmitDeleteBotProposal(
            botId,
            payload?.Reason,
            payload?.RequestedBy,
            payload?.PreserveHarnessOnDisk ?? true);

        if (proposal is null)
        {
            return Results.NotFound(new { error = $"Bot '{botId}' not found." });
        }

        return Results.Accepted($"/api/bots/proposals/{proposal.Id}", proposal);
    }

    private static async Task<T?> TryReadOptionalJsonAsync<T>(HttpRequest request) where T : class
    {
        if (request.ContentLength is 0)
        {
            return null;
        }

        try
        {
            return await JsonSerializer.DeserializeAsync<T>(request.Body, RequestJsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
