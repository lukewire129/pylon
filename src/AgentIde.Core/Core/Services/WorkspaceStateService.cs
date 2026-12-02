using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IWorkspaceStateService
{
    event EventHandler? StateChanged;

    IReadOnlyList<BotModel> GetAllBots();
    IReadOnlyList<BotModel> GetBotsForScope(string? jobId);
    IReadOnlyList<ProjectModel> GetAllProjects();
    IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? jobId);
    IReadOnlyList<WorktreeModel> GetAllWorktrees();
    IReadOnlyList<WorktreeModel> GetWorktreesForJob(string jobId);
    IReadOnlyList<JobModel> GetJobs();
    IReadOnlyList<A2AEvent> GetA2AEvents(string? jobId = null);

    BotModel? GetBot(string botId);
    ProjectModel? GetProject(string projectId);
    WorktreeModel? GetWorktree(string worktreeId);
    JobModel? GetJob(string jobId);

    JobGraphSnapshot? BuildJobGraph(string jobId);

    BotModel AddBot(string name, string role, AgentType agentType, string description, string? activeJobId);
    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeJobId, CancellationToken cancellationToken = default);
    bool ApproveJob(string jobId);
    A2AEvent RecordA2AEvent(string jobId, string fromBotId, string toBotId, string message);
}

public sealed class WorkspaceStateService : IWorkspaceStateService
{
    private readonly object _sync = new();
    private readonly IGitService _gitService;
    private readonly List<BotModel> _bots;
    private readonly List<ProjectModel> _projects;
    private readonly List<WorktreeModel> _worktrees;
    private readonly List<SubtaskModel> _subtasks;
    private readonly List<JobModel> _jobs;
    private readonly List<A2AEvent> _a2aEvents;

    public event EventHandler? StateChanged;

    public WorkspaceStateService(IGitService gitService, SeedData? seedData = null)
    {
        _gitService = gitService;
        var seed = seedData ?? SampleWorkspaceSeed.Create();
        _bots = seed.Bots;
        _projects = seed.Projects;
        _worktrees = seed.Worktrees;
        _subtasks = seed.Subtasks;
        _jobs = seed.Jobs;
        _a2aEvents = seed.A2AEvents;
    }

    public IReadOnlyList<BotModel> GetAllBots()
    {
        lock (_sync)
        {
            return _bots.ToList();
        }
    }

    public IReadOnlyList<BotModel> GetBotsForScope(string? jobId)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return _bots.ToList();
            }

            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null)
            {
                return [];
            }

            var participantSet = job.ParticipantBotIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _bots.Where(b => participantSet.Contains(b.Id)).ToList();
        }
    }

    public IReadOnlyList<ProjectModel> GetAllProjects()
    {
        lock (_sync)
        {
            return _projects.ToList();
        }
    }

    public IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? jobId)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                // All scope: show ONLY raw projects with worktrees hidden.
                return _projects
                    .Select(p => new SidebarProjectGroup(p, [], ShowWorktrees: false))
                    .ToList();
            }

            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null)
            {
                return [];
            }

            var relatedIds = job.RelatedProjectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var groups = new List<SidebarProjectGroup>();

            foreach (var project in _projects)
            {
                if (!relatedIds.Contains(project.Id))
                {
                    continue;
                }

                var projectWorktrees = _worktrees
                    .Where(w => w.JobId == jobId && w.ProjectId == project.Id)
                    .ToList();

                groups.Add(new SidebarProjectGroup(project, projectWorktrees, ShowWorktrees: true));
            }

            return groups;
        }
    }

    public IReadOnlyList<WorktreeModel> GetAllWorktrees()
    {
        lock (_sync)
        {
            return _worktrees.ToList();
        }
    }

    public IReadOnlyList<WorktreeModel> GetWorktreesForJob(string jobId)
    {
        lock (_sync)
        {
            return _worktrees.Where(w => w.JobId == jobId).ToList();
        }
    }

    public IReadOnlyList<JobModel> GetJobs()
    {
        lock (_sync)
        {
            return _jobs.ToList();
        }
    }

    public IReadOnlyList<A2AEvent> GetA2AEvents(string? jobId = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(jobId))
            {
                return _a2aEvents.ToList();
            }

            return _a2aEvents.Where(e => e.JobId == jobId).ToList();
        }
    }

    public BotModel? GetBot(string botId)
    {
        lock (_sync)
        {
            return _bots.FirstOrDefault(b => b.Id == botId);
        }
    }

    public ProjectModel? GetProject(string projectId)
    {
        lock (_sync)
        {
            return _projects.FirstOrDefault(p => p.Id == projectId);
        }
    }

    public WorktreeModel? GetWorktree(string worktreeId)
    {
        lock (_sync)
        {
            return _worktrees.FirstOrDefault(w => w.Id == worktreeId);
        }
    }

    public JobModel? GetJob(string jobId)
    {
        lock (_sync)
        {
            return _jobs.FirstOrDefault(j => j.Id == jobId);
        }
    }

    public JobGraphSnapshot? BuildJobGraph(string jobId)
    {
        lock (_sync)
        {
            var job = _jobs.FirstOrDefault(j => j.Id == jobId);
            if (job is null)
            {
                return null;
            }

            var jobBots = _bots
                .Where(b => job.ParticipantBotIds.Contains(b.Id))
                .ToList();
            var jobProjects = _projects
                .Where(p => job.RelatedProjectIds.Contains(p.Id))
                .ToList();
            var jobWorktrees = _worktrees
                .Where(w => w.JobId == jobId)
                .ToList();
            var jobSubtasks = _subtasks
                .Where(s => s.JobId == jobId)
                .ToList();
            var jobEvents = _a2aEvents
                .Where(e => e.JobId == jobId)
                .ToList();

            var botNameLookup = _bots.ToDictionary(b => b.Id, b => b.Name);
            var edges = new List<GraphEdge>();
            var rawNodes = new List<GraphNode>();

            var hubId = $"hub:{job.Id}";
            var totalMinutes = jobWorktrees.Sum(w => w.DurationMinutes);

            rawNodes.Add(new GraphNode(
                hubId,
                job.Title,
                job.StatusText,
                GraphNodeKind.JobHub,
                job.Status,
                Math.Max(totalMinutes, 20),
                0,
                null,
                null,
                null,
                null,
                null,
                job.Summary,
                null));

            foreach (var bot in jobBots)
            {
                var botNodeId = $"bot:{bot.Id}";
                var botDuration = jobWorktrees
                    .Where(w => w.AssignedBotId == bot.Id)
                    .Sum(w => w.DurationMinutes);
                var botWorkStatus = MapBotStatusToWorkStatus(bot.Status);

                rawNodes.Add(new GraphNode(
                    botNodeId,
                    bot.Name,
                    bot.Role,
                    GraphNodeKind.Bot,
                    botWorkStatus,
                    Math.Max(botDuration, 10),
                    0,
                    bot.Id,
                    bot.Name,
                    null,
                    null,
                    null,
                    bot.CurrentActivity,
                    bot.AgentBadge));

                edges.Add(new GraphEdge(
                    $"edge:{hubId}->{botNodeId}",
                    hubId,
                    botNodeId,
                    GraphEdgeKind.AssignedTo,
                    botWorkStatus,
                    bot.AgentBadge,
                    botWorkStatus is WorkStatus.InProgress or WorkStatus.PendingApproval));
            }

            foreach (var project in jobProjects)
            {
                var projNodeId = $"proj:{project.Id}";
                var projMinutes = jobWorktrees
                    .Where(w => w.ProjectId == project.Id)
                    .Sum(w => w.DurationMinutes);

                rawNodes.Add(new GraphNode(
                    projNodeId,
                    project.Name,
                    project.DefaultBranch,
                    GraphNodeKind.Project,
                    job.Status,
                    Math.Max(projMinutes, 12),
                    0,
                    null,
                    null,
                    null,
                    project.Id,
                    project.RootPath,
                    project.Description,
                    null));

                edges.Add(new GraphEdge(
                    $"edge:{hubId}->{projNodeId}",
                    hubId,
                    projNodeId,
                    GraphEdgeKind.Contains,
                    job.Status,
                    null,
                    false));
            }

            foreach (var wt in jobWorktrees)
            {
                var wtNodeId = $"wt:{wt.Id}";
                var projNodeId = $"proj:{wt.ProjectId}";
                var botNodeId = $"bot:{wt.AssignedBotId}";
                botNameLookup.TryGetValue(wt.AssignedBotId, out var assignedBotName);

                rawNodes.Add(new GraphNode(
                    wtNodeId,
                    wt.Name,
                    wt.BranchName,
                    GraphNodeKind.Worktree,
                    wt.Status,
                    wt.DurationMinutes,
                    0,
                    wt.AssignedBotId,
                    assignedBotName,
                    wt.Id,
                    wt.ProjectId,
                    wt.Path,
                    wt.TaskSummary,
                    null));

                edges.Add(new GraphEdge(
                    $"edge:{projNodeId}->{wtNodeId}",
                    projNodeId,
                    wtNodeId,
                    GraphEdgeKind.Contains,
                    wt.Status,
                    null,
                    wt.Status is WorkStatus.InProgress or WorkStatus.PendingApproval));

                if (jobBots.Any(b => b.Id == wt.AssignedBotId))
                {
                    edges.Add(new GraphEdge(
                        $"edge:{botNodeId}->{wtNodeId}",
                        botNodeId,
                        wtNodeId,
                        GraphEdgeKind.AssignedTo,
                        wt.Status,
                        assignedBotName,
                        wt.Status is WorkStatus.InProgress or WorkStatus.PendingApproval));
                }
            }

            foreach (var sub in jobSubtasks)
            {
                var subNodeId = $"sub:{sub.Id}";
                var wtNodeId = $"wt:{sub.WorktreeId}";
                botNameLookup.TryGetValue(sub.AssignedBotId, out var assignedBotName);

                rawNodes.Add(new GraphNode(
                    subNodeId,
                    sub.Title,
                    $"{sub.DurationMinutes}분",
                    GraphNodeKind.Subtask,
                    sub.Status,
                    sub.DurationMinutes,
                    0,
                    sub.AssignedBotId,
                    assignedBotName,
                    sub.WorktreeId,
                    null,
                    null,
                    sub.Description,
                    null));

                edges.Add(new GraphEdge(
                    $"edge:{wtNodeId}->{subNodeId}",
                    wtNodeId,
                    subNodeId,
                    GraphEdgeKind.DependsOn,
                    sub.Status,
                    null,
                    sub.Status is WorkStatus.InProgress or WorkStatus.PendingApproval));
            }

            foreach (var evt in jobEvents)
            {
                var fromId = $"bot:{evt.FromBotId}";
                var toId = $"bot:{evt.ToBotId}";
                if (rawNodes.Any(n => n.Id == fromId) && rawNodes.Any(n => n.Id == toId))
                {
                    edges.Add(new GraphEdge(
                        $"edge:a2a:{evt.Id}",
                        fromId,
                        toId,
                        GraphEdgeKind.A2ACommunication,
                        evt.IsActive ? WorkStatus.InProgress : WorkStatus.Completed,
                        evt.Message,
                        evt.IsActive));
                }
            }

            var degreeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var edge in edges)
            {
                degreeCounts[edge.SourceId] = degreeCounts.GetValueOrDefault(edge.SourceId) + 1;
                degreeCounts[edge.TargetId] = degreeCounts.GetValueOrDefault(edge.TargetId) + 1;
            }

            var finalNodes = rawNodes
                .Select(n => n with { ConnectionCount = degreeCounts.GetValueOrDefault(n.Id) })
                .ToList();

            return new JobGraphSnapshot(
                job.Id,
                job.Title,
                job.Summary,
                job.Status,
                job.IsApprovalPending,
                job.PendingApprovalNote,
                finalNodes,
                edges,
                jobEvents.Count(e => e.IsActive));
        }
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeJobId)
    {
        var bot = new BotModel(
            $"bot-{Guid.NewGuid().ToString("N")[..8]}",
            name.Trim(),
            string.IsNullOrWhiteSpace(role) ? "커스텀 역할" : role.Trim(),
            agentType,
            string.IsNullOrWhiteSpace(description) ? "사용자가 추가한 에이전트 봇" : description.Trim(),
            BotStatus.Idle,
            "세션 대기 중");

        lock (_sync)
        {
            _bots.Add(bot);

            if (!string.IsNullOrWhiteSpace(activeJobId))
            {
                var idx = _jobs.FindIndex(j => j.Id == activeJobId);
                if (idx >= 0)
                {
                    var current = _jobs[idx];
                    var updatedParticipants = current.ParticipantBotIds.Append(bot.Id).Distinct().ToList();
                    _jobs[idx] = current with { ParticipantBotIds = updatedParticipants };
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return bot;
    }

    public async Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeJobId,
        CancellationToken cancellationToken = default)
    {
        var normalized = Path.GetFullPath(folderPath.Trim());
        var folderName = Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName))
        {
            folderName = normalized;
        }

        var branch = await _gitService.GetCurrentBranchAsync(normalized, cancellationToken);
        var discoveredWorktrees = await _gitService.ListWorktreesAsync(normalized, cancellationToken);

        ProjectModel registered;
        lock (_sync)
        {
            var existing = _projects.FirstOrDefault(
                p => string.Equals(p.RootPath, normalized, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                registered = existing;
            }
            else
            {
                registered = new ProjectModel(
                    $"proj-{Guid.NewGuid().ToString("N")[..8]}",
                    folderName,
                    normalized,
                    branch,
                    "로컬 디스크에서 등록한 Git 프로젝트",
                    Directory.Exists(normalized));
                _projects.Add(registered);
            }

            if (!string.IsNullOrWhiteSpace(activeJobId))
            {
                var jobIndex = _jobs.FindIndex(j => j.Id == activeJobId);
                if (jobIndex >= 0)
                {
                    var job = _jobs[jobIndex];
                    if (!job.RelatedProjectIds.Contains(registered.Id))
                    {
                        var updatedProjects = job.RelatedProjectIds.Append(registered.Id).ToList();
                        _jobs[jobIndex] = job with { RelatedProjectIds = updatedProjects };
                    }

                    var defaultBotId = job.ParticipantBotIds.FirstOrDefault() ?? _bots.First().Id;
                    var wtSource = discoveredWorktrees.Count > 0
                        ? discoveredWorktrees
                        : [new DiscoveredWorktree(normalized, branch)];

                    foreach (var wt in wtSource)
                    {
                        var alreadyExists = _worktrees.Any(
                            existingWt => existingWt.JobId == activeJobId &&
                                          string.Equals(existingWt.Path, wt.Path, StringComparison.OrdinalIgnoreCase));
                        if (alreadyExists)
                        {
                            continue;
                        }

                        var wtName = Path.GetFileName(wt.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.IsNullOrWhiteSpace(wtName))
                        {
                            wtName = registered.Name;
                        }

                        _worktrees.Add(new WorktreeModel(
                            $"wt-{Guid.NewGuid().ToString("N")[..8]}",
                            registered.Id,
                            activeJobId,
                            wtName,
                            wt.Branch,
                            wt.Path,
                            defaultBotId,
                            $"로컬 워크트리 ({wt.Branch})",
                            WorkStatus.InProgress,
                            10,
                            0,
                            Directory.Exists(wt.Path)));
                    }
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return registered;
    }

    public bool ApproveJob(string jobId)
    {
        var changed = false;

        lock (_sync)
        {
            var jobIndex = _jobs.FindIndex(j => j.Id == jobId);
            if (jobIndex < 0)
            {
                return false;
            }

            var job = _jobs[jobIndex];
            if (!job.IsApprovalPending)
            {
                return false;
            }

            _jobs[jobIndex] = job with
            {
                IsApprovalPending = false,
                PendingApprovalNote = null,
                Status = WorkStatus.InProgress
            };

            for (var i = 0; i < _worktrees.Count; i++)
            {
                if (_worktrees[i].JobId == jobId && _worktrees[i].Status == WorkStatus.PendingApproval)
                {
                    _worktrees[i] = _worktrees[i] with { Status = WorkStatus.InProgress };
                }
            }

            for (var i = 0; i < _subtasks.Count; i++)
            {
                if (_subtasks[i].JobId == jobId && _subtasks[i].Status == WorkStatus.PendingApproval)
                {
                    _subtasks[i] = _subtasks[i] with { Status = WorkStatus.Completed };
                }
            }

            for (var i = 0; i < _bots.Count; i++)
            {
                if (job.ParticipantBotIds.Contains(_bots[i].Id) && _bots[i].Status == BotStatus.WaitingApproval)
                {
                    _bots[i] = _bots[i] with
                    {
                        Status = BotStatus.Working,
                        CurrentActivity = "승인 완료 — 후속 작업 진행 중"
                    };
                }
            }

            changed = true;
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    public A2AEvent RecordA2AEvent(string jobId, string fromBotId, string toBotId, string message)
    {
        var evt = new A2AEvent(
            $"a2a-{Guid.NewGuid().ToString("N")[..8]}",
            jobId,
            fromBotId,
            toBotId,
            message,
            DateTimeOffset.Now,
            true);

        lock (_sync)
        {
            _a2aEvents.Add(evt);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return evt;
    }

    private static WorkStatus MapBotStatusToWorkStatus(BotStatus status)
    {
        return status switch
        {
            BotStatus.Working => WorkStatus.InProgress,
            BotStatus.WaitingApproval => WorkStatus.PendingApproval,
            BotStatus.Idle => WorkStatus.Completed,
            BotStatus.Offline => WorkStatus.Planned,
            _ => WorkStatus.Planned
        };
    }
}
