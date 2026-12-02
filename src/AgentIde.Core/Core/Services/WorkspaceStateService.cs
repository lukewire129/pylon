using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IWorkspaceStateService
{
    event EventHandler? StateChanged;
    event EventHandler<BotProposalModel>? BotProposalSubmitted;

    AppUiState? InitialUiState { get; }
    bool HasLoadedPersistedState { get; }

    IReadOnlyList<BotModel> GetAllBots();
    IReadOnlyList<BotModel> GetBotsForScope(string? jobId);
    IReadOnlyList<ProjectGroupModel> GetProjectGroups();
    IReadOnlyList<ProjectModel> GetAllProjects();
    IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? jobId);
    IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? jobId);
    IReadOnlyList<WorktreeModel> GetAllWorktrees();
    IReadOnlyList<WorktreeModel> GetWorktreesForJob(string jobId);
    IReadOnlyList<JobModel> GetJobs();
    IReadOnlyList<A2AEvent> GetA2AEvents(string? jobId = null);

    BotModel? GetBot(string botId);
    ProjectModel? GetProject(string projectId);
    WorktreeModel? GetWorktree(string worktreeId);
    JobModel? GetJob(string jobId);

    JobGraphSnapshot? BuildJobGraph(string jobId);

    ProjectGroupModel AddProjectGroup(string name);

    BotModel AddBot(string name, string role, AgentType agentType, string description, string? activeJobId);
    BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeJobId,
        string? harnessPath,
        BotRolePreset rolePreset,
        bool scaffoldHarness = true);

    BotModel? UpdateBot(string botId, BotUpdateRequest update);
    void UpdateBotLastWorkingDirectory(string botId, string workingDirectory);

    BotProposalModel SubmitCreateBotProposal(BotCreateProposalRequest request);
    BotProposalModel? SubmitDeleteBotProposal(
        string botId,
        string? reason = null,
        string? requestedBy = null,
        bool preserveHarnessOnDisk = true);
    IReadOnlyList<BotProposalModel> GetBotProposals(bool pendingOnly = false);
    BotProposalModel? GetBotProposal(string proposalId);
    BotProposalDecisionResult ApproveBotProposal(string proposalId, bool? preserveHarnessOnDiskOverride = null);
    BotProposalDecisionResult RejectBotProposal(string proposalId);

    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeJobId, CancellationToken cancellationToken = default);
    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeJobId, string? groupId, CancellationToken cancellationToken = default);
    WorktreeModel AddWorktree(WorktreeCreateRequest request);
    WorktreeModel? UpdateWorktreePurpose(string worktreeId, string purpose);
    WorktreeModel? UpdateWorktree(string worktreeId, WorktreeUpdateRequest request);
    bool ApproveJob(string jobId);
    A2AEvent RecordA2AEvent(string jobId, string fromBotId, string toBotId, string message);

    AppPersistedState CreatePersistedSnapshot(AppUiState uiState);
    void PersistState(AppUiState uiState);
}

public sealed class WorkspaceStateService : IWorkspaceStateService
{
    private readonly object _sync = new();
    private readonly IGitService _gitService;
    private readonly IBotHarnessService _botHarnessService;
    private readonly IAppStateStore? _appStateStore;
    private readonly List<BotModel> _bots;
    private readonly List<ProjectGroupModel> _projectGroups;
    private readonly List<ProjectModel> _projects;
    private readonly List<WorktreeModel> _worktrees;
    private readonly List<SubtaskModel> _subtasks;
    private readonly List<JobModel> _jobs;
    private readonly List<A2AEvent> _a2aEvents;
    private readonly List<BotProposalModel> _botProposals;

    public event EventHandler? StateChanged;
    public event EventHandler<BotProposalModel>? BotProposalSubmitted;

    public AppUiState? InitialUiState { get; }
    public bool HasLoadedPersistedState { get; }

    public WorkspaceStateService(
        IGitService gitService,
        SeedData? seedData = null,
        IBotHarnessService? botHarnessService = null,
        IAppStateStore? appStateStore = null)
    {
        _gitService = gitService;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _appStateStore = appStateStore;

        var loaded = seedData is null ? _appStateStore?.Load() : null;
        if (loaded is not null)
        {
            HasLoadedPersistedState = true;
            InitialUiState = loaded.Ui;
            _bots = loaded.Bots ?? [];
            _projectGroups = loaded.ProjectGroups is { Count: > 0 }
                ? loaded.ProjectGroups
                : CreateDefaultProjectGroups();
            _projects = loaded.Projects ?? [];
            _worktrees = loaded.Worktrees ?? [];
            _subtasks = loaded.Subtasks ?? [];
            _jobs = loaded.Jobs ?? [];
            _a2aEvents = loaded.A2AEvents ?? [];
            _botProposals = loaded.BotProposals ?? [];
            return;
        }

        var seed = seedData ?? SampleWorkspaceSeed.Create();
        _bots = seed.Bots;
        _projectGroups = seed.ProjectGroups is { Count: > 0 }
            ? seed.ProjectGroups
            : CreateDefaultProjectGroups();
        _projects = seed.Projects;
        _worktrees = seed.Worktrees;
        _subtasks = seed.Subtasks;
        _jobs = seed.Jobs;
        _a2aEvents = seed.A2AEvents;
        _botProposals = [];

        if (_appStateStore is not null)
        {
            var initialUi = new AppUiState(
                AppThemeMode.Dark,
                SampleWorkspaceSeed.Job1Id,
                IsAllScope: false,
                OpenTabs: [],
                ActiveTabKey: null);
            PersistState(initialUi);
        }
    }

    private static List<ProjectGroupModel> CreateDefaultProjectGroups()
    {
        return
        [
            new ProjectGroupModel(DefaultProjectGroupIds.Company, "회사 프로젝트", IsDefault: true),
            new ProjectGroupModel(DefaultProjectGroupIds.Personal, "개인 프로젝트", IsDefault: true)
        ];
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

    public IReadOnlyList<ProjectGroupModel> GetProjectGroups()
    {
        lock (_sync)
        {
            return _projectGroups.ToList();
        }
    }

    public ProjectGroupModel AddProjectGroup(string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("프로젝트 그룹 이름을 입력해 주세요.", nameof(name));
        }

        ProjectGroupModel group;
        lock (_sync)
        {
            var existing = _projectGroups.FirstOrDefault(
                g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            group = new ProjectGroupModel($"grp-{Guid.NewGuid().ToString("N")[..8]}", trimmed);
            _projectGroups.Add(group);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return group;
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
            return BuildSidebarProjectItemsLocked(jobId);
        }
    }

    public IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? jobId)
    {
        lock (_sync)
        {
            var items = BuildSidebarProjectItemsLocked(jobId);
            var isAllScope = string.IsNullOrWhiteSpace(jobId);
            var categories = new List<SidebarProjectCategory>();
            var assignedProjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in _projectGroups)
            {
                var groupProjects = items
                    .Where(item => string.Equals(item.Project.GroupId, group.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (var item in groupProjects)
                {
                    assignedProjectIds.Add(item.Project.Id);
                }

                // In Job scope, hide empty groups; in All scope, show all groups so user sees newly added groups.
                if (isAllScope || groupProjects.Count > 0)
                {
                    categories.Add(new SidebarProjectCategory(group, groupProjects));
                }
            }

            var uncategorized = items
                .Where(item => !assignedProjectIds.Contains(item.Project.Id))
                .ToList();

            if (uncategorized.Count > 0)
            {
                var fallbackGroup = new ProjectGroupModel(DefaultProjectGroupIds.Uncategorized, "미분류", IsDefault: true);
                categories.Add(new SidebarProjectCategory(fallbackGroup, uncategorized));
            }

            return categories;
        }
    }

    private List<SidebarProjectGroup> BuildSidebarProjectItemsLocked(string? jobId)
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
                    null,
                    wt.EffectivePurpose));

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
        return AddBot(
            name,
            role,
            agentType,
            description,
            activeJobId,
            harnessPath: null,
            rolePreset: BotRolePreset.Custom,
            scaffoldHarness: false);
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeJobId,
        string? harnessPath,
        BotRolePreset rolePreset,
        bool scaffoldHarness = true)
    {
        var trimmedName = name.Trim();
        var effectiveRole = string.IsNullOrWhiteSpace(role)
            ? BotRolePresetMetadata.GetDefaultRoleSummary(rolePreset)
            : role.Trim();
        var effectiveHarness = string.IsNullOrWhiteSpace(harnessPath)
            ? _botHarnessService.GetDefaultHarnessPath(trimmedName)
            : Path.GetFullPath(harnessPath.Trim());

        var bot = new BotModel(
            $"bot-{Guid.NewGuid().ToString("N")[..8]}",
            trimmedName,
            effectiveRole,
            agentType,
            string.IsNullOrWhiteSpace(description) ? "사용자가 추가한 에이전트 봇" : description.Trim(),
            BotStatus.Idle,
            "세션 대기 중",
            effectiveHarness,
            rolePreset);

        if (scaffoldHarness)
        {
            _botHarnessService.ScaffoldHarness(bot);
        }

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

    public BotModel? UpdateBot(string botId, BotUpdateRequest update)
    {
        BotModel? updated;
        lock (_sync)
        {
            var idx = _bots.FindIndex(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _bots[idx];
            updated = current with
            {
                Name = string.IsNullOrWhiteSpace(update.Name) ? current.Name : update.Name.Trim(),
                Role = string.IsNullOrWhiteSpace(update.Role) ? current.Role : update.Role.Trim(),
                RolePreset = update.RolePreset ?? current.RolePreset,
                AgentType = update.AgentType ?? current.AgentType,
                Description = update.Description is null ? current.Description : update.Description.Trim(),
                Status = update.Status ?? current.Status,
                CurrentActivity = update.CurrentActivity is null ? current.CurrentActivity : update.CurrentActivity.Trim(),
                HarnessPath = string.IsNullOrWhiteSpace(update.HarnessPath)
                    ? current.HarnessPath
                    : Path.GetFullPath(update.HarnessPath.Trim())
            };

            _bots[idx] = updated;
        }

        // Silent update by owner decision: refresh state, never emit BotProposalSubmitted.
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public void UpdateBotLastWorkingDirectory(string botId, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return;
        }

        var normalized = Path.GetFullPath(workingDirectory.Trim());
        var changed = false;

        lock (_sync)
        {
            var idx = _bots.FindIndex(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && !string.Equals(_bots[idx].LastWorkingDirectory, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _bots[idx] = _bots[idx] with { LastWorkingDirectory = normalized };
                changed = true;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public AppPersistedState CreatePersistedSnapshot(AppUiState uiState)
    {
        lock (_sync)
        {
            return new AppPersistedState(
                AppPersistedState.CurrentSchemaVersion,
                DateTimeOffset.Now,
                _bots.ToList(),
                _projectGroups.ToList(),
                _projects.ToList(),
                _worktrees.ToList(),
                _subtasks.ToList(),
                _jobs.ToList(),
                _a2aEvents.ToList(),
                _botProposals.ToList(),
                uiState);
        }
    }

    public void PersistState(AppUiState uiState)
    {
        if (_appStateStore is null)
        {
            return;
        }

        var snapshot = CreatePersistedSnapshot(uiState);
        _appStateStore.Save(snapshot);
    }

    public BotProposalModel SubmitCreateBotProposal(BotCreateProposalRequest request)
    {
        var trimmedName = request.Name.Trim();
        var effectiveRole = string.IsNullOrWhiteSpace(request.Role)
            ? BotRolePresetMetadata.GetDefaultRoleSummary(request.RolePreset)
            : request.Role.Trim();
        var effectiveHarness = string.IsNullOrWhiteSpace(request.HarnessPath)
            ? _botHarnessService.GetDefaultHarnessPath(trimmedName)
            : Path.GetFullPath(request.HarnessPath.Trim());

        var proposal = new BotProposalModel(
            $"prop-{Guid.NewGuid().ToString("N")[..8]}",
            BotProposalKind.Create,
            BotProposalStatus.Pending,
            DateTimeOffset.Now,
            string.IsNullOrWhiteSpace(request.RequestedBy) ? "local-api" : request.RequestedBy.Trim(),
            string.IsNullOrWhiteSpace(request.Reason) ? "외부/에이전트 봇 생성 요청" : request.Reason.Trim(),
            TargetBotId: null,
            BotName: trimmedName,
            Role: effectiveRole,
            RolePreset: request.RolePreset,
            AgentType: request.AgentType,
            Description: string.IsNullOrWhiteSpace(request.Description) ? "제안 승인으로 생성되는 에이전트 봇" : request.Description.Trim(),
            HarnessPath: effectiveHarness,
            ActiveJobId: request.ActiveJobId,
            PreserveHarnessOnDisk: true);

        lock (_sync)
        {
            _botProposals.Insert(0, proposal);
        }

        BotProposalSubmitted?.Invoke(this, proposal);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return proposal;
    }

    public BotProposalModel? SubmitDeleteBotProposal(
        string botId,
        string? reason = null,
        string? requestedBy = null,
        bool preserveHarnessOnDisk = true)
    {
        BotProposalModel? proposal;
        lock (_sync)
        {
            var target = _bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                return null;
            }

            proposal = new BotProposalModel(
                $"prop-{Guid.NewGuid().ToString("N")[..8]}",
                BotProposalKind.Delete,
                BotProposalStatus.Pending,
                DateTimeOffset.Now,
                string.IsNullOrWhiteSpace(requestedBy) ? "local-api" : requestedBy.Trim(),
                string.IsNullOrWhiteSpace(reason) ? "외부/에이전트 봇 삭제 요청" : reason.Trim(),
                TargetBotId: target.Id,
                BotName: target.Name,
                Role: target.Role,
                RolePreset: target.RolePreset,
                AgentType: target.AgentType,
                Description: target.Description,
                HarnessPath: target.HarnessPath,
                ActiveJobId: null,
                PreserveHarnessOnDisk: preserveHarnessOnDisk);

            _botProposals.Insert(0, proposal);
        }

        BotProposalSubmitted?.Invoke(this, proposal);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return proposal;
    }

    public IReadOnlyList<BotProposalModel> GetBotProposals(bool pendingOnly = false)
    {
        lock (_sync)
        {
            return pendingOnly
                ? _botProposals.Where(p => p.IsPending).ToList()
                : _botProposals.ToList();
        }
    }

    public BotProposalModel? GetBotProposal(string proposalId)
    {
        lock (_sync)
        {
            return _botProposals.FirstOrDefault(p => string.Equals(p.Id, proposalId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public BotProposalDecisionResult ApproveBotProposal(string proposalId, bool? preserveHarnessOnDiskOverride = null)
    {
        BotProposalModel? targetProposal;
        lock (_sync)
        {
            var idx = _botProposals.FindIndex(p => string.Equals(p.Id, proposalId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return new BotProposalDecisionResult(false, "제안을 찾을 수 없습니다.");
            }

            targetProposal = _botProposals[idx];
            if (!targetProposal.IsPending)
            {
                return new BotProposalDecisionResult(false, "이미 처리된 제안입니다.", targetProposal);
            }
        }

        if (targetProposal.IsCreate)
        {
            var createdBot = new BotModel(
                $"bot-{Guid.NewGuid().ToString("N")[..8]}",
                targetProposal.BotName,
                targetProposal.Role,
                targetProposal.AgentType,
                targetProposal.Description,
                BotStatus.Idle,
                "승인 완료 · 세션 대기 중",
                targetProposal.HarnessPath,
                targetProposal.RolePreset);

            _botHarnessService.ScaffoldHarness(createdBot);

            BotProposalModel approvedProposal;
            lock (_sync)
            {
                var idx = _botProposals.FindIndex(p => p.Id == targetProposal.Id);
                if (idx < 0 || !_botProposals[idx].IsPending)
                {
                    return new BotProposalDecisionResult(false, "이미 처리된 제안입니다.");
                }

                _bots.Add(createdBot);

                if (!string.IsNullOrWhiteSpace(targetProposal.ActiveJobId))
                {
                    var jobIdx = _jobs.FindIndex(j => j.Id == targetProposal.ActiveJobId);
                    if (jobIdx >= 0)
                    {
                        var job = _jobs[jobIdx];
                        var participants = job.ParticipantBotIds.Append(createdBot.Id).Distinct().ToList();
                        _jobs[jobIdx] = job with { ParticipantBotIds = participants };
                    }
                }

                approvedProposal = _botProposals[idx] with { Status = BotProposalStatus.Approved };
                _botProposals[idx] = approvedProposal;
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return new BotProposalDecisionResult(
                true,
                $"봇 '{createdBot.Name}' 생성 승인 및 하네스 스캐폴딩을 완료했습니다.",
                approvedProposal,
                createdBot);
        }

        // Delete proposal approval
        var preserveOnDisk = preserveHarnessOnDiskOverride ?? targetProposal.PreserveHarnessOnDisk;
        BotModel? removedBot = null;
        BotProposalModel approvedDelete;

        lock (_sync)
        {
            var idx = _botProposals.FindIndex(p => p.Id == targetProposal.Id);
            if (idx < 0 || !_botProposals[idx].IsPending)
            {
                return new BotProposalDecisionResult(false, "이미 처리된 제안입니다.");
            }

            var botIdx = _bots.FindIndex(b => string.Equals(b.Id, targetProposal.TargetBotId, StringComparison.OrdinalIgnoreCase));
            if (botIdx >= 0)
            {
                removedBot = _bots[botIdx];
                _bots.RemoveAt(botIdx);

                for (var i = 0; i < _jobs.Count; i++)
                {
                    if (_jobs[i].ParticipantBotIds.Contains(removedBot.Id))
                    {
                        var filtered = _jobs[i].ParticipantBotIds
                            .Where(id => !string.Equals(id, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        _jobs[i] = _jobs[i] with { ParticipantBotIds = filtered };
                    }
                }
            }

            approvedDelete = _botProposals[idx] with
            {
                Status = BotProposalStatus.Approved,
                PreserveHarnessOnDisk = preserveOnDisk
            };
            _botProposals[idx] = approvedDelete;
        }

        if (!preserveOnDisk)
        {
            _botHarnessService.DeleteHarnessDirectory(removedBot?.HarnessPath ?? targetProposal.HarnessPath);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        var diskNote = preserveOnDisk ? "하네스 폴더 보존" : "하네스 폴더 삭제";
        return new BotProposalDecisionResult(
            true,
            $"봇 '{targetProposal.BotName}' 삭제를 승인했습니다 ({diskNote}).",
            approvedDelete,
            removedBot);
    }

    public BotProposalDecisionResult RejectBotProposal(string proposalId)
    {
        BotProposalModel rejected;
        lock (_sync)
        {
            var idx = _botProposals.FindIndex(p => string.Equals(p.Id, proposalId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return new BotProposalDecisionResult(false, "제안을 찾을 수 없습니다.");
            }

            if (!_botProposals[idx].IsPending)
            {
                return new BotProposalDecisionResult(false, "이미 처리된 제안입니다.", _botProposals[idx]);
            }

            rejected = _botProposals[idx] with { Status = BotProposalStatus.Rejected };
            _botProposals[idx] = rejected;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return new BotProposalDecisionResult(true, $"'{rejected.BotName}' {rejected.KindLabel}을 거절했습니다.", rejected);
    }

    public Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeJobId,
        CancellationToken cancellationToken = default)
    {
        return RegisterLocalProjectAsync(folderPath, activeJobId, groupId: null, cancellationToken);
    }

    public async Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeJobId,
        string? groupId,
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
            var targetGroupId = ResolveGroupIdLocked(groupId);
            var existingIdx = _projects.FindIndex(
                p => string.Equals(p.RootPath, normalized, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                var existing = _projects[existingIdx];
                if (!string.IsNullOrWhiteSpace(groupId) && !string.Equals(existing.GroupId, targetGroupId, StringComparison.OrdinalIgnoreCase))
                {
                    existing = existing with { GroupId = targetGroupId };
                    _projects[existingIdx] = existing;
                }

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
                    Directory.Exists(normalized),
                    targetGroupId);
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

    public WorktreeModel AddWorktree(WorktreeCreateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectId))
        {
            throw new ArgumentException("프로젝트를 선택해 주세요.", nameof(request));
        }

        var trimmedName = request.Name.Trim();
        var trimmedBranch = request.BranchName.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            throw new ArgumentException("워크트리 이름을 입력해 주세요.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            throw new ArgumentException("브랜치 이름을 입력해 주세요.", nameof(request));
        }

        var trimmedPurpose = request.Purpose?.Trim() ?? string.Empty;

        WorktreeModel created;
        lock (_sync)
        {
            var project = _projects.FirstOrDefault(p => string.Equals(p.Id, request.ProjectId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"프로젝트를 찾을 수 없습니다: {request.ProjectId}");

            var targetJobId = !string.IsNullOrWhiteSpace(request.JobId) &&
                              _jobs.Any(j => string.Equals(j.Id, request.JobId, StringComparison.OrdinalIgnoreCase))
                ? request.JobId.Trim()
                : _jobs.FirstOrDefault()?.Id ?? SampleWorkspaceSeed.Job1Id;

            var jobIndex = _jobs.FindIndex(j => string.Equals(j.Id, targetJobId, StringComparison.OrdinalIgnoreCase));
            var defaultBotId = !string.IsNullOrWhiteSpace(request.AssignedBotId) &&
                               _bots.Any(b => string.Equals(b.Id, request.AssignedBotId, StringComparison.OrdinalIgnoreCase))
                ? request.AssignedBotId.Trim()
                : (jobIndex >= 0 ? _jobs[jobIndex].ParticipantBotIds.FirstOrDefault() : null)
                  ?? _bots.FirstOrDefault()?.Id
                  ?? string.Empty;

            var effectivePath = !string.IsNullOrWhiteSpace(request.Path)
                ? Path.GetFullPath(request.Path.Trim())
                : Path.Combine(project.RootPath, ".wt", trimmedName);

            var taskSummary = !string.IsNullOrWhiteSpace(request.TaskSummary)
                ? request.TaskSummary.Trim()
                : (!string.IsNullOrWhiteSpace(trimmedPurpose)
                    ? trimmedPurpose
                    : $"새 워크트리 ({trimmedBranch})");

            created = new WorktreeModel(
                $"wt-{Guid.NewGuid().ToString("N")[..8]}",
                project.Id,
                targetJobId,
                trimmedName,
                trimmedBranch,
                effectivePath,
                defaultBotId,
                taskSummary,
                WorkStatus.InProgress,
                DurationMinutes: 1,
                ChangedFilesCount: 0,
                IsRealPath: Directory.Exists(effectivePath),
                Purpose: trimmedPurpose);

            _worktrees.Add(created);

            if (jobIndex >= 0)
            {
                var job = _jobs[jobIndex];
                var relatedProjects = job.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                    ? job.RelatedProjectIds
                    : job.RelatedProjectIds.Append(project.Id).ToList();
                var participants = !string.IsNullOrWhiteSpace(defaultBotId) &&
                                   !job.ParticipantBotIds.Contains(defaultBotId, StringComparer.OrdinalIgnoreCase)
                    ? job.ParticipantBotIds.Append(defaultBotId).ToList()
                    : job.ParticipantBotIds;

                _jobs[jobIndex] = job with
                {
                    RelatedProjectIds = relatedProjects,
                    ParticipantBotIds = participants
                };
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return created;
    }

    public WorktreeModel? UpdateWorktreePurpose(string worktreeId, string purpose)
    {
        return UpdateWorktree(worktreeId, new WorktreeUpdateRequest(Purpose: purpose));
    }

    public WorktreeModel? UpdateWorktree(string worktreeId, WorktreeUpdateRequest request)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        WorktreeModel? updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _worktrees[idx];
            var nextPurpose = request.Purpose is null ? current.Purpose : request.Purpose.Trim();
            updated = current with
            {
                Purpose = nextPurpose,
                TaskSummary = request.TaskSummary is null ? current.TaskSummary : request.TaskSummary.Trim(),
                Status = request.Status ?? current.Status,
                AssignedBotId = string.IsNullOrWhiteSpace(request.AssignedBotId) ? current.AssignedBotId : request.AssignedBotId.Trim()
            };

            _worktrees[idx] = updated;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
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

    private string ResolveGroupIdLocked(string? requestedGroupId)
    {
        if (!string.IsNullOrWhiteSpace(requestedGroupId) &&
            _projectGroups.Any(g => string.Equals(g.Id, requestedGroupId, StringComparison.OrdinalIgnoreCase)))
        {
            return requestedGroupId;
        }

        return _projectGroups.FirstOrDefault()?.Id ?? DefaultProjectGroupIds.Uncategorized;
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
