using System.Collections.ObjectModel;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IWorkspaceStateService _workspaceState;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IUiDispatcher _dispatcher;
    private int _simulationCounter;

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

    [RelayCommand]
    private async Task SimulateCreateProposalAsync()
    {
        var index = Interlocked.Increment(ref _simulationCounter);
        var request = new BotCreateProposalRequest(
            Name: $"제안봇-{index}",
            Role: "코드 리뷰 · 보안 점검",
            RolePreset: BotRolePreset.QA,
            AgentType: AgentType.Codex,
            Description: "로컬 Kestrel API를 통해 제출된 봇 생성 승인 테스트 제안입니다.",
            RequestedBy: "agent-orchestrator",
            Reason: "PR 자동 검증을 위한 전담 QA 봇 생성 요청");

        if (_localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl))
        {
            try
            {
                using var http = CreateAuthorizedClient();
                var response = await http.PostAsJsonAsync("/api/bots/proposals", request, ApiJsonOptions);
                if (response.IsSuccessStatusCode)
                {
                    StatusNotice?.Invoke(this, $"로컬 API로 '{request.Name}' 생성 제안을 전송했습니다.");
                    return;
                }
            }
            catch
            {
                // Fall back to direct service call if loopback call fails transiently.
            }
        }

        _workspaceState.SubmitCreateBotProposal(request);
        StatusNotice?.Invoke(this, $"'{request.Name}' 생성 제안을 등록했습니다.");
    }

    [RelayCommand]
    private async Task SimulateDeleteProposalAsync()
    {
        var targetBot = _workspaceState.GetAllBots().LastOrDefault();
        if (targetBot is null)
        {
            StatusNotice?.Invoke(this, "삭제 제안을 보낼 등록된 봇이 없습니다.");
            return;
        }

        var payload = new BotDeleteProposalPayload(
            Reason: "유휴 에이전트 정리 제안 (디스크 하네스 기본 보존)",
            RequestedBy: "agent-orchestrator",
            PreserveHarnessOnDisk: true);

        if (_localApiInfo.IsRunning && !string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl))
        {
            try
            {
                using var http = CreateAuthorizedClient();
                var response = await http.PostAsJsonAsync(
                    $"/api/bots/{Uri.EscapeDataString(targetBot.Id)}/delete-proposal",
                    payload,
                    ApiJsonOptions);

                if (response.IsSuccessStatusCode)
                {
                    StatusNotice?.Invoke(this, $"로컬 API로 '{targetBot.Name}' 삭제 제안을 전송했습니다.");
                    return;
                }
            }
            catch
            {
                // Fall back to direct service call.
            }
        }

        _workspaceState.SubmitDeleteBotProposal(targetBot.Id, payload.Reason, payload.RequestedBy, payload.PreserveHarnessOnDisk);
        StatusNotice?.Invoke(this, $"'{targetBot.Name}' 삭제 제안을 등록했습니다.");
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

    private HttpClient CreateAuthorizedClient()
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(_localApiInfo.BaseUrl),
            Timeout = TimeSpan.FromSeconds(4)
        };
        http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, _localApiInfo.SessionToken);
        return http;
    }
}
