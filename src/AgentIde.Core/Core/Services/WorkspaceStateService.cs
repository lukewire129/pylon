using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IWorkspaceStateService
{
    event EventHandler? StateChanged;
    event EventHandler<BotProposalModel>? BotProposalSubmitted;

    AppUiState? InitialUiState { get; }
    bool HasLoadedPersistedState { get; }

    IReadOnlyList<BotModel> GetAllBots();
    BotModel GetChiefBot();
    IReadOnlyList<BotModel> GetSpecialistBots();
    bool IsChiefBot(string botId);
    IReadOnlyList<BotModel> GetBotsForScope(string? ticketId);
    IReadOnlyList<ProjectGroupModel> GetProjectGroups();
    IReadOnlyList<ProjectModel> GetAllProjects();
    IReadOnlyList<SidebarProjectGroup> GetSidebarProjects(string? ticketId);
    IReadOnlyList<SidebarProjectCategory> GetSidebarProjectHierarchy(string? ticketId);
    IReadOnlyList<TicketOpenProjectSummary> GetOpenProjectsForTicket(string ticketId);
    bool AttachProjectToTicket(string ticketId, string projectId);
    IReadOnlyList<WorktreeModel> GetAllWorktrees();
    IReadOnlyList<WorktreeModel> GetWorktreesForTicket(string ticketId);
    IReadOnlyList<TicketModel> GetTickets();
    IReadOnlyList<A2AEvent> GetA2AEvents(string? ticketId = null);
    IReadOnlyList<WorkflowRuleModel> GetWorkflowRules();
    WorkflowRuleModel? GetWorkflowRule(string ruleId);
    WorkflowRuleModel AddWorkflowRule(WorkflowRuleCreateRequest request);
    WorkflowRuleModel? UpdateWorkflowRule(string ruleId, WorkflowRuleUpdateRequest request);
    bool DeleteWorkflowRule(string ruleId);
    bool MoveWorkflowRule(string ruleId, int delta);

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
    WorktreeModel? AddBotToWorktree(string worktreeId, string botId);
    WorktreeModel? RemoveBotFromWorktree(string worktreeId, string botId);
    WorktreeModel? SetWorktreeParticipants(string worktreeId, IReadOnlyList<string> botIds);
    IReadOnlyList<WorktreeModel> GetWorktreesForBot(string botId);
    IReadOnlyList<TicketModel> GetTicketsForBot(string botId);
    Task<(WorktreeModel? Worktree, GitOperationResult GitResult)> CreateGitWorktreeAsync(
        string projectId,
        string name,
        string branchName,
        bool createNewBranch,
        string? baseBranch,
        string? targetPath,
        string? purpose,
        string? ticketId,
        CancellationToken cancellationToken = default);
    Task<GitOperationResult> CreateGitBranchAsync(
        string projectId,
        string branchName,
        string? baseBranch,
        bool checkoutAfterCreate,
        CancellationToken cancellationToken = default);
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
    private readonly bool _enableDiskHarnessSync;
    private readonly List<BotModel> _bots;
    private readonly List<ProjectGroupModel> _projectGroups;
    private readonly List<ProjectModel> _projects;
    private readonly List<WorktreeModel> _worktrees;
    private readonly List<SubtaskModel> _subtasks;
    private readonly List<TicketModel> _tickets;
    private readonly List<A2AEvent> _a2aEvents;
    private readonly List<BotProposalModel> _botProposals;
    private readonly List<WorkflowRuleModel> _workflowRules;
    private AppUiState _lastUiState;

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
        _enableDiskHarnessSync = botHarnessService is not null || appStateStore is not null;
        _botHarnessService = botHarnessService ?? new BotHarnessService();
        _appStateStore = appStateStore;

        var loaded = seedData is null ? _appStateStore?.Load() : null;
        if (loaded is not null)
        {
            HasLoadedPersistedState = true;
            InitialUiState = loaded.Ui;
            _lastUiState = loaded.Ui;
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
            _workflowRules = loaded.WorkflowRules is not null
                ? loaded.WorkflowRules.ToList()
                : [];
            var migrated = loaded.SchemaVersion < AppPersistedState.CurrentSchemaVersion;
            var chiefInserted = EnsureChiefBotLocked();
            NormalizeAllWorktreesLocked();
            NormalizeWorkflowRulesLocked();

            if (_enableDiskHarnessSync)
            {
                InitializeChiefHarnessAndWorkflowDoc();
            }

            if ((migrated || chiefInserted) && _appStateStore is not null)
            {
                PersistState(_lastUiState);
            }

            return;
        }

        if (seedData is not null)
        {
            _bots = seedData.Bots;
            _projectGroups = seedData.ProjectGroups is { Count: > 0 }
                ? seedData.ProjectGroups
                : CreateDefaultProjectGroups();
            _projects = seedData.Projects;
            _worktrees = seedData.Worktrees;
            _subtasks = seedData.Subtasks;
            _tickets = seedData.Tickets;
            _a2aEvents = seedData.A2AEvents;
            _botProposals = [];
            _workflowRules = seedData.WorkflowRules is not null
                ? seedData.WorkflowRules.ToList()
                : SampleWorkspaceSeed.CreateDefaultWorkflowRules();
        }
        else
        {
            _bots = [SampleWorkspaceSeed.CreateDefaultChiefBot(_botHarnessService.GetDefaultHarnessPath("chief"))];
            _projectGroups = CreateDefaultProjectGroups();
            _projects = [];
            _worktrees = [];
            _subtasks = [];
            _tickets = [];
            _a2aEvents = [];
            _botProposals = [];
            _workflowRules = [];
        }
        EnsureChiefBotLocked();
        NormalizeAllWorktreesLocked();
        NormalizeWorkflowRulesLocked();

        if (_enableDiskHarnessSync)
        {
            InitializeChiefHarnessAndWorkflowDoc();
        }

        var initialUi = new AppUiState(
            AppThemeMode.Dark,
            LastSelectedTicketId: null,
            IsAllScope: true,
            OpenTabs: [],
            ActiveTabKey: null);
        _lastUiState = initialUi;

        if (_appStateStore is not null)
        {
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

    public BotModel GetChiefBot()
    {
        lock (_sync)
        {
            var chief = _bots.FirstOrDefault(b => b.IsChief);
            if (chief is not null)
            {
                return chief;
            }

            EnsureChiefBotLocked();
            return _bots[0];
        }
    }

    public IReadOnlyList<BotModel> GetSpecialistBots()
    {
        lock (_sync)
        {
            return _bots.Where(b => !b.IsChief).ToList();
        }
    }

    public bool IsChiefBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        lock (_sync)
        {
            return _bots.Any(b => b.IsChief && string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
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
        foreach (var wt in _worktrees)
        {
            if (string.Equals(wt.TicketId, ticketId, StringComparison.OrdinalIgnoreCase))
            {
                relatedIds.Add(wt.ProjectId);
            }
        }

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

    public IReadOnlyList<TicketOpenProjectSummary> GetOpenProjectsForTicket(string ticketId)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return [];
        }

        lock (_sync)
        {
            var ticket = _tickets.FirstOrDefault(t => string.Equals(t.Id, ticketId, StringComparison.OrdinalIgnoreCase));
            if (ticket is null)
            {
                return [];
            }

            return BuildOpenProjectsForTicketLocked(ticket);
        }
    }

    public bool AttachProjectToTicket(string ticketId, string projectId)
    {
        if (string.IsNullOrWhiteSpace(ticketId) || string.IsNullOrWhiteSpace(projectId))
        {
            return false;
        }

        var changed = false;
        lock (_sync)
        {
            var ticketIndex = _tickets.FindIndex(t => string.Equals(t.Id, ticketId, StringComparison.OrdinalIgnoreCase));
            var project = _projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase));
            if (ticketIndex < 0 || project is null)
            {
                return false;
            }

            var ticket = _tickets[ticketIndex];
            if (!ticket.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase))
            {
                var updated = ticket.RelatedProjectIds.Append(project.Id).ToList();
                _tickets[ticketIndex] = ticket with { RelatedProjectIds = updated };
                changed = true;
            }
        }

        if (changed)
        {
            PersistIfStoreConfigured();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    private List<TicketOpenProjectSummary> BuildOpenProjectsForTicketLocked(TicketModel ticket)
    {
        var sidebarGroups = BuildSidebarProjectItemsLocked(ticket.Id);
        var summaries = new List<TicketOpenProjectSummary>(sidebarGroups.Count);

        foreach (var group in sidebarGroups)
        {
            var status = ComputeAggregateProjectStatus(group.Worktrees, ticket.Status);
            summaries.Add(new TicketOpenProjectSummary(
                group.Project.Id,
                group.Project.Name,
                group.Project.RootPath,
                group.Project.DefaultBranch,
                group.Worktrees.Count,
                status,
                group.Project.IsRealPath));
        }

        return summaries;
    }

    private static WorkStatus ComputeAggregateProjectStatus(
        IReadOnlyList<WorktreeModel> worktrees,
        WorkStatus fallbackStatus)
    {
        if (worktrees.Count == 0)
        {
            return fallbackStatus;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.PendingApproval))
        {
            return WorkStatus.PendingApproval;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.InProgress))
        {
            return WorkStatus.InProgress;
        }

        if (worktrees.Any(w => w.Status == WorkStatus.Planned))
        {
            return WorkStatus.Planned;
        }

        return WorkStatus.Completed;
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

            var botNameLookup = _bots.ToDictionary(b => b.Id, b => b.Name, StringComparer.OrdinalIgnoreCase);
            var ticketBotIdSet = ticketBots
                .Select(b => b.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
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
                    .Where(w => w.EffectiveParticipantBotIds.Contains(bot.Id, StringComparer.OrdinalIgnoreCase))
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
                var participantIds = wt.EffectiveParticipantBotIds
                    .Where(id => botNameLookup.ContainsKey(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var participantNames = participantIds
                    .Select(id => botNameLookup[id])
                    .ToList();
                var primaryBotId = participantIds.Count > 0 ? participantIds[0] : null;
                var primaryBotName = participantNames.Count > 0 ? participantNames[0] : null;

                rawNodes.Add(new GraphNode(
                    wtNodeId,
                    wt.Name,
                    wt.BranchName,
                    GraphNodeKind.Worktree,
                    wt.Status,
                    wt.DurationMinutes,
                    0,
                    primaryBotId,
                    primaryBotName,
                    wt.Id,
                    wt.ProjectId,
                    wt.Path,
                    wt.TaskSummary,
                    null,
                    wt.EffectivePurpose,
                    participantIds,
                    participantNames));

                edges.Add(new GraphEdge(
                    $"edge:{projNodeId}->{wtNodeId}",
                    projNodeId,
                    wtNodeId,
                    GraphEdgeKind.Contains,
                    wt.Status,
                    null,
                    wt.Status is WorkStatus.InProgress or WorkStatus.PendingApproval));

                foreach (var participantBotId in participantIds)
                {
                    if (!ticketBotIdSet.Contains(participantBotId))
                    {
                        continue;
                    }

                    var botNodeId = $"bot:{participantBotId}";
                    botNameLookup.TryGetValue(participantBotId, out var participantBotName);
                    edges.Add(new GraphEdge(
                        $"edge:{botNodeId}->{wtNodeId}",
                        botNodeId,
                        wtNodeId,
                        GraphEdgeKind.AssignedTo,
                        wt.Status,
                        participantBotName,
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

            var openProjects = BuildOpenProjectsForTicketLocked(ticket);

            return new TicketGraphSnapshot(
                ticket.Id,
                ticket.Title,
                ticket.Summary,
                ticket.Status,
                ticket.IsApprovalPending,
                ticket.PendingApprovalNote,
                finalNodes,
                edges,
                ticketEvents.Count(e => e.IsActive),
                openProjects);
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
                    : Path.GetFullPath(update.HarnessPath.Trim()),
                IsChief = current.IsChief
            };

            _bots[idx] = updated;
        }

        BotHarnessService.SyncBotMetadataIfExists(updated);
        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();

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
                uiState,
                _workflowRules.OrderBy(r => r.Order).ToList());
        }
    }

    public void PersistState(AppUiState uiState)
    {
        lock (_sync)
        {
            _lastUiState = uiState;
        }

        if (_appStateStore is null)
        {
            return;
        }

        var snapshot = CreatePersistedSnapshot(uiState);
        _appStateStore.Save(snapshot);
    }

    private void PersistIfStoreConfigured()
    {
        if (_appStateStore is null)
        {
            return;
        }

        AppUiState uiSnapshot;
        lock (_sync)
        {
            uiSnapshot = _lastUiState;
        }

        PersistState(uiSnapshot);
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
            if (target is null || target.IsChief)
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
                if (_bots[botIdx].IsChief)
                {
                    return new BotProposalDecisionResult(
                        false,
                        "메인 비서(Chief)는 기본 진입 슬롯이므로 삭제할 수 없습니다.",
                        targetProposal);
                }

                removedBot = _bots[botIdx];
                _bots.RemoveAt(botIdx);

                for (var i = 0; i < _tickets.Count; i++)
                {
                    if (_tickets[i].ParticipantBotIds.Contains(removedBot.Id, StringComparer.OrdinalIgnoreCase))
                    {
                        var filtered = _tickets[i].ParticipantBotIds
                            .Where(id => !string.Equals(id, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        _tickets[i] = _tickets[i] with { ParticipantBotIds = filtered };
                    }
                }

                for (var i = 0; i < _worktrees.Count; i++)
                {
                    var wt = _worktrees[i];
                    var currentParticipants = wt.EffectiveParticipantBotIds;
                    var hasRemovedInParticipants = currentParticipants.Contains(removedBot.Id, StringComparer.OrdinalIgnoreCase);
                    var hasRemovedInAssigned = string.Equals(wt.AssignedBotId, removedBot.Id, StringComparison.OrdinalIgnoreCase);
                    if (hasRemovedInParticipants || hasRemovedInAssigned)
                    {
                        var filteredParticipants = currentParticipants
                            .Where(id => !string.Equals(id, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        _worktrees[i] = wt with
                        {
                            ParticipantBotIds = filteredParticipants,
                            AssignedBotId = filteredParticipants.FirstOrDefault() ?? string.Empty
                        };
                    }
                }

                for (var i = 0; i < _subtasks.Count; i++)
                {
                    if (string.Equals(_subtasks[i].AssignedBotId, removedBot.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _subtasks[i] = _subtasks[i] with { AssignedBotId = string.Empty };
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

        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();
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
                            string.Empty,
                            $"로컬 워크트리 ({wt.Branch})",
                            WorkStatus.InProgress,
                            10,
                            0,
                            Directory.Exists(wt.Path),
                            Purpose: string.Empty,
                            ParticipantBotIds: Array.Empty<string>()));
                    }
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return registered;
    }

    public WorktreeModel AddWorktree(WorktreeCreateRequest request)
    {
        return AddWorktreeCore(request, isRealPathOverride: null);
    }

    private WorktreeModel AddWorktreeCore(WorktreeCreateRequest request, bool? isRealPathOverride)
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
                : _tickets.FirstOrDefault()?.Id ?? string.Empty;

            IReadOnlyList<string> participantBotIds;
            if (request.ParticipantBotIds is not null)
            {
                participantBotIds = NormalizeBotIdsLocked(request.ParticipantBotIds);
            }
            else if (!string.IsNullOrWhiteSpace(request.AssignedBotId))
            {
                participantBotIds = NormalizeBotIdsLocked([request.AssignedBotId]);
            }
            else
            {
                participantBotIds = Array.Empty<string>();
            }

            var assignedBotId = participantBotIds.Count > 0 ? participantBotIds[0] : string.Empty;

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
                assignedBotId,
                taskSummary,
                WorkStatus.InProgress,
                DurationMinutes: 1,
                ChangedFilesCount: 0,
                IsRealPath: isRealPathOverride ?? Directory.Exists(effectivePath),
                Purpose: trimmedPurpose,
                ParticipantBotIds: participantBotIds);

            _worktrees.Add(created);

            var ticketIndex = _tickets.FindIndex(t => string.Equals(t.Id, targetTicketId, StringComparison.OrdinalIgnoreCase));
            if (ticketIndex >= 0)
            {
                var ticket = _tickets[ticketIndex];
                var relatedProjects = ticket.RelatedProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                    ? ticket.RelatedProjectIds
                    : ticket.RelatedProjectIds.Append(project.Id).ToList();

                _tickets[ticketIndex] = ticket with { RelatedProjectIds = relatedProjects };
                EnsureTicketIncludesBotsLocked(targetTicketId, participantBotIds);
            }
        }

        PersistIfStoreConfigured();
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

            IReadOnlyList<string> nextParticipants;
            if (request.ParticipantBotIds is not null)
            {
                nextParticipants = NormalizeBotIdsLocked(request.ParticipantBotIds);
            }
            else if (request.AssignedBotId is not null)
            {
                nextParticipants = string.IsNullOrWhiteSpace(request.AssignedBotId)
                    ? Array.Empty<string>()
                    : NormalizeBotIdsLocked([request.AssignedBotId]);
            }
            else
            {
                nextParticipants = NormalizeBotIdsLocked(current.EffectiveParticipantBotIds);
            }

            var nextAssignedBotId = nextParticipants.Count > 0 ? nextParticipants[0] : string.Empty;

            updated = current with
            {
                Purpose = nextPurpose,
                TaskSummary = request.TaskSummary is null ? current.TaskSummary : request.TaskSummary.Trim(),
                Status = request.Status ?? current.Status,
                AssignedBotId = nextAssignedBotId,
                ParticipantBotIds = nextParticipants
            };

            _worktrees[idx] = updated;
            EnsureTicketIncludesBotsLocked(current.TicketId, nextParticipants);
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public WorktreeModel? AddBotToWorktree(string worktreeId, string botId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) || string.IsNullOrWhiteSpace(botId))
        {
            return null;
        }

        WorktreeModel updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var bot = _bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (bot is null)
            {
                return null;
            }

            var current = _worktrees[idx];
            var currentParticipants = NormalizeBotIdsLocked(current.EffectiveParticipantBotIds).ToList();
            if (!currentParticipants.Contains(bot.Id, StringComparer.OrdinalIgnoreCase))
            {
                currentParticipants.Add(bot.Id);
            }

            updated = current with
            {
                ParticipantBotIds = currentParticipants,
                AssignedBotId = currentParticipants.FirstOrDefault() ?? string.Empty
            };

            _worktrees[idx] = updated;
            EnsureTicketIncludesBotsLocked(current.TicketId, [bot.Id]);
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public WorktreeModel? RemoveBotFromWorktree(string worktreeId, string botId)
    {
        if (string.IsNullOrWhiteSpace(worktreeId) || string.IsNullOrWhiteSpace(botId))
        {
            return null;
        }

        WorktreeModel updated;
        lock (_sync)
        {
            var idx = _worktrees.FindIndex(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _worktrees[idx];
            var currentParticipants = NormalizeBotIdsLocked(current.EffectiveParticipantBotIds);
            var filteredParticipants = currentParticipants
                .Where(id => !string.Equals(id, botId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var isKnownBot = _bots.Any(b => string.Equals(b.Id, botId, StringComparison.OrdinalIgnoreCase));
            if (filteredParticipants.Count == currentParticipants.Count && !isKnownBot)
            {
                return null;
            }

            updated = current with
            {
                ParticipantBotIds = filteredParticipants,
                AssignedBotId = filteredParticipants.FirstOrDefault() ?? string.Empty
            };

            _worktrees[idx] = updated;
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public WorktreeModel? SetWorktreeParticipants(string worktreeId, IReadOnlyList<string> botIds)
    {
        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            return null;
        }

        return UpdateWorktree(worktreeId, new WorktreeUpdateRequest(ParticipantBotIds: botIds ?? Array.Empty<string>()));
    }

    public IReadOnlyList<WorktreeModel> GetWorktreesForBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return [];
        }

        lock (_sync)
        {
            return _worktrees
                .Where(w => w.EffectiveParticipantBotIds.Contains(botId, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public IReadOnlyList<TicketModel> GetTicketsForBot(string botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return [];
        }

        lock (_sync)
        {
            return _tickets
                .Where(t => t.ParticipantBotIds.Contains(botId, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public async Task<(WorktreeModel? Worktree, GitOperationResult GitResult)> CreateGitWorktreeAsync(
        string projectId,
        string name,
        string branchName,
        bool createNewBranch,
        string? baseBranch,
        string? targetPath,
        string? purpose,
        string? ticketId,
        CancellationToken cancellationToken = default)
    {
        var project = GetProject(projectId);
        if (project is null)
        {
            return (null, new GitOperationResult(false, $"프로젝트를 찾을 수 없습니다: {projectId}"));
        }

        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return (null, new GitOperationResult(false, "워크트리 이름을 입력해 주세요."));
        }

        var trimmedBranch = branchName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            return (null, new GitOperationResult(false, "브랜치 이름을 입력해 주세요."));
        }

        var resolvedTargetPath = ResolveNewWorktreeTargetPath(project.RootPath, trimmedName, targetPath);
        var gitResult = await _gitService.AddWorktreeAsync(
            project.RootPath,
            resolvedTargetPath,
            trimmedBranch,
            createNewBranch,
            baseBranch,
            cancellationToken);

        if (!gitResult.Succeeded)
        {
            return (null, gitResult);
        }

        var created = AddWorktreeCore(
            new WorktreeCreateRequest(
                project.Id,
                trimmedName,
                gitResult.BranchName ?? trimmedBranch,
                Purpose: purpose,
                TicketId: ticketId,
                AssignedBotId: null,
                Path: gitResult.CreatedPath ?? resolvedTargetPath,
                TaskSummary: null,
                ParticipantBotIds: Array.Empty<string>()),
            isRealPathOverride: true);

        return (created, gitResult);
    }

    public async Task<GitOperationResult> CreateGitBranchAsync(
        string projectId,
        string branchName,
        string? baseBranch,
        bool checkoutAfterCreate,
        CancellationToken cancellationToken = default)
    {
        var project = GetProject(projectId);
        if (project is null)
        {
            return new GitOperationResult(false, $"프로젝트를 찾을 수 없습니다: {projectId}");
        }

        var gitResult = await _gitService.CreateBranchAsync(
            project.RootPath,
            branchName,
            baseBranch,
            checkoutAfterCreate,
            cancellationToken);

        if (!gitResult.Succeeded)
        {
            return gitResult;
        }

        if (checkoutAfterCreate)
        {
            var nextBranch = gitResult.BranchName ?? branchName.Trim();
            var updatedAny = false;
            lock (_sync)
            {
                for (var i = 0; i < _worktrees.Count; i++)
                {
                    var wt = _worktrees[i];
                    if (string.Equals(wt.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) &&
                        PathsEqual(wt.Path, project.RootPath))
                    {
                        _worktrees[i] = wt with { BranchName = nextBranch };
                        updatedAny = true;
                    }
                }
            }

            if (updatedAny)
            {
                PersistIfStoreConfigured();
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        return gitResult;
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

    public IReadOnlyList<WorkflowRuleModel> GetWorkflowRules()
    {
        lock (_sync)
        {
            return _workflowRules.OrderBy(r => r.Order).ToList();
        }
    }

    public WorkflowRuleModel? GetWorkflowRule(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return null;
        }

        lock (_sync)
        {
            return _workflowRules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public WorkflowRuleModel AddWorkflowRule(WorkflowRuleCreateRequest request)
    {
        var condition = request.Condition?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(condition))
        {
            throw new ArgumentException("상황/조건(When)을 입력해 주세요.", nameof(request));
        }

        WorkflowRuleModel created;
        lock (_sync)
        {
            var steps = ResolveWorkflowStepsLocked(request.Steps, request.TargetBotIds);
            if (steps.Count == 0)
            {
                throw new ArgumentException("최소 1개 이상의 대상 봇 단계를 지정해 주세요.", nameof(request));
            }

            created = new WorkflowRuleModel(
                $"wf-{Guid.NewGuid().ToString("N")[..8]}",
                condition,
                steps,
                request.Guidance?.Trim() ?? string.Empty,
                request.IsEnabled,
                Order: _workflowRules.Count);

            _workflowRules.Add(created);
            NormalizeWorkflowRulesLocked();
            created = _workflowRules.First(r => r.Id == created.Id);
        }

        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return created;
    }

    public WorkflowRuleModel? UpdateWorkflowRule(string ruleId, WorkflowRuleUpdateRequest request)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return null;
        }

        WorkflowRuleModel updated;
        lock (_sync)
        {
            var idx = _workflowRules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var current = _workflowRules[idx];
            var nextCondition = request.Condition is null ? current.Condition : request.Condition.Trim();
            if (string.IsNullOrWhiteSpace(nextCondition))
            {
                throw new ArgumentException("상황/조건(When)을 입력해 주세요.", nameof(request));
            }

            IReadOnlyList<WorkflowStepModel> nextSteps;
            if (request.Steps is not null || request.TargetBotIds is not null)
            {
                nextSteps = ResolveWorkflowStepsLocked(request.Steps, request.TargetBotIds);
                if (nextSteps.Count == 0)
                {
                    throw new ArgumentException("최소 1개 이상의 대상 봇 단계를 지정해 주세요.", nameof(request));
                }
            }
            else
            {
                nextSteps = current.Steps;
            }

            updated = current with
            {
                Condition = nextCondition,
                Steps = nextSteps,
                Guidance = request.Guidance is null ? current.Guidance : request.Guidance.Trim(),
                IsEnabled = request.IsEnabled ?? current.IsEnabled,
                Order = request.Order ?? current.Order
            };

            _workflowRules[idx] = updated;
            if (request.Order.HasValue)
            {
                var clampedIndex = Math.Clamp(request.Order.Value, 0, _workflowRules.Count - 1);
                _workflowRules.RemoveAt(idx);
                _workflowRules.Insert(clampedIndex, updated);
            }

            NormalizeWorkflowRulesLocked();
            updated = _workflowRules.First(r => string.Equals(r.Id, current.Id, StringComparison.OrdinalIgnoreCase));
        }

        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public bool DeleteWorkflowRule(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return false;
        }

        lock (_sync)
        {
            var idx = _workflowRules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            _workflowRules.RemoveAt(idx);
            NormalizeWorkflowRulesLocked();
        }

        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool MoveWorkflowRule(string ruleId, int delta)
    {
        if (string.IsNullOrWhiteSpace(ruleId) || delta == 0)
        {
            return false;
        }

        lock (_sync)
        {
            var ordered = _workflowRules.OrderBy(r => r.Order).ToList();
            var idx = ordered.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            var targetIdx = Math.Clamp(idx + delta, 0, ordered.Count - 1);
            if (targetIdx == idx)
            {
                return false;
            }

            var moving = ordered[idx];
            ordered.RemoveAt(idx);
            ordered.Insert(targetIdx, moving);

            _workflowRules.Clear();
            _workflowRules.AddRange(ordered);
            NormalizeWorkflowRulesLocked();
        }

        if (_enableDiskHarnessSync)
        {
            SyncWorkflowDocumentSafe();
        }

        PersistIfStoreConfigured();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private bool EnsureChiefBotLocked()
    {
        var chiefIdx = _bots.FindIndex(b => b.IsChief);
        if (chiefIdx < 0)
        {
            chiefIdx = _bots.FindIndex(b => string.Equals(b.Id, DefaultBotIds.Chief, StringComparison.OrdinalIgnoreCase));
        }

        var inserted = false;
        BotModel chief;
        if (chiefIdx >= 0)
        {
            var existing = _bots[chiefIdx];
            var harnessPath = string.IsNullOrWhiteSpace(existing.HarnessPath)
                ? _botHarnessService.GetDefaultHarnessPath("chief")
                : existing.HarnessPath;
            chief = existing with
            {
                IsChief = true,
                HarnessPath = harnessPath
            };
            _bots.RemoveAt(chiefIdx);
        }
        else
        {
            chief = SampleWorkspaceSeed.CreateDefaultChiefBot(_botHarnessService.GetDefaultHarnessPath("chief"));
            inserted = true;
        }

        // Enforce single Chief invariant and pin Chief at index 0.
        for (var i = 0; i < _bots.Count; i++)
        {
            if (_bots[i].IsChief)
            {
                _bots[i] = _bots[i] with { IsChief = false };
            }
        }

        var defaultUserChiefPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agentide",
            "bots",
            "chief");
        var configuredChiefPath = _botHarnessService.GetDefaultHarnessPath("chief");
        if (_enableDiskHarnessSync &&
            !PathsEqual(defaultUserChiefPath, configuredChiefPath) &&
            PathsEqual(chief.HarnessPath, defaultUserChiefPath))
        {
            chief = chief with { HarnessPath = configuredChiefPath };
        }

        _bots.Insert(0, chief);
        return inserted;
    }

    private void InitializeChiefHarnessAndWorkflowDoc()
    {
        try
        {
            BotModel chief;
            List<WorkflowRuleModel> rulesSnapshot;
            List<BotModel> botsSnapshot;
            lock (_sync)
            {
                chief = _bots.First(b => b.IsChief);
                rulesSnapshot = _workflowRules.OrderBy(r => r.Order).ToList();
                botsSnapshot = _bots.ToList();
            }

            _botHarnessService.ScaffoldHarness(chief);
            _botHarnessService.SyncWorkflowDocument(chief, rulesSnapshot, botsSnapshot);
        }
        catch
        {
            // Keep initialization resilient if harness path is temporarily inaccessible.
        }
    }

    private void SyncWorkflowDocumentSafe()
    {
        try
        {
            BotModel? chief;
            List<WorkflowRuleModel> rulesSnapshot;
            List<BotModel> botsSnapshot;
            lock (_sync)
            {
                chief = _bots.FirstOrDefault(b => b.IsChief);
                rulesSnapshot = _workflowRules.OrderBy(r => r.Order).ToList();
                botsSnapshot = _bots.ToList();
            }

            if (chief is null)
            {
                return;
            }

            _botHarnessService.SyncWorkflowDocument(chief, rulesSnapshot, botsSnapshot);
        }
        catch
        {
            // Keep state mutations resilient even if WORKFLOW.md is locked externally.
        }
    }

    private IReadOnlyList<WorkflowStepModel> ResolveWorkflowStepsLocked(
        IReadOnlyList<WorkflowStepModel>? rawSteps,
        IReadOnlyList<string>? fallbackBotIds)
    {
        var steps = new List<WorkflowStepModel>();
        if (rawSteps is { Count: > 0 })
        {
            foreach (var raw in rawSteps)
            {
                if (string.IsNullOrWhiteSpace(raw.BotId))
                {
                    continue;
                }

                var trimmedId = raw.BotId.Trim();
                var matched = _bots.FirstOrDefault(b => string.Equals(b.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
                var canonicalId = matched?.Id ?? trimmedId;
                steps.Add(new WorkflowStepModel(canonicalId, raw.ActionNote?.Trim() ?? string.Empty));
            }
        }
        else if (fallbackBotIds is { Count: > 0 })
        {
            foreach (var rawId in fallbackBotIds)
            {
                if (string.IsNullOrWhiteSpace(rawId))
                {
                    continue;
                }

                var trimmedId = rawId.Trim();
                var matched = _bots.FirstOrDefault(b => string.Equals(b.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
                var canonicalId = matched?.Id ?? trimmedId;
                steps.Add(new WorkflowStepModel(canonicalId));
            }
        }

        return steps;
    }

    private void NormalizeWorkflowRulesLocked()
    {
        for (var i = 0; i < _workflowRules.Count; i++)
        {
            var rule = _workflowRules[i];
            if (rule.Order != i)
            {
                _workflowRules[i] = rule with { Order = i };
            }
        }
    }

    private void NormalizeAllWorktreesLocked()
    {
        for (var i = 0; i < _worktrees.Count; i++)
        {
            var wt = _worktrees[i];
            var sourceIds = wt.ParticipantBotIds is not null
                ? wt.ParticipantBotIds
                : (!string.IsNullOrWhiteSpace(wt.AssignedBotId) ? [wt.AssignedBotId] : Array.Empty<string>());
            var normalizedIds = NormalizeBotIdsLocked(sourceIds);
            var normalizedAssigned = normalizedIds.Count > 0 ? normalizedIds[0] : string.Empty;

            _worktrees[i] = wt with
            {
                ParticipantBotIds = normalizedIds,
                AssignedBotId = normalizedAssigned
            };
        }
    }

    private IReadOnlyList<string> NormalizeBotIdsLocked(IEnumerable<string>? candidateIds)
    {
        if (candidateIds is null)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawId in candidateIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                continue;
            }

            var trimmed = rawId.Trim();
            var matchedBot = _bots.FirstOrDefault(b => string.Equals(b.Id, trimmed, StringComparison.OrdinalIgnoreCase));
            if (matchedBot is null || !seen.Add(matchedBot.Id))
            {
                continue;
            }

            result.Add(matchedBot.Id);
        }

        return result.Count == 0 ? Array.Empty<string>() : result;
    }

    private void EnsureTicketIncludesBotsLocked(string? ticketId, IReadOnlyList<string> botIds)
    {
        if (string.IsNullOrWhiteSpace(ticketId) || botIds.Count == 0)
        {
            return;
        }

        var ticketIndex = _tickets.FindIndex(t => string.Equals(t.Id, ticketId, StringComparison.OrdinalIgnoreCase));
        if (ticketIndex < 0)
        {
            return;
        }

        var ticket = _tickets[ticketIndex];
        var updatedParticipants = ticket.ParticipantBotIds.ToList();
        var changed = false;

        foreach (var botId in botIds)
        {
            if (!updatedParticipants.Contains(botId, StringComparer.OrdinalIgnoreCase))
            {
                updatedParticipants.Add(botId);
                changed = true;
            }
        }

        if (changed)
        {
            _tickets[ticketIndex] = ticket with { ParticipantBotIds = updatedParticipants };
        }
    }

    private static string ResolveNewWorktreeTargetPath(string projectRootPath, string worktreeName, string? requestedTargetPath)
    {
        if (!string.IsNullOrWhiteSpace(requestedTargetPath))
        {
            return requestedTargetPath.Trim();
        }

        var slug = BuildSafeFolderSegment(worktreeName);
        var fullRoot = Path.GetFullPath(projectRootPath.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parentDir = Path.GetDirectoryName(fullRoot);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            return Path.Combine(parentDir, ".worktrees", slug);
        }

        return Path.Combine(fullRoot, ".wt", slug);
    }

    private static string BuildSafeFolderSegment(string rawName)
    {
        var invalidChars = Path.GetInvalidFileNameChars().ToHashSet();
        var chars = new List<char>(rawName.Length);
        var prevDash = false;

        foreach (var ch in rawName.Trim())
        {
            if (char.IsLetterOrDigit(ch) && !invalidChars.Contains(ch))
            {
                chars.Add(ch);
                prevDash = false;
                continue;
            }

            if ((char.IsWhiteSpace(ch) || ch is '-' or '_' or '.' or '/' or '\\') && !prevDash && chars.Count > 0)
            {
                chars.Add('-');
                prevDash = true;
            }
        }

        var segment = new string(chars.ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(segment) ? $"wt-{Guid.NewGuid().ToString("N")[..6]}" : segment;
    }

    private static bool PathsEqual(string leftPath, string rightPath)
    {
        if (string.IsNullOrWhiteSpace(leftPath) || string.IsNullOrWhiteSpace(rightPath))
        {
            return false;
        }

        try
        {
            var normalizedLeft = Path.GetFullPath(leftPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedRight = Path.GetFullPath(rightPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(leftPath.Trim(), rightPath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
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
