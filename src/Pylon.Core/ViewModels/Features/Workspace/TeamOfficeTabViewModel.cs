using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Pylon.Core.Delegations;
using Pylon.Core.Domain;

namespace Pylon.Core.ViewModels.Features.Workspace;

public sealed record TeamOfficeDecisionRequest(
    string DelegationId,
    DelegationActionType ActionType,
    string? Prompt = null,
    string? TargetAgent = null);

public sealed record TeamOfficeActionResult(
    bool Ok,
    string DelegationId,
    string Action,
    string Message,
    string? NewSessionId = null);

/// <summary>
/// ViewModel and C# ↔ WebView2 message bridge for the Pylon Team Office (A: Mini Office + B: Decision Overlay).
/// Pushes state envelopes over <c>PostWebMessageAsJson</c> and processes director decisions and terminal jumps.
/// </summary>
public sealed partial class TeamOfficeTabViewModel : WorkspaceTabViewModel
{
    public const string DefaultTabKey = "team-office:default";
    public const string CardKey = "team-office-card:default";

    private readonly Func<TeamOfficeDecisionRequest, Task<TeamOfficeActionResult>> _onDecisionAsync;
    private readonly Func<string, string, Task<TeamOfficeActionResult>> _onJumpToSessionAsync;
    private readonly Action<bool> _onToggleDemoMode;
    private readonly Action _onRefreshRequested;
    private readonly Action<string>? _onDismissDelegation;

    private DelegationBoardState _board;
    private bool _isDemoMode;
    private string _theme = "dark";

    [ObservableProperty]
    private string _stateEnvelopeJson;

    [ObservableProperty]
    private int _waitingCount;

    [ObservableProperty]
    private int _runningCount;

    [ObservableProperty]
    private int _doneCount;

    /// <summary>Raised whenever a new JSON message envelope should be pushed to WebView2 via PostWebMessageAsJson.</summary>
    public event EventHandler<string>? WebMessageOutbound;

    /// <summary>Raised when the Team Office tab is actually closed (not during temporary visual-tree Unloaded).</summary>
    public event EventHandler? Closed;

    public DelegationBoardState CurrentBoard => _board;
    public bool IsDemoMode => _isDemoMode;
    public bool IsClosed { get; private set; }

    public override void OnClosed()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        Closed?.Invoke(this, EventArgs.Empty);
        base.OnClosed();
    }

    public TeamOfficeTabViewModel(
        DelegationBoardState initialBoard,
        bool isDemoMode,
        Func<TeamOfficeDecisionRequest, Task<TeamOfficeActionResult>> onDecisionAsync,
        Func<string, string, Task<TeamOfficeActionResult>> onJumpToSessionAsync,
        Action<bool> onToggleDemoMode,
        Action onRefreshRequested,
        Action<string>? onDismissDelegation = null,
        AppThemeMode initialTheme = AppThemeMode.Dark)
        : base(DefaultTabKey, WorkspaceTabKind.TeamOffice, "팀 오피스", "비서봇 위임·보고 관제")
    {
        _board = initialBoard ?? DelegationBoardState.Empty();
        _isDemoMode = isDemoMode;
        _theme = initialTheme == AppThemeMode.Light ? "light" : "dark";
        _onDecisionAsync = onDecisionAsync ?? throw new ArgumentNullException(nameof(onDecisionAsync));
        _onJumpToSessionAsync = onJumpToSessionAsync ?? throw new ArgumentNullException(nameof(onJumpToSessionAsync));
        _onToggleDemoMode = onToggleDemoMode ?? throw new ArgumentNullException(nameof(onToggleDemoMode));
        _onRefreshRequested = onRefreshRequested ?? throw new ArgumentNullException(nameof(onRefreshRequested));
        _onDismissDelegation = onDismissDelegation;

        UpdateCounts(_board);
        _stateEnvelopeJson = BuildStateEnvelopeJson(_board, _isDemoMode, _theme);
    }

    public void UpdateBoard(DelegationBoardState board, bool isDemoMode)
    {
        _board = board ?? DelegationBoardState.Empty();
        _isDemoMode = isDemoMode;
        UpdateCounts(_board);
        StateEnvelopeJson = BuildStateEnvelopeJson(_board, _isDemoMode, _theme);
        WebMessageOutbound?.Invoke(this, StateEnvelopeJson);
    }

    public void UpdateTheme(AppThemeMode mode)
    {
        var next = mode == AppThemeMode.Light ? "light" : "dark";
        if (string.Equals(_theme, next, StringComparison.Ordinal))
        {
            return;
        }

        _theme = next;
        StateEnvelopeJson = BuildStateEnvelopeJson(_board, _isDemoMode, _theme);
        var themeEnvelope = JsonSerializer.Serialize(new
        {
            type = "themeChanged",
            payload = new { theme = _theme }
        }, DelegationJson.CompactOptions);
        WebMessageOutbound?.Invoke(this, themeEnvelope);
    }

    public void PushCurrentState()
    {
        WebMessageOutbound?.Invoke(this, StateEnvelopeJson);
    }

    public async Task HandleWebMessageAsync(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return;
        }

        var currentDelegationId = string.Empty;
        var currentAction = "bridge";

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                EmitActionResult(new TeamOfficeActionResult(
                    false,
                    string.Empty,
                    "bridge",
                    "브리지 메시지에 type 필드가 없습니다."));
                return;
            }

            var messageType = typeProp.GetString();
            currentAction = string.IsNullOrWhiteSpace(messageType) ? "bridge" : messageType.Trim();

            switch (messageType)
            {
                case "officeReady":
                {
                    PushCurrentState();
                    break;
                }

                case "refresh":
                {
                    _onRefreshRequested();
                    break;
                }

                case "toggleDemo":
                {
                    var enabled = root.TryGetProperty("enabled", out var enabledProp) &&
                                  enabledProp.ValueKind == JsonValueKind.True;
                    _onToggleDemoMode(enabled);
                    break;
                }

                case "dismissDelegation":
                {
                    var id = root.TryGetProperty("delegationId", out var idProp) ? idProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        currentDelegationId = id.Trim();
                        _onDismissDelegation?.Invoke(currentDelegationId);
                    }

                    break;
                }

                case "jumpToSession":
                {
                    var delegationId = root.TryGetProperty("delegationId", out var dProp) ? dProp.GetString() ?? string.Empty : string.Empty;
                    var sessionId = root.TryGetProperty("sessionId", out var sProp) ? sProp.GetString() ?? string.Empty : string.Empty;
                    currentDelegationId = delegationId.Trim();
                    currentAction = "jumpToSession";
                    var result = await _onJumpToSessionAsync(currentDelegationId, sessionId.Trim()).ConfigureAwait(false);
                    EmitActionResult(result);
                    break;
                }

                case "decision":
                {
                    var delegationId = root.TryGetProperty("delegationId", out var dProp) ? dProp.GetString() : null;
                    var rawAction = root.TryGetProperty("action", out var aProp) ? aProp.GetString() : null;
                    currentDelegationId = (delegationId ?? string.Empty).Trim();
                    currentAction = string.IsNullOrWhiteSpace(rawAction) ? "decision" : rawAction.Trim();

                    if (string.IsNullOrWhiteSpace(currentDelegationId) ||
                        !DelegationActionTypeJsonConverter.TryParse(rawAction, out var actionType))
                    {
                        EmitActionResult(new TeamOfficeActionResult(
                            false,
                            currentDelegationId,
                            rawAction ?? "unknown",
                            "결재 요청 형식이 올바르지 않습니다."));
                        return;
                    }

                    currentAction = DelegationActionTypeJsonConverter.ToWireValue(actionType);
                    var prompt = root.TryGetProperty("prompt", out var pProp) && pProp.ValueKind == JsonValueKind.String
                        ? pProp.GetString()
                        : null;
                    var targetAgent = root.TryGetProperty("targetAgent", out var tProp) && tProp.ValueKind == JsonValueKind.String
                        ? tProp.GetString()
                        : null;

                    var result = await _onDecisionAsync(new TeamOfficeDecisionRequest(
                        currentDelegationId,
                        actionType,
                        prompt,
                        targetAgent)).ConfigureAwait(false);
                    EmitActionResult(result);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            var message = string.IsNullOrWhiteSpace(ex.Message)
                ? "팀 오피스 요청 처리 중 오류가 발생했습니다."
                : ex.Message;
            EmitActionResult(new TeamOfficeActionResult(
                false,
                currentDelegationId,
                currentAction,
                message));
        }
    }

    private void EmitActionResult(TeamOfficeActionResult result)
    {
        var envelope = JsonSerializer.Serialize(new
        {
            type = "actionResult",
            payload = result
        }, DelegationJson.CompactOptions);
        WebMessageOutbound?.Invoke(this, envelope);
    }

    private void UpdateCounts(DelegationBoardState board)
    {
        var waiting = 0;
        var running = 0;
        var done = 0;
        foreach (var item in board.Delegations)
        {
            switch (item.Status)
            {
                case DelegationStatus.WaitingDecision:
                    waiting++;
                    break;
                case DelegationStatus.Running:
                    running++;
                    break;
                case DelegationStatus.Done:
                    done++;
                    break;
            }
        }

        WaitingCount = waiting;
        RunningCount = running;
        DoneCount = done;
        Title = waiting > 0 ? $"팀 오피스 ({waiting})" : "팀 오피스";
        Subtitle = $"{waiting} 보고 대기 · {running} 작업 중 · {done} 완료";
    }

    public static string BuildStateEnvelopeJson(DelegationBoardState board, bool isDemoMode, string theme)
    {
        var waiting = board.Delegations.Count(d => d.Status == DelegationStatus.WaitingDecision);
        var running = board.Delegations.Count(d => d.Status == DelegationStatus.Running);
        var done = board.Delegations.Count(d => d.Status == DelegationStatus.Done);

        var envelope = new
        {
            type = "officeState",
            payload = new
            {
                assistantName = board.AssistantName,
                isDemoMode,
                theme,
                updatedAt = board.UpdatedAt,
                counts = new { waiting, running, done },
                delegations = board.Delegations
            }
        };

        return JsonSerializer.Serialize(envelope, DelegationJson.CompactOptions);
    }
}
