using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class TicketGraphTabViewModel : WorkspaceTabViewModel
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly Action<string> _onApproveTicket;
    private readonly Action<string> _onWorktreeSelected;
    private readonly Action<string, string?> _onOpenAgentTerminal;
    private readonly Action<string, string> _onOpenPowerShell;
    private readonly Action<string>? _onResumeWorktreeTerminal;

    public string TicketId { get; }

    [ObservableProperty]
    private TicketGraphSnapshot _snapshot;

    [ObservableProperty]
    private string _graphJson;

    [ObservableProperty]
    private GraphSizeMode _sizeMode = GraphSizeMode.Duration;

    [ObservableProperty]
    private bool _isMotionPaused;

    [ObservableProperty]
    private string? _selectedNodeId;

    public event EventHandler? GraphDataUpdated;

    public TicketGraphTabViewModel(
        TicketGraphSnapshot snapshot,
        Action<string> onApproveTicket,
        Action<string> onWorktreeSelected,
        Action<string, string?> onOpenAgentTerminal,
        Action<string, string> onOpenPowerShell,
        Action<string>? onResumeWorktreeTerminal = null)
        : base($"graph:{snapshot.TicketId}", WorkspaceTabKind.TicketGraph, $"티켓 그래프 · {snapshot.TicketTitle}", "티켓 워크트리 현황")
    {
        TicketId = snapshot.TicketId;
        _snapshot = snapshot;
        _onApproveTicket = onApproveTicket;
        _onWorktreeSelected = onWorktreeSelected;
        _onOpenAgentTerminal = onOpenAgentTerminal;
        _onOpenPowerShell = onOpenPowerShell;
        _onResumeWorktreeTerminal = onResumeWorktreeTerminal;
        _graphJson = SerializePayload(snapshot, _sizeMode, _isMotionPaused, _selectedNodeId);
    }

    public void UpdateSnapshot(TicketGraphSnapshot snapshot)
    {
        Snapshot = snapshot;
        Title = $"티켓 그래프 · {snapshot.TicketTitle}";
        RebuildJson();
    }

    [RelayCommand]
    private void ToggleSizeMode(string? mode)
    {
        if (string.Equals(mode, "connections", StringComparison.OrdinalIgnoreCase))
        {
            SizeMode = GraphSizeMode.Connections;
        }
        else if (string.Equals(mode, "duration", StringComparison.OrdinalIgnoreCase))
        {
            SizeMode = GraphSizeMode.Duration;
        }
        else
        {
            SizeMode = SizeMode == GraphSizeMode.Duration
                ? GraphSizeMode.Connections
                : GraphSizeMode.Duration;
        }

        RebuildJson();
    }

    [RelayCommand]
    private void ToggleMotion()
    {
        IsMotionPaused = !IsMotionPaused;
        RebuildJson();
    }

    public void HandleWebMessage(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            var messageType = typeProp.GetString();
            switch (messageType)
            {
                case "selectWorktree":
                {
                    var nodeId = root.TryGetProperty("nodeId", out var n) ? n.GetString() : null;
                    var worktreeId = root.TryGetProperty("worktreeId", out var w) ? w.GetString() : null;
                    SelectedNodeId = nodeId;
                    if (!string.IsNullOrWhiteSpace(worktreeId))
                    {
                        _onWorktreeSelected(worktreeId);
                    }

                    break;
                }

                case "selectNode":
                {
                    var nodeId = root.TryGetProperty("nodeId", out var n) ? n.GetString() : null;
                    SelectedNodeId = nodeId;
                    break;
                }

                case "approveTicket":
                {
                    _onApproveTicket(TicketId);
                    break;
                }

                case "openAgentTerminal":
                {
                    var botId = root.TryGetProperty("botId", out var b) ? b.GetString() : null;
                    var worktreeId = root.TryGetProperty("worktreeId", out var w) ? w.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(botId))
                    {
                        var normalizedWorktreeId = string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();
                        _onOpenAgentTerminal(botId, normalizedWorktreeId);
                    }

                    break;
                }

                case "openPowerShell":
                {
                    var path = root.TryGetProperty("path", out var p) ? p.GetString() : null;
                    var label = root.TryGetProperty("label", out var l) ? l.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        _onOpenPowerShell(path, label ?? Path.GetFileName(path));
                    }

                    break;
                }

                case "resumeWorktreeTerminal":
                {
                    var worktreeId = root.TryGetProperty("worktreeId", out var w) ? w.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(worktreeId))
                    {
                        _onResumeWorktreeTerminal?.Invoke(worktreeId.Trim());
                    }

                    break;
                }

                case "setSizeMode":
                {
                    var mode = root.TryGetProperty("mode", out var m) ? m.GetString() : null;
                    ToggleSizeMode(mode);
                    break;
                }

                case "setMotionPaused":
                {
                    if (root.TryGetProperty("paused", out var pausedProp) &&
                        pausedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        IsMotionPaused = pausedProp.GetBoolean();
                    }

                    break;
                }
            }
        }
        catch
        {
            // Ignore malformed bridge messages cleanly.
        }
    }

    private void RebuildJson()
    {
        GraphJson = SerializePayload(Snapshot, SizeMode, IsMotionPaused, SelectedNodeId);
        GraphDataUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static string SerializePayload(
        TicketGraphSnapshot snapshot,
        GraphSizeMode sizeMode,
        bool isMotionPaused,
        string? selectedNodeId)
    {
        var payload = new
        {
            snapshot,
            sizeMode = sizeMode == GraphSizeMode.Connections ? "connections" : "duration",
            isMotionPaused,
            selectedNodeId
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }
}
