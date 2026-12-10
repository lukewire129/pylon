using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grove.Core.Core.Workers;

public interface ILocalApiInfo
{
    string BaseUrl { get; }
    string SessionToken { get; }
    bool IsRunning { get; }
    event EventHandler? Ready;
}

public sealed class LocalApiHostService : BackgroundService, ILocalApiInfo
{
    public const string TokenHeaderName = "X-Grove-Token";

    private readonly IWorkspaceStateService _workspaceState;
    private readonly AgentHookProcessor _hookProcessor;
    private readonly IWorktreeContextService _worktreeContextService;
    private readonly IGrovePluginInstallerService _pluginInstaller;
    private readonly IAgentQuotaService _agentQuotaService;
    private readonly bool _publishRuntimeFile;
    private WebApplication? _webApp;

    public string BaseUrl { get; private set; } = string.Empty;
    public string SessionToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning { get; private set; }

    public event EventHandler? Ready;

    public LocalApiHostService(
        IWorkspaceStateService workspaceState,
        IWorktreeContextService? worktreeContextService = null,
        IGrovePluginInstallerService? pluginInstaller = null,
        IAgentQuotaService? agentQuotaService = null,
        bool publishRuntimeFile = false)
    {
        _workspaceState = workspaceState;
        _worktreeContextService = worktreeContextService ?? new WorktreeContextService();
        _hookProcessor = new AgentHookProcessor(_workspaceState, _worktreeContextService);
        _pluginInstaller = pluginInstaller ?? new GrovePluginInstallerService();
        _agentQuotaService = agentQuotaService ?? new AgentQuotaService();
        _publishRuntimeFile = publishRuntimeFile;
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
            service = "Grove.LocalApi",
            timestamp = DateTimeOffset.UtcNow
        }));

        // Projects
        app.MapGet("/api/projects", () => Results.Ok(_workspaceState.GetAllProjects()));

        // Works (GET / POST / PUT)
        app.MapGet("/api/works", () => Results.Ok(_workspaceState.GetWorks()));
        app.MapGet("/api/works/{id}", (string id) =>
        {
            var work = _workspaceState.GetWork(id);
            return work is null
                ? Results.NotFound(new { error = $"Work '{id}' not found." })
                : Results.Ok(work);
        });
        app.MapPost("/api/works", (WorkCreateRequest payload) =>
        {
            if (string.IsNullOrWhiteSpace(payload.Title))
            {
                return Results.BadRequest(new { error = "title is required." });
            }

            try
            {
                var created = _workspaceState.AddWork(payload);
                return Results.Created($"/api/works/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
        app.MapPut("/api/works/{id}", (string id, WorkUpdateRequest payload) =>
        {
            try
            {
                var updated = _workspaceState.UpdateWork(id, payload);
                return updated is null
                    ? Results.NotFound(new { error = $"Work '{id}' not found." })
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Worktrees (GET / POST / PUT / DELETE / POST run)
        app.MapGet("/api/worktrees", (HttpRequest request) =>
        {
            var workId = request.Query["workId"].FirstOrDefault();
            var list = string.IsNullOrWhiteSpace(workId)
                ? _workspaceState.GetAllWorktrees()
                : _workspaceState.GetWorktreesForWork(workId);
            return Results.Ok(list);
        });

        app.MapGet("/api/worktrees/{id}", (string id) =>
        {
            var wt = _workspaceState.GetWorktree(id);
            return wt is null
                ? Results.NotFound(new { error = $"Worktree '{id}' not found." })
                : Results.Ok(wt);
        });

        app.MapPost("/api/worktrees", async (WorktreeCreateRequest payload, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(payload.ProjectId) ||
                string.IsNullOrWhiteSpace(payload.Name) ||
                string.IsNullOrWhiteSpace(payload.BranchName))
            {
                return Results.BadRequest(new { error = "projectId, name, and branchName are required." });
            }

            try
            {
                if (payload.CreateGitWorktree)
                {
                    var (createdWt, gitResult) = await _workspaceState.CreateGitWorktreeAsync(
                        payload.ProjectId,
                        payload.Name,
                        payload.BranchName,
                        createNewBranch: true,
                        baseBranch: payload.BaseBranch,
                        targetPath: payload.Path,
                        purpose: payload.Purpose ?? payload.TaskSummary,
                        workId: payload.WorkId,
                        cancellationToken: ct);
                    if (createdWt is null)
                    {
                        return Results.BadRequest(new { error = gitResult.Message });
                    }

                    return Results.Created($"/api/worktrees/{createdWt.Id}", createdWt);
                }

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

        // One-shot Orchestration: Create work + real git worktrees per project + dispatch workers
        app.MapPost("/api/orchestrate", async (OrchestrateRequest payload, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(payload.Title))
            {
                return Results.BadRequest(new { error = "title is required." });
            }

            if (payload.Tasks is null || payload.Tasks.Count == 0)
            {
                return Results.BadRequest(new { error = "tasks must contain at least one project task." });
            }

            var allProjects = _workspaceState.GetAllProjects();
            var resolvedTasks = new List<(ProjectModel Project, OrchestrateTaskItem Task)>();
            foreach (var task in payload.Tasks)
            {
                if (string.IsNullOrWhiteSpace(task.Project) || string.IsNullOrWhiteSpace(task.Prompt))
                {
                    return Results.BadRequest(new { error = "Each task requires both project and prompt." });
                }

                var matchedProject = allProjects.FirstOrDefault(p =>
                    string.Equals(p.Id, task.Project.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, task.Project.Trim(), StringComparison.OrdinalIgnoreCase));
                if (matchedProject is null)
                {
                    return Results.NotFound(new { error = $"Project '{task.Project}' not found." });
                }

                resolvedTasks.Add((matchedProject, task));
            }

            var relatedProjectIds = resolvedTasks
                .Select(x => x.Project.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var work = _workspaceState.AddWork(new WorkCreateRequest(
                Title: payload.Title.Trim(),
                Summary: string.IsNullOrWhiteSpace(payload.Summary) ? payload.Title.Trim() : payload.Summary.Trim(),
                Status: payload.AutoRun ? WorkStatus.InProgress : WorkStatus.PendingApproval,
                RelatedProjectIds: relatedProjectIds,
                ParticipantBotIds: [_workspaceState.GetChiefBot().Id],
                IsApprovalPending: !payload.AutoRun,
                PendingApprovalNote: payload.AutoRun ? null : "오케스트레이터 분배 계획 승인 대기"));

            var dispatches = new List<OrchestrateWorktreeDispatchResult>();
            var stamp = DateTimeOffset.UtcNow.ToString("MMddHHmm");

            foreach (var (project, task) in resolvedTasks)
            {
                var projSlug = SanitizeSlug(project.Name);
                var wtName = string.IsNullOrWhiteSpace(task.WorktreeName)
                    ? $"{projSlug}-{stamp}"
                    : task.WorktreeName.Trim();
                var branchName = string.IsNullOrWhiteSpace(task.BranchName)
                    ? $"agent/{projSlug}-{stamp}"
                    : task.BranchName.Trim();

                WorktreeModel? createdWt = null;
                var gitCreated = false;
                string wtMessage;

                if (project.IsRealPath && Directory.Exists(project.RootPath))
                {
                    var (gitWt, gitResult) = await _workspaceState.CreateGitWorktreeAsync(
                        project.Id,
                        wtName,
                        branchName,
                        createNewBranch: true,
                        baseBranch: task.BaseBranch,
                        targetPath: null,
                        purpose: task.Prompt.Trim(),
                        workId: work.Id,
                        cancellationToken: ct);

                    if (gitWt is not null)
                    {
                        createdWt = gitWt;
                        gitCreated = true;
                        wtMessage = gitResult.Message;
                    }
                    else
                    {
                        createdWt = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                            project.Id,
                            wtName,
                            branchName,
                            Purpose: task.Prompt.Trim(),
                            WorkId: work.Id,
                            Path: project.RootPath,
                            TaskSummary: task.Prompt.Trim()));
                        wtMessage = $"Git 워크트리 생성 실패로 프로젝트 폴더에 연결됨 ({gitResult.Message})";
                    }
                }
                else
                {
                    createdWt = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                        project.Id,
                        wtName,
                        branchName,
                        Purpose: task.Prompt.Trim(),
                        WorkId: work.Id,
                        TaskSummary: task.Prompt.Trim()));
                    wtMessage = "워크트리 등록 완료";
                }

                dispatches.Add(new OrchestrateWorktreeDispatchResult(
                    project.Id,
                    project.Name,
                    createdWt,
                    gitCreated,
                    RunStarted: false,
                    wtMessage));
            }

            return Results.Created($"/api/works/{work.Id}", new OrchestrateResponse(work, dispatches));
        });

        // Dynamic Invite: Add another project + real git worktree + worker into an existing work room
        app.MapPost("/api/works/{id}/invite", async (string id, WorkInviteRequest payload, CancellationToken ct) =>
        {
            var work = _workspaceState.GetWork(id);
            if (work is null)
            {
                return Results.NotFound(new { error = $"Work '{id}' not found." });
            }

            if (string.IsNullOrWhiteSpace(payload.Project) || string.IsNullOrWhiteSpace(payload.Prompt))
            {
                return Results.BadRequest(new { error = "project and prompt are required." });
            }

            var matchedProject = _workspaceState.GetAllProjects().FirstOrDefault(p =>
                string.Equals(p.Id, payload.Project.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, payload.Project.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matchedProject is null)
            {
                return Results.NotFound(new { error = $"Project '{payload.Project}' not found." });
            }

            _workspaceState.UpdateWork(work.Id, new WorkUpdateRequest(AddProjectIds: [matchedProject.Id]));

            var stamp = DateTimeOffset.UtcNow.ToString("MMddHHmm");
            var projSlug = SanitizeSlug(matchedProject.Name);
            var wtName = string.IsNullOrWhiteSpace(payload.WorktreeName) ? $"{projSlug}-{stamp}" : payload.WorktreeName.Trim();
            var branchName = string.IsNullOrWhiteSpace(payload.BranchName) ? $"agent/{projSlug}-{stamp}" : payload.BranchName.Trim();

            WorktreeModel? createdWt;
            var gitCreated = false;
            string wtMessage;

            if (matchedProject.IsRealPath && Directory.Exists(matchedProject.RootPath))
            {
                var (gitWt, gitResult) = await _workspaceState.CreateGitWorktreeAsync(
                    matchedProject.Id,
                    wtName,
                    branchName,
                    createNewBranch: true,
                    baseBranch: null,
                    targetPath: null,
                    purpose: payload.Prompt.Trim(),
                    workId: work.Id,
                    cancellationToken: ct);
                if (gitWt is not null)
                {
                    createdWt = gitWt;
                    gitCreated = true;
                    wtMessage = gitResult.Message;
                }
                else
                {
                    createdWt = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                        matchedProject.Id,
                        wtName,
                        branchName,
                        Purpose: payload.Prompt.Trim(),
                        WorkId: work.Id,
                        Path: matchedProject.RootPath,
                        TaskSummary: payload.Prompt.Trim()));
                    wtMessage = $"Git 워크트리 생성 실패로 프로젝트 폴더에 연결됨 ({gitResult.Message})";
                }
            }
            else
            {
                createdWt = _workspaceState.AddWorktree(new WorktreeCreateRequest(
                    matchedProject.Id,
                    wtName,
                    branchName,
                    Purpose: payload.Prompt.Trim(),
                    WorkId: work.Id,
                    TaskSummary: payload.Prompt.Trim()));
                wtMessage = "워크트리 초대 완료";
            }

            _workspaceState.AppendChatMessage(new ChatMessageModel(
                $"msg-{Guid.NewGuid():N}",
                work.Id,
                ChatMessageSenderKind.System,
                "시스템",
                $"@{matchedProject.Name} 프로젝트가 이 작업방에 초대되었습니다. ({payload.Prompt.Trim()})",
                DateTimeOffset.Now,
                WorktreeId: createdWt?.Id,
                ProjectId: matchedProject.Id));

            return Results.Created($"/api/worktrees/{createdWt?.Id}", new OrchestrateWorktreeDispatchResult(
                matchedProject.Id,
                matchedProject.Name,
                createdWt,
                gitCreated,
                RunStarted: false,
                wtMessage));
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
            var deleted = _workspaceState.DeleteWorktree(id);
            if (!deleted)
            {
                return Results.NotFound(new { error = $"Worktree '{id}' not found." });
            }

            return Results.Ok(new { deleted = true, id });
        });

        // Grove Agent Lifecycle Hooks (0-token state/session tracking + cross-agent context handoff)
        app.MapPost("/api/hooks/agent", (AgentHookEventRequest payload) =>
        {
            var response = _hookProcessor.Handle(payload);
            return Results.Ok(response);
        });

        app.MapGet("/api/quotas", () => Results.Ok(_agentQuotaService.GetInstalledAgentQuotas()));

        app.MapGet("/api/worktrees/{id}/context", (string id) =>
        {
            var snapshot = _worktreeContextService.GetSnapshot(id);
            return snapshot is null
                ? Results.NotFound(new { error = $"No saved context for worktree '{id}'." })
                : Results.Ok(snapshot);
        });

        // Grove Plugin Installer API (claude / codex / agy / all)
        app.MapGet("/api/plugins/status", () => Results.Ok(_pluginInstaller.GetStatus()));
        app.MapPost("/api/plugins/install/{target}", (string target) => Results.Ok(_pluginInstaller.Install(target)));
        app.MapPost("/api/plugins/uninstall/{target}", (string target) => Results.Ok(_pluginInstaller.Uninstall(target)));
        app.MapGet("/api/usage", () => Results.Ok(_worktreeContextService.GetAgentUsageSummaries()));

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
        WriteRuntimeInfoIfEnabled();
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
        DeleteRuntimeInfoIfEnabled();

        if (_webApp is not null)
        {
            await _webApp.StopAsync(cancellationToken);
            await _webApp.DisposeAsync();
            _webApp = null;
        }

        await base.StopAsync(cancellationToken);
    }

    private void WriteRuntimeInfoIfEnabled()
    {
        if (!_publishRuntimeFile || string.IsNullOrWhiteSpace(BaseUrl))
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
                apiUrl = BaseUrl,
                token = SessionToken,
                updatedAt = DateTimeOffset.Now
            });
            File.WriteAllText(GrovePaths.RuntimeInfoFilePath, json, System.Text.Encoding.UTF8);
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

    private static string SanitizeSlug(string raw)
    {
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var collapsed = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(collapsed) ? "work" : collapsed;
    }
}
