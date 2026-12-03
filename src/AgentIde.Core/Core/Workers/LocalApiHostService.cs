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

public sealed class LocalApiHostService : BackgroundService, ILocalApiInfo
{
    public const string TokenHeaderName = "X-AgentIde-Token";

    private readonly IWorkspaceStateService _workspaceState;
    private readonly IWorktreeAgentRunner _worktreeAgentRunner;
    private readonly bool _ownsRunner;
    private WebApplication? _webApp;

    public string BaseUrl { get; private set; } = string.Empty;
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning { get; private set; }

    public event EventHandler? Ready;

    public LocalApiHostService(
        IWorkspaceStateService workspaceState,
        IWorktreeAgentRunner? worktreeAgentRunner = null)
    {
        _workspaceState = workspaceState;
        if (worktreeAgentRunner is null)
        {
            _worktreeAgentRunner = new WorktreeAgentRunner(workspaceState, localApiInfo: this);
            _ownsRunner = true;
        }
        else
        {
            _worktreeAgentRunner = worktreeAgentRunner;
            _ownsRunner = false;
            if (worktreeAgentRunner is WorktreeAgentRunner concreteRunner)
            {
                concreteRunner.AttachLocalApiInfo(this);
            }
        }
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

        // Health
        app.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            service = "AgentIde.LocalApi",
            timestamp = DateTimeOffset.UtcNow
        }));

        // Projects
        app.MapGet("/api/projects", () => Results.Ok(_workspaceState.GetAllProjects()));

        // Tickets (GET / POST / PUT)
        app.MapGet("/api/tickets", () => Results.Ok(_workspaceState.GetTickets()));

        app.MapGet("/api/tickets/{id}", (string id) =>
        {
            var ticket = _workspaceState.GetTicket(id);
            return ticket is null
                ? Results.NotFound(new { error = $"Ticket '{id}' not found." })
                : Results.Ok(ticket);
        });

        app.MapPost("/api/tickets", (TicketCreateRequest payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.Title))
            {
                return Results.BadRequest(new { error = "title is required." });
            }

            try
            {
                var created = _workspaceState.AddTicket(payload);
                return Results.Created($"/api/tickets/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPut("/api/tickets/{id}", (string id, TicketUpdateRequest payload) =>
        {
            try
            {
                var updated = _workspaceState.UpdateTicket(id, payload);
                if (updated is null)
                {
                    return Results.NotFound(new { error = $"Ticket '{id}' not found." });
                }

                return Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Worktrees (GET / POST / PUT / DELETE / POST run)
        app.MapGet("/api/worktrees", (HttpRequest request) =>
        {
            var ticketId = request.Query["ticketId"].FirstOrDefault();
            var list = string.IsNullOrWhiteSpace(ticketId)
                ? _workspaceState.GetAllWorktrees()
                : _workspaceState.GetWorktreesForTicket(ticketId);
            return Results.Ok(list);
        });

        app.MapGet("/api/worktrees/{id}", (string id) =>
        {
            var wt = _workspaceState.GetWorktree(id);
            return wt is null
                ? Results.NotFound(new { error = $"Worktree '{id}' not found." })
                : Results.Ok(wt);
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

        app.MapDelete("/api/worktrees/{id}", (string id) =>
        {
            _worktreeAgentRunner.CancelRun(id);
            var deleted = _workspaceState.DeleteWorktree(id);
            if (!deleted)
            {
                return Results.NotFound(new { error = $"Worktree '{id}' not found." });
            }

            return Results.Ok(new { deleted = true, id });
        });

        app.MapPost("/api/worktrees/{id}/run", (string id, WorktreeRunRequest payload) =>
        {
            var startResult = _worktreeAgentRunner.StartRun(id, payload);
            if (startResult.IsNotFound)
            {
                return Results.NotFound(new { error = startResult.Message });
            }

            if (startResult.IsConflict)
            {
                return Results.Conflict(new { error = startResult.Message, worktree = startResult.Worktree });
            }

            if (!startResult.Succeeded)
            {
                return Results.BadRequest(new { error = startResult.Message });
            }

            return Results.Accepted($"/api/worktrees/{id}", startResult.Worktree);
        });

        // Workflows (GET / POST / PUT / DELETE)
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

        // Bots (GET / PUT)
        app.MapGet("/api/bots", () => Results.Ok(_workspaceState.GetAllBots()));

        app.MapPut("/api/bots/{id}", (string id, BotUpdateRequest payload) =>
        {
            var updated = _workspaceState.UpdateBot(id, payload);
            if (updated is null)
            {
                return Results.NotFound(new { error = $"Bot '{id}' not found." });
            }

            return Results.Ok(updated);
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
        if (_ownsRunner)
        {
            _worktreeAgentRunner.CancelAllRuns();
        }

        if (_webApp is not null)
        {
            await _webApp.StopAsync(cancellationToken);
            await _webApp.DisposeAsync();
            _webApp = null;
        }

        await base.StopAsync(cancellationToken);
    }
}
