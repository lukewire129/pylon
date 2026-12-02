using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class JobGraphTabViewModel : WorkspaceTabViewModel
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly Action<string> _onApproveJob;
    private readonly Action<string> _onWorktreeSelected;
    private readonly Action<string> _onOpenAgentTerminal;
    private readonly Action<string, string> _onOpenPowerShell;

    public string JobId { get; }

    [ObservableProperty]
    private JobGraphSnapshot _snapshot;

    [ObservableProperty]
    private string _graphJson;

    [ObservableProperty]
    private GraphSizeMode _sizeMode = GraphSizeMode.Duration;

    [ObservableProperty]
    private bool _isMotionPaused;

    [ObservableProperty]
    private string? _selectedNodeId;

    public event EventHandler? GraphDataUpdated;

    public JobGraphTabViewModel(
        JobGraphSnapshot snapshot,
        Action<string> onApproveJob,
        Action<string> onWorktreeSelected,
        Action<string> onOpenAgentTerminal,
        Action<string, string> onOpenPowerShell)
        : base($"graph:{snapshot.JobId}", WorkspaceTabKind.JobGraph, $"그래프 · {snapshot.JobTitle}", "신경망 오케스트레이션")
    {
        JobId = snapshot.JobId;
        _snapshot = snapshot;
        _onApproveJob = onApproveJob;
        _onWorktreeSelected = onWorktreeSelected;
        _onOpenAgentTerminal = onOpenAgentTerminal;
        _onOpenPowerShell = onOpenPowerShell;
        _graphJson = SerializePayload(snapshot, _sizeMode, _isMotionPaused, _selectedNodeId);
    }

    public void UpdateSnapshot(JobGraphSnapshot snapshot)
    {
        Snapshot = snapshot;
        Title = $"그래프 · {snapshot.JobTitle}";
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

                case "approveJob":
                {
                    _onApproveJob(JobId);
                    break;
                }

                case "openAgentTerminal":
                {
                    var botId = root.TryGetProperty("botId", out var b) ? b.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(botId))
                    {
                        _onOpenAgentTerminal(botId);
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
        JobGraphSnapshot snapshot,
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
