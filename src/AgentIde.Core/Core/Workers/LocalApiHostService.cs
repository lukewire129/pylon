using System.Net;
using System.Security.Cryptography;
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
    string JobId,
    string FromBotId,
    string ToBotId,
    string Message);

public sealed class LocalApiHostService : BackgroundService, ILocalApiInfo
{
    public const string TokenHeaderName = "X-AgentIde-Token";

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
        app.MapGet("/api/jobs", () => Results.Ok(_workspaceState.GetJobs()));
        app.MapGet("/api/bots", () => Results.Ok(_workspaceState.GetAllBots()));

        app.MapPost("/a2a", (A2ARequestPayload payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.JobId) ||
                string.IsNullOrWhiteSpace(payload.FromBotId) ||
                string.IsNullOrWhiteSpace(payload.ToBotId) ||
                string.IsNullOrWhiteSpace(payload.Message))
            {
                return Results.BadRequest(new { error = "jobId, fromBotId, toBotId, and message are required." });
            }

            var recorded = _workspaceState.RecordA2AEvent(
                payload.JobId,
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
}
