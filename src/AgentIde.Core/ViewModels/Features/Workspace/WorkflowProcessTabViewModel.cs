using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed record WorkflowStepDisplayModel(
    int StepNumber,
    string BotId,
    string BotName,
    string AgentBadge,
    string ActionNote,
    BotStatus BotStatus,
    bool IsKnownBot)
{
    public string BotStatusText => WorkStatusMetadata.ToBotStatusText(BotStatus);
    public bool HasActionNote => !string.IsNullOrWhiteSpace(ActionNote);
    public string StepLabel => $"{StepNumber}단계";
}

public sealed partial class WorkflowStepDraftViewModel : ObservableObject
{
    [ObservableProperty]
    private BotModel? _selectedBot;

    [ObservableProperty]
    private string _actionNote = string.Empty;

    public WorkflowStepDraftViewModel(BotModel? selectedBot, string actionNote = "")
    {
        _selectedBot = selectedBot;
        _actionNote = actionNote;
    }
}

public sealed partial class WorkflowRuleItemViewModel : ObservableObject
{
    public WorkflowRuleModel Rule { get; }
    public string Id => Rule.Id;
    public string Condition => Rule.Condition;
    public string Guidance => Rule.Guidance;
    public bool HasGuidance => !string.IsNullOrWhiteSpace(Rule.Guidance);
    public int Order => Rule.Order;
    public bool IsEnabled => Rule.IsEnabled;
    public string EnabledStatusText => IsEnabled ? "활성" : "비활성";
    public IReadOnlyList<WorkflowStepDisplayModel> Steps { get; }
    public string RouteSummaryText { get; }
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }

    public WorkflowRuleItemViewModel(
        WorkflowRuleModel rule,
        IReadOnlyList<WorkflowStepDisplayModel> steps,
        string chiefName,
        bool canMoveUp,
        bool canMoveDown)
    {
        Rule = rule;
        Steps = steps;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;

        var parts = new List<string> { "나", chiefName };
        foreach (var step in steps)
        {
            parts.Add(step.BotName);
        }

        RouteSummaryText = string.Join(" → ", parts);
    }

    public override string ToString() => Condition;
}

public sealed partial class WorkflowProcessTabViewModel : WorkspaceTabViewModel
{
    public const string DefaultTabKey = "workflow:process";

    private readonly IWorkspaceStateService _workspaceState;
    private readonly Action<string> _onOpenBot;
    private readonly Action _onOpenWorkflowDocument;
    private readonly Action<string>? _onStatusNotice;

    public ObservableCollection<WorkflowRuleItemViewModel> Rules { get; } = [];
    public ObservableCollection<WorkflowRuleItemViewModel> FilteredRules { get; } = [];
    public ObservableCollection<BotModel> AvailableBots { get; } = [];
    public ObservableCollection<WorkflowStepDraftViewModel> DraftSteps { get; } = [];

    [ObservableProperty]
    private BotModel _chiefBot;

    [ObservableProperty]
    private WorkflowRuleItemViewModel? _selectedRule;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private int _activeRuleCount;

    [ObservableProperty]
    private int _totalRuleCount;

    [ObservableProperty]
    private bool _hasNoRules;

    [ObservableProperty]
    private bool _hasNoFilteredRules;

    [ObservableProperty]
    private bool _hasSearchQuery;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorHeaderText))]
    [NotifyPropertyChangedFor(nameof(SaveButtonText))]
    private bool _isEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorHeaderText))]
    [NotifyPropertyChangedFor(nameof(SaveButtonText))]
    private string? _editingRuleId;

    [ObservableProperty]
    private string _draftCondition = string.Empty;

    [ObservableProperty]
    private string _draftGuidance = string.Empty;

    [ObservableProperty]
    private bool _draftIsEnabled = true;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingDelete))]
    [NotifyPropertyChangedFor(nameof(PendingDeleteMessage))]
    private WorkflowRuleItemViewModel? _pendingDeleteRule;

    public string EditorHeaderText => string.IsNullOrWhiteSpace(EditingRuleId)
        ? "새 위임 규칙 추가"
        : "위임 규칙 수정";

    public string SaveButtonText => string.IsNullOrWhiteSpace(EditingRuleId)
        ? "규칙 추가"
        : "변경 저장";

    public bool HasPendingDelete => PendingDeleteRule is not null;

    public string PendingDeleteMessage => PendingDeleteRule is null
        ? string.Empty
        : $"'{PendingDeleteRule.Condition}' 규칙을 삭제할까요? 삭제 시 WORKFLOW.md에도 즉시 반영됩니다.";

    public WorkflowProcessTabViewModel(
        IWorkspaceStateService workspaceState,
        Action<string> onOpenBot,
        Action onOpenWorkflowDocument,
        Action<string>? onStatusNotice = null)
        : base(DefaultTabKey, WorkspaceTabKind.WorkflowProcess, "업무 프로세스", "메인 비서 위임 규칙")
    {
        _workspaceState = workspaceState;
        _onOpenBot = onOpenBot;
        _onOpenWorkflowDocument = onOpenWorkflowDocument;
        _onStatusNotice = onStatusNotice;
        _chiefBot = _workspaceState.GetChiefBot();

        RefreshFromState();
    }

    partial void OnSearchQueryChanged(string value)
    {
        HasSearchQuery = !string.IsNullOrWhiteSpace(value);
        RebuildFilteredRules();
    }

    public void RefreshFromState()
    {
        var previousSelectedId = SelectedRule?.Id;
        ChiefBot = _workspaceState.GetChiefBot();

        var allBots = _workspaceState.GetAllBots();
        var botLookup = allBots.ToDictionary(b => b.Id, b => b, StringComparer.OrdinalIgnoreCase);

        AvailableBots.Clear();
        foreach (var bot in allBots.Where(b => !b.IsChief))
        {
            AvailableBots.Add(bot);
        }

        // Fallback if only Chief exists
        if (AvailableBots.Count == 0)
        {
            AvailableBots.Add(ChiefBot);
        }

        var orderedRules = _workspaceState.GetWorkflowRules();
        Rules.Clear();
        for (var i = 0; i < orderedRules.Count; i++)
        {
            var rule = orderedRules[i];
            var displaySteps = new List<WorkflowStepDisplayModel>(rule.Steps.Count);
            for (var s = 0; s < rule.Steps.Count; s++)
            {
                var step = rule.Steps[s];
                if (botLookup.TryGetValue(step.BotId, out var matched))
                {
                    displaySteps.Add(new WorkflowStepDisplayModel(
                        s + 1,
                        matched.Id,
                        matched.Name,
                        matched.AgentBadge,
                        step.ActionNote,
                        matched.Status,
                        IsKnownBot: true));
                }
                else
                {
                    displaySteps.Add(new WorkflowStepDisplayModel(
                        s + 1,
                        step.BotId,
                        step.BotId,
                        "unknown",
                        step.ActionNote,
                        BotStatus.Offline,
                        IsKnownBot: false));
                }
            }

            Rules.Add(new WorkflowRuleItemViewModel(
                rule,
                displaySteps,
                ChiefBot.Name,
                canMoveUp: i > 0,
                canMoveDown: i < orderedRules.Count - 1));
        }

        TotalRuleCount = Rules.Count;
        ActiveRuleCount = Rules.Count(r => r.IsEnabled);
        HasNoRules = Rules.Count == 0;

        RebuildFilteredRules(previousSelectedId);
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchQuery = string.Empty;
    }

    [RelayCommand]
    private void SelectRule(WorkflowRuleItemViewModel? rule)
    {
        if (rule is not null)
        {
            SelectedRule = rule;
        }
    }

    [RelayCommand]
    private void BeginCreateRule()
    {
        PendingDeleteRule = null;
        EditingRuleId = null;
        DraftCondition = string.Empty;
        DraftGuidance = string.Empty;
        DraftIsEnabled = true;
        ValidationError = null;

        DraftSteps.Clear();
        DraftSteps.Add(new WorkflowStepDraftViewModel(AvailableBots.FirstOrDefault()));
        IsEditing = true;
    }

    [RelayCommand]
    private void BeginEditRule(WorkflowRuleItemViewModel? item)
    {
        var target = item ?? SelectedRule;
        if (target is null)
        {
            return;
        }

        PendingDeleteRule = null;
        SelectedRule = target;
        EditingRuleId = target.Id;
        DraftCondition = target.Condition;
        DraftGuidance = target.Guidance;
        DraftIsEnabled = target.IsEnabled;
        ValidationError = null;

        DraftSteps.Clear();
        foreach (var step in target.Rule.Steps)
        {
            var matched = AvailableBots.FirstOrDefault(b => string.Equals(b.Id, step.BotId, StringComparison.OrdinalIgnoreCase))
                ?? AvailableBots.FirstOrDefault();
            DraftSteps.Add(new WorkflowStepDraftViewModel(matched, step.ActionNote));
        }

        if (DraftSteps.Count == 0)
        {
            DraftSteps.Add(new WorkflowStepDraftViewModel(AvailableBots.FirstOrDefault()));
        }

        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEditRule()
    {
        IsEditing = false;
        EditingRuleId = null;
        ValidationError = null;
    }

    [RelayCommand]
    private void AddDraftStep()
    {
        var usedIds = DraftSteps
            .Where(s => s.SelectedBot is not null)
            .Select(s => s.SelectedBot!.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var nextBot = AvailableBots.FirstOrDefault(b => !usedIds.Contains(b.Id))
            ?? AvailableBots.FirstOrDefault();
        DraftSteps.Add(new WorkflowStepDraftViewModel(nextBot));
    }

    [RelayCommand]
    private void RemoveDraftStep(WorkflowStepDraftViewModel? step)
    {
        if (step is null || DraftSteps.Count <= 1)
        {
            return;
        }

        DraftSteps.Remove(step);
    }

    [RelayCommand]
    private void MoveDraftStepUp(WorkflowStepDraftViewModel? step)
    {
        if (step is null)
        {
            return;
        }

        var idx = DraftSteps.IndexOf(step);
        if (idx > 0)
        {
            DraftSteps.Move(idx, idx - 1);
        }
    }

    [RelayCommand]
    private void MoveDraftStepDown(WorkflowStepDraftViewModel? step)
    {
        if (step is null)
        {
            return;
        }

        var idx = DraftSteps.IndexOf(step);
        if (idx >= 0 && idx < DraftSteps.Count - 1)
        {
            DraftSteps.Move(idx, idx + 1);
        }
    }

    [RelayCommand]
    private void SaveRule()
    {
        var condition = DraftCondition.Trim();
        if (string.IsNullOrWhiteSpace(condition))
        {
            ValidationError = "상황/조건(When)을 입력해 주세요.";
            return;
        }

        var steps = DraftSteps
            .Where(s => s.SelectedBot is not null)
            .Select(s => new WorkflowStepModel(s.SelectedBot!.Id, s.ActionNote.Trim()))
            .ToList();

        if (steps.Count == 0)
        {
            ValidationError = "최소 1개 이상의 대상 봇 단계를 선택해 주세요.";
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(EditingRuleId))
            {
                var created = _workspaceState.AddWorkflowRule(new WorkflowRuleCreateRequest(
                    condition,
                    steps,
                    DraftGuidance.Trim(),
                    DraftIsEnabled));
                IsEditing = false;
                ValidationError = null;
                RefreshFromState();
                SelectedRule = FilteredRules.FirstOrDefault(r => r.Id == created.Id) ?? SelectedRule;
                _onStatusNotice?.Invoke($"위임 규칙 '{created.Condition}'을(를) 추가하고 WORKFLOW.md를 동기화했습니다.");
            }
            else
            {
                var updated = _workspaceState.UpdateWorkflowRule(
                    EditingRuleId,
                    new WorkflowRuleUpdateRequest(
                        Condition: condition,
                        Steps: steps,
                        Guidance: DraftGuidance.Trim(),
                        IsEnabled: DraftIsEnabled));
                IsEditing = false;
                EditingRuleId = null;
                ValidationError = null;
                RefreshFromState();
                if (updated is not null)
                {
                    SelectedRule = FilteredRules.FirstOrDefault(r => r.Id == updated.Id) ?? SelectedRule;
                    _onStatusNotice?.Invoke($"위임 규칙 '{updated.Condition}'을(를) 저장하고 WORKFLOW.md를 동기화했습니다.");
                }
            }
        }
        catch (Exception ex)
        {
            ValidationError = ex.Message;
        }
    }

    [RelayCommand]
    private void ToggleRuleEnabled(WorkflowRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var updated = _workspaceState.UpdateWorkflowRule(
            item.Id,
            new WorkflowRuleUpdateRequest(IsEnabled: !item.IsEnabled));
        if (updated is not null)
        {
            RefreshFromState();
            var label = updated.IsEnabled ? "활성화" : "비활성화";
            _onStatusNotice?.Invoke($"위임 규칙 '{updated.Condition}' {label} 완료");
        }
    }

    [RelayCommand]
    private void MoveRuleUp(WorkflowRuleItemViewModel? item)
    {
        if (item is null || !item.CanMoveUp)
        {
            return;
        }

        if (_workspaceState.MoveWorkflowRule(item.Id, -1))
        {
            RefreshFromState();
            SelectedRule = FilteredRules.FirstOrDefault(r => r.Id == item.Id) ?? SelectedRule;
        }
    }

    [RelayCommand]
    private void MoveRuleDown(WorkflowRuleItemViewModel? item)
    {
        if (item is null || !item.CanMoveDown)
        {
            return;
        }

        if (_workspaceState.MoveWorkflowRule(item.Id, 1))
        {
            RefreshFromState();
            SelectedRule = FilteredRules.FirstOrDefault(r => r.Id == item.Id) ?? SelectedRule;
        }
    }

    [RelayCommand]
    private void RequestDeleteRule(WorkflowRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        PendingDeleteRule = item;
    }

    [RelayCommand]
    private void CancelDeleteRule()
    {
        PendingDeleteRule = null;
    }

    [RelayCommand]
    private void ConfirmDeleteRule()
    {
        if (PendingDeleteRule is null)
        {
            return;
        }

        var target = PendingDeleteRule;
        PendingDeleteRule = null;
        if (_workspaceState.DeleteWorkflowRule(target.Id))
        {
            if (string.Equals(EditingRuleId, target.Id, StringComparison.OrdinalIgnoreCase))
            {
                IsEditing = false;
                EditingRuleId = null;
            }

            RefreshFromState();
            _onStatusNotice?.Invoke($"위임 규칙 '{target.Condition}'을(를) 삭제하고 WORKFLOW.md를 동기화했습니다.");
        }
    }

    [RelayCommand]
    private void OpenBot(string? botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return;
        }

        _onOpenBot(botId);
    }

    [RelayCommand]
    private void OpenWorkflowMarkdown()
    {
        _onOpenWorkflowDocument();
    }

    private void RebuildFilteredRules(string? preferredSelectedId = null)
    {
        var selectedId = preferredSelectedId ?? SelectedRule?.Id;
        var query = SearchQuery.Trim();

        FilteredRules.Clear();
        foreach (var item in Rules)
        {
            if (string.IsNullOrWhiteSpace(query) || MatchesQuery(item, query))
            {
                FilteredRules.Add(item);
            }
        }

        HasNoFilteredRules = !HasNoRules && FilteredRules.Count == 0;

        SelectedRule = !string.IsNullOrWhiteSpace(selectedId)
            ? FilteredRules.FirstOrDefault(r => string.Equals(r.Id, selectedId, StringComparison.OrdinalIgnoreCase))
              ?? FilteredRules.FirstOrDefault()
            : FilteredRules.FirstOrDefault();
    }

    private static bool MatchesQuery(WorkflowRuleItemViewModel item, string query)
    {
        if (item.Condition.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Guidance.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.RouteSummaryText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return item.Steps.Any(s =>
            s.BotName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            s.ActionNote.Contains(query, StringComparison.OrdinalIgnoreCase));
    }
}
