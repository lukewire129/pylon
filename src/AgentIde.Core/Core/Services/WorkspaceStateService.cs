using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IWorkspaceStateService
{
    event EventHandler? StateChanged;
    event EventHandler<BotProposalModel>? BotProposalSubmitted;

    AppUiState? InitialUiState { get; }
    bool HasLoadedPersistedState { get; }

    IReadOnlyList<BotModel> GetAllBots();
    IReadOnlyList<BotModel> GetBotsForScope(string? ticketId);
    IReadOnlyList<ProjectGroupModel> GetProjectGroups();
    IReadOnlyList<ProjectModel> GetAllProjects();
    IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? ticketId);
    IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? ticketId);
    IReadOnlyList<WorktreeModel> GetAllWorktrees();
    IReadOnlyList<WorktreeModel> GetWorktreesForTicket(string ticketId);
    IReadOnlyList<TicketModel> GetTickets();
    IReadOnlyList<A2AEvent> GetA2AEvents(string? ticketId = null);

    BotModel? GetBot(string botId);
    ProjectModel? GetProject(string projectId);
    WorktreeModel? GetWorktree(string worktreeId);
    TicketModel? GetTicket(string ticketId);

    TicketGraphSnapshot? BuildTicketGraph(string ticketId);

    ProjectGroupModel AddProjectGroup(string name);

    BotModel AddBot(string name, string role, AgentType agentType, string description, string? activeTicketId);
    BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeTicketId,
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

    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeTicketId, CancellationToken cancellationToken = default);
    Task<ProjectModel> RegisterLocalProjectAsync(string folderPath, string? activeTicketId, string? groupId, CancellationToken cancellationToken = default);
    WorktreeModel AddWorktree(WorktreeCreateRequest request);
    WorktreeModel? UpdateWorktreePurpose(string worktreeId, string purpose);
    WorktreeModel? UpdateWorktree(string worktreeId, WorktreeUpdateRequest request);
    bool ApproveTicket(string ticketId);
    A2AEvent RecordA2AEvent(string ticketId, string fromBotId, string toBotId, string message);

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
    private readonly List<TicketModel> _tickets;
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
            _tickets = loaded.Tickets ?? [];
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
        _tickets = seed.Tickets;
        _a2aEvents = seed.A2AEvents;
        _botProposals = [];

        if (_appStateStore is not null)
        {
            var initialUi = new AppUiState(
                AppThemeMode.Dark,
                SampleWorkspaceSeed.Ticket1Id,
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

    public IReadOnlyList<BotModel> GetBotsForScope(string? ticketId)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(ticketId))
            {
                return _bots.ToList();
            }

            var ticket = _tickets.FirstOrDefault(t => t.Id == ticketId);
            if (ticket is null)
            {
                return [];
            }

            var participantSet = ticket.ParticipantBotIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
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

    public IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? ticketId)
    {
        lock (_sync)
        {
            return BuildSidebarProjectItemsLocked(ticketId);
        }
    }

    public IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? ticketId)
    {
        lock (_sync)
        {
            var items = BuildSidebarProjectItemsLocked(ticketId);
            var isAllScope = string.IsNullOrWhiteSpace(ticketId);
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

                // In Ticket scope, hide empty groups; in All scope, show all groups so user sees newly added groups.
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

    private List<SidebarProjectGroup> BuildSidebarProjectItemsLocked(string? ticketId)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            // All scope: show ONLY raw projects with worktrees hidden.
            return _projects
                .Select(p => new SidebarProjectGroup(p, [], ShowWorktrees: false))
                .ToList();
        }

        var ticket = _tickets.FirstOrDefault(t => t.Id == ticketId);
        if (ticket is null)
        {
            return [];
        }

        var relatedIds = ticket.RelatedProjectIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = new List<SidebarProjectGroup>();

        foreach (var project in _projects)
        {
            if (!relatedIds.Contains(project.Id))
            {
                continue;
            }

            var projectWorktrees = _worktrees
                .Where(w => w.TicketId == ticketId && w.ProjectId == project.Id)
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

    public IReadOnlyList<WorktreeModel> GetWorktreesForTicket(string ticketId)
    {
        lock (_sync)
        {
            return _worktrees.Where(w => w.TicketId == ticketId).ToList();
        }
    }

    public IReadOnlyList<TicketModel> GetTickets()
    {
        lock (_sync)
        {
            return _tickets.ToList();
        }
    }

    public IReadOnlyList<A2AEvent> GetA2AEvents(string? ticketId = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(ticketId))
            {
                return _a2aEvents.ToList();
            }

            return _a2aEvents.Where(e => e.TicketId == ticketId).ToList();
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

    public TicketModel? GetTicket(string ticketId)
    {
        lock (_sync)
        {
            return _tickets.FirstOrDefault(t => t.Id == ticketId);
        }
    }

    public TicketGraphSnapshot? BuildTicketGraph(string ticketId)
    {
        lock (_sync)
        {
            var ticket = _tickets.FirstOrDefault(t => t.Id == ticketId);
            if (ticket is null)
            {
                return null;
            }

            var ticketBots = _bots
                .Where(b => ticket.ParticipantBotIds.Contains(b.Id))
                .ToList();
            var ticketProjects = _projects
                .Where(p => ticket.RelatedProjectIds.Contains(p.Id))
                .ToList();
            var ticketWorktrees = _worktrees
                .Where(w => w.TicketId == ticketId)
                .ToList();
            var ticketSubtasks = _subtasks
                .Where(s => s.TicketId == ticketId)
                .ToList();
            var ticketEvents = _a2aEvents
                .Where(e => e.TicketId == ticketId)
                .ToList();

            var botNameLookup = _bots.ToDictionary(b => b.Id, b => b.Name);
            var edges = new List<GraphEdge>();
            var rawNodes = new List<GraphNode>();

            var hubId = $"hub:{ticket.Id}";
            var totalMinutes = ticketWorktrees.Sum(w => w.DurationMinutes);

            rawNodes.Add(new GraphNode(
                hubId,
                ticket.Title,
                ticket.StatusText,
                GraphNodeKind.TicketHub,
                ticket.Status,
                Math.Max(totalMinutes, 20),
                0,
                null,
                null,
                null,
                null,
                null,
                ticket.Summary,
                null));

            foreach (var bot in ticketBots)
            {
                var botNodeId = $"bot:{bot.Id}";
                var botDuration = ticketWorktrees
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

            foreach (var project in ticketProjects)
            {
                var projNodeId = $"proj:{project.Id}";
                var projMinutes = ticketWorktrees
                    .Where(w => w.ProjectId == project.Id)
                    .Sum(w => w.DurationMinutes);

                rawNodes.Add(new GraphNode(
                    projNodeId,
                    project.Name,
                    project.DefaultBranch,
                    GraphNodeKind.Project,
                    ticket.Status,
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
                    ticket.Status,
                    null,
                    false));
            }

            foreach (var wt in ticketWorktrees)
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

                if (ticketBots.Any(b => b.Id == wt.AssignedBotId))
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

            foreach (var sub in ticketSubtasks)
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

            foreach (var evt in ticketEvents)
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

            return new TicketGraphSnapshot(
                ticket.Id,
                ticket.Title,
                ticket.Summary,
                ticket.Status,
                ticket.IsApprovalPending,
                ticket.PendingApprovalNote,
                finalNodes,
                edges,
                ticketEvents.Count(e => e.IsActive));
        }
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeTicketId)
    {
        return AddBot(
            name,
            role,
            agentType,
            description,
            activeTicketId,
            harnessPath: null,
            rolePreset: BotRolePreset.Custom,
            scaffoldHarness: false);
    }

    public BotModel AddBot(
        string name,
        string role,
        AgentType agentType,
        string description,
        string? activeTicketId,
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

            if (!string.IsNullOrWhiteSpace(activeTicketId))
            {
                var idx = _tickets.FindIndex(t => t.Id == activeTicketId);
                if (idx >= 0)
                {
                    var current = _tickets[idx];
                    var updatedParticipants = current.ParticipantBotIds.Append(bot.Id).Distinct().ToList();
                    _tickets[idx] = current with { ParticipantBotIds = updatedParticipants };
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
                _tickets.ToList(),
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
            ActiveTicketId: request.ActiveTicketId,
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
                ActiveTicketId: null,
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

                if (!string.IsNullOrWhiteSpace(targetProposal.ActiveTicketId))
                {
                    var ticketIdx = _tickets.FindIndex(t => t.Id == targetProposal.ActiveTicketId);
                    if (ticketIdx >= 0)
                    {
                        var ticket = _tickets[ticketIdx];
                        var participants = ticket.ParticipantBotIds.Append(createdBot.Id).Distinct().ToList();
                        _tickets[ticketIdx] = ticket with { ParticipantBotIds = participants };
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

                for (var i = 0; i < _tickets.Count; i++)
                {
                    if (_tickets[i].ParticipantBotIds.Contains(removedBot.Id))
                    {
                        var filtered = _tickets[i].ParticipantBotIds
                            .Where(id => !string.Equals(id, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        _tickets[i] = _tickets[i] with { ParticipantBotIds = filtered };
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
        string? activeTicketId,
        CancellationToken cancellationToken = default)
    {
        return RegisterLocalProjectAsync(folderPath, activeTicketId, groupId: null, cancellationToken);
    }

    public async Task<ProjectModel> RegisterLocalProjectAsync(
        string folderPath,
        string? activeTicketId,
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

            if (!string.IsNullOrWhiteSpace(activeTicketId))
            {
                var ticketIndex = _tickets.FindIndex(t => t.Id == activeTicketId);
                if (ticketIndex >= 0)
                {
                    var ticket = _tickets[ticketIndex];
                    if (!ticket.RelatedProjectIds.Contains(registered.Id))
                    {
                        var updatedProjects = ticket.RelatedProjectIds.Append(registered.Id).ToList();
                        _tickets[ticketIndex] = ticket with { RelatedProjectIds = updatedProjects };
                    }

                    var defaultBotId = ticket.ParticipantBotIds.FirstOrDefault() ?? _bots.First().Id;
                    var wtSource = discoveredWorktrees.Count > 0
                        ? discoveredWorktrees
                        : [new DiscoveredWorktree(normalized, branch)];

                    foreach (var wt in wtSource)
                    {
                        var alreadyExists = _worktrees.Any(
                            existingWt => existingWt.TicketId == activeTicketId &&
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
                            activeTicketId,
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

            var targetTicketId = !string.IsNullOrWhiteSpace(request.TicketId) &&
                                 _tickets.Any(t => string.Equals(t.Id, request.TicketId, StringComparison.OrdinalIgnoreCase))
                ? request.TicketId.Trim()
                : _tickets.FirstOrDefault()?.Id ?? SampleWorkspaceSeed.Ticket1Id;

            var ticketIndex = _tickets.FindIndex(t => string.Equals(t.Id, targetTicketId, StringComparison.OrdinalIgnoreCase));
            var defaultBotId = !string.IsNullOrWhiteSpace(request.AssignedBotId) &&
                               _bots.Any(b => string.Equals(b.Id, request.AssignedBotId, StringComparison.OrdinalIgnoreCase))
                ? request.AssignedBotId.Trim()
                : (ticketIndex >= 0 ? _tickets[ticketIndex].ParticipantBotIds.FirstOrDefault() : null)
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
                targetTicketId,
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

            if (ticketIndex >= 0)
            {
                var ticket = _tickets[ticketIndex];
                var relatedProjects = ticket.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                    ? ticket.RelatedProjectIds
                    : ticket.RelatedProjectIds.Append(project.Id).ToList();
                var participants = !string.IsNullOrWhiteSpace(defaultBotId) &&
                                   !ticket.ParticipantBotIds.Contains(defaultBotId, StringComparer.OrdinalIgnoreCase)
                    ? ticket.ParticipantBotIds.Append(defaultBotId).ToList()
                    : ticket.ParticipantBotIds;

                _tickets[ticketIndex] = ticket with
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

    public bool ApproveTicket(string ticketId)
    {
        var changed = false;

        lock (_sync)
        {
            var ticketIndex = _tickets.FindIndex(t => t.Id == ticketId);
            if (ticketIndex < 0)
            {
                return false;
            }

            var ticket = _tickets[ticketIndex];
            if (!ticket.IsApprovalPending)
            {
                return false;
            }

            _tickets[ticketIndex] = ticket with
            {
                IsApprovalPending = false,
                PendingApprovalNote = null,
                Status = WorkStatus.InProgress
            };

            for (var i = 0; i < _worktrees.Count; i++)
            {
                if (_worktrees[i].TicketId == ticketId && _worktrees[i].Status == WorkStatus.PendingApproval)
                {
                    _worktrees[i] = _worktrees[i] with { Status = WorkStatus.InProgress };
                }
            }

            for (var i = 0; i < _subtasks.Count; i++)
            {
                if (_subtasks[i].TicketId == ticketId && _subtasks[i].Status == WorkStatus.PendingApproval)
                {
                    _subtasks[i] = _subtasks[i] with { Status = WorkStatus.Completed };
                }
            }

            for (var i = 0; i < _bots.Count; i++)
            {
                if (ticket.ParticipantBotIds.Contains(_bots[i].Id) && _bots[i].Status == BotStatus.WaitingApproval)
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

    public A2AEvent RecordA2AEvent(string ticketId, string fromBotId, string toBotId, string message)
    {
        var evt = new A2AEvent(
            $"a2a-{Guid.NewGuid().ToString("N")[..8]}",
            ticketId,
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
