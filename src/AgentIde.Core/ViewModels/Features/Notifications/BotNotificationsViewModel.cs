using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Notifications;

public sealed partial class BotProposalItemViewModel : ObservableObject
{
    public BotProposalModel Proposal { get; }

    public string Id => Proposal.Id;
    public BotProposalKind Kind => Proposal.Kind;
    public bool IsCreate => Proposal.IsCreate;
    public bool IsDelete => Proposal.IsDelete;
    public string KindLabel => Proposal.KindLabel;
    public string BotName => Proposal.BotName;
    public string Role => Proposal.Role;
    public string AgentBadge => Proposal.AgentBadge;
    public string HarnessPath => Proposal.HarnessPath;
    public string RequestedBy => Proposal.RequestedBy;
    public string Reason => Proposal.Reason ?? string.Empty;
    public string CreatedTimeText => Proposal.CreatedTimeText;
    public string ApproveButtonText => IsDelete ? "삭제 승인" : "승인";

    [ObservableProperty]
    private bool _preserveHarnessOnDisk;

    public BotProposalItemViewModel(BotProposalModel proposal)
    {
        Proposal = proposal;
        _preserveHarnessOnDisk = proposal.PreserveHarnessOnDisk;
    }

    public override string ToString() => $"{KindLabel}: {BotName}";
}

public sealed partial class BotNotificationsViewModel : ObservableObject
{
    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;

    public ObservableCollection<BotProposalItemViewModel> PendingProposals { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingProposals))]
    [NotifyPropertyChangedFor(nameof(BadgeText))]
    private int _pendingCount;

    [ObservableProperty]
    private bool _isPanelOpen;

    [ObservableProperty]
    private BotProposalItemViewModel? _activeToast;

    [ObservableProperty]
    private bool _isToastVisible;

    [ObservableProperty]
    private bool _isEmptyPending = true;

    [ObservableProperty]
    private string _apiEndpointSummary = "로컬 API 시작 중...";

    public bool HasPendingProposals => PendingCount > 0;
    public string BadgeText => PendingCount > 99 ? "99+" : PendingCount.ToString();

    public event EventHandler<string>? StatusNotice;

    public BotNotificationsViewModel(
        IWorkspaceStateService workspaceState,
        ILocalApiInfo localApiInfo,
        IUiDispatcher dispatcher)
    {
        _workspaceState = workspaceState;
        _localApiInfo = localApiInfo;
        _dispatcher = dispatcher;

        _workspaceState.BotProposalSubmitted += OnBotProposalSubmitted;
        _workspaceState.StateChanged += OnWorkspaceStateChanged;
        _localApiInfo.Ready += OnLocalApiReady;

        UpdateApiSummary();
        RefreshPending();
    }

    [RelayCommand]
    private void TogglePanel()
    {
        IsPanelOpen = !IsPanelOpen;
    }

    [RelayCommand]
    private void ClosePanel()
    {
        IsPanelOpen = false;
    }

    [RelayCommand]
    private void DismissToast()
    {
        IsToastVisible = false;
    }

    [RelayCommand]
    private void ApproveProposal(BotProposalItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var result = _workspaceState.ApproveBotProposal(item.Id, item.PreserveHarnessOnDisk);
        if (ReferenceEquals(ActiveToast, item) || string.Equals(ActiveToast?.Id, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            ActiveToast = null;
            IsToastVisible = false;
        }

        RefreshPending();
        StatusNotice?.Invoke(this, result.Message);
    }

    [RelayCommand]
    private void RejectProposal(BotProposalItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var result = _workspaceState.RejectBotProposal(item.Id);
        if (ReferenceEquals(ActiveToast, item) || string.Equals(ActiveToast?.Id, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            ActiveToast = null;
            IsToastVisible = false;
        }

        RefreshPending();
        StatusNotice?.Invoke(this, result.Message);
    }

    public void RefreshPending()
    {
        var preserveStates = PendingProposals.ToDictionary(
            p => p.Id,
            p => p.PreserveHarnessOnDisk,
            StringComparer.OrdinalIgnoreCase);

        var pending = _workspaceState.GetBotProposals(pendingOnly: true);
        PendingProposals.Clear();
        foreach (var model in pending)
        {
            var item = new BotProposalItemViewModel(model);
            if (preserveStates.TryGetValue(model.Id, out var savedPreserve))
            {
                item.PreserveHarnessOnDisk = savedPreserve;
            }

            PendingProposals.Add(item);
        }

        PendingCount = PendingProposals.Count;
        IsEmptyPending = PendingCount == 0;

        if (ActiveToast is not null &&
            !PendingProposals.Any(p => string.Equals(p.Id, ActiveToast.Id, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveToast = null;
            IsToastVisible = false;
        }
    }

    private void OnBotProposalSubmitted(object? sender, BotProposalModel proposal)
    {
        _dispatcher.Invoke(() =>
        {
            RefreshPending();
            var matching = PendingProposals.FirstOrDefault(p => p.Id == proposal.Id)
                ?? new BotProposalItemViewModel(proposal);
            ActiveToast = matching;
            IsToastVisible = true;
            StatusNotice?.Invoke(this, $"새 {proposal.KindLabel} 도착: {proposal.BotName}");
        });
    }

    private void OnWorkspaceStateChanged(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(RefreshPending);
    }

    private void OnLocalApiReady(object? sender, EventArgs e)
    {
        _dispatcher.Invoke(UpdateApiSummary);
    }

    private void UpdateApiSummary()
    {
        ApiEndpointSummary = _localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? $"{_localApiInfo.BaseUrl}/api/bots/proposals"
            : "로컬 API 대기 중";
    }
}
