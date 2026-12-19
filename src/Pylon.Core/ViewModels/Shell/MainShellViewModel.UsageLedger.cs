using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.UsageLedger;

namespace Pylon.Core.ViewModels.Shell;

public sealed class QuotaAgentOption : ObservableObject
{
    private readonly Action<QuotaAgentOption> _onToggled;
    private bool _isEnabled;

    public QuotaAgentOption(
        AgentType agentType,
        string key,
        string displayName,
        bool isCliInstalled,
        bool isEnabled,
        Action<QuotaAgentOption> onToggled)
    {
        AgentType = agentType;
        Key = key;
        DisplayName = displayName;
        IsCliInstalled = isCliInstalled;
        _isEnabled = isEnabled;
        _onToggled = onToggled;
    }

    public AgentType AgentType { get; }
    public string Key { get; }
    public string DisplayName { get; }
    public bool IsCliInstalled { get; }
    public string CliStatusText => IsCliInstalled ? "설치됨" : "미설치";

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                _onToggled(this);
            }
        }
    }
}

public sealed partial class MainShellViewModel
{
    private readonly UsageLedgerPublishGate _usageLedgerPublishes = new();
    private readonly HashSet<string> _disabledQuotaAgents = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<QuotaAgentOption> QuotaAgentOptions { get; } = [];

    private void InitQuotaAgentOptions()
    {
        _disabledQuotaAgents.Clear();
        var saved = _workspaceState.InitialUiState?.DisabledQuotaAgents;
        if (saved is not null)
        {
            foreach (var raw in saved)
            {
                if (AgentTypeMetadata.TryParseAgentType(raw, out var agentType))
                {
                    _disabledQuotaAgents.Add(AgentTypeMetadata.ToBadgeText(agentType));
                }
            }
        }
        else if (!_workspaceState.HasLoadedPersistedState)
        {
            // Fresh install: keep the feature available, but leave every usage chip off until the user opts in.
            foreach (var key in AgentTypeMetadata.QuotaAgentKeys)
            {
                _disabledQuotaAgents.Add(key);
            }
        }

        ApplyQuotaAgentFilterToService();
        RebuildQuotaAgentOptions();
    }

    public void RebuildQuotaAgentOptions()
    {
        QuotaAgentOptions.Clear();
        foreach (var snapshot in _agentQuotaService.GetAllAgentQuotas())
        {
            var key = AgentTypeMetadata.ToBadgeText(snapshot.AgentType);
            var enabled = !_disabledQuotaAgents.Contains(key);
            QuotaAgentOptions.Add(new QuotaAgentOption(
                snapshot.AgentType,
                key,
                snapshot.DisplayName,
                snapshot.IsCliInstalled,
                enabled,
                OnQuotaAgentOptionToggled));
        }
    }

    public void SetQuotaAgentEnabled(AgentType agentType, bool isEnabled)
    {
        var key = AgentTypeMetadata.ToBadgeText(agentType);
        var changed = isEnabled
            ? _disabledQuotaAgents.Remove(key)
            : _disabledQuotaAgents.Add(key);

        if (!changed)
        {
            return;
        }

        var option = QuotaAgentOptions.FirstOrDefault(o => o.AgentType == agentType);
        if (option is not null && option.IsEnabled != isEnabled)
        {
            option.IsEnabled = isEnabled;
            return;
        }

        ApplyQuotaAgentFilterToService();
        SyncInstalledAgentQuotas();
        PersistAppState(force: true);
    }

    private void OnQuotaAgentOptionToggled(QuotaAgentOption option)
    {
        if (option.IsEnabled)
        {
            _disabledQuotaAgents.Remove(option.Key);
        }
        else
        {
            _disabledQuotaAgents.Add(option.Key);
        }

        ApplyQuotaAgentFilterToService();
        SyncInstalledAgentQuotas();
        PersistAppState(force: true);
    }

    private void ApplyQuotaAgentFilterToService()
    {
        if (_disabledQuotaAgents.Count == 0)
        {
            _agentQuotaService.SetEnabledAgents(null);
            return;
        }

        var enabled = _agentQuotaService.GetAllAgentQuotas()
            .Select(s => s.AgentType)
            .Where(t => !_disabledQuotaAgents.Contains(AgentTypeMetadata.ToBadgeText(t)))
            .ToList();
        _agentQuotaService.SetEnabledAgents(enabled);
    }

    private List<string>? GetDisabledQuotaAgentsForPersistence() =>
        _disabledQuotaAgents.Count == 0
            ? null
            : _disabledQuotaAgents.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Refreshes the summary the usage card reads. Quota numbers are copied from snapshots the app
    /// already holds. This does not read credential files and does not call a usage endpoint.
    /// </summary>
    public void PublishUsageLedger()
    {
        if (!IsCardPluginOn(UsageLedgerPaths.PluginId))
        {
            return;
        }

        var state = UsageLedgerStore.ConfiguredStateFile;
        if (string.IsNullOrWhiteSpace(state))
        {
            return;
        }

        var quotas = _agentQuotaService.GetInstalledAgentQuotas()
            .Select(snapshot => new UsageLedgerQuota(
                AgentTypeMetadata.ToBadgeText(snapshot.AgentType),
                snapshot.FiveHour.UsedPercent,
                snapshot.SevenDay.UsedPercent,
                snapshot.FiveHour.ResetsAt,
                snapshot.SevenDay.ResetsAt,
                string.IsNullOrWhiteSpace(snapshot.PlanName) ? null : snapshot.PlanName.Trim()))
            .ToList();
        var places = CaptureUsageLedgerPlaces();
        // One scan at a time. The gate keeps only the newest waiting request, so the last quota numbers win.
        _ = _usageLedgerPublishes.Request(() =>
        {
            try
            {
                UsageLedgerStore.TryPublish(state, userProfile: null, places, quotas, DateTimeOffset.Now, TimeZoneInfo.Local);
            }
            catch (IOException)
            {
                // The card keeps the previous summary when this pass cannot write one.
            }
            catch (UnauthorizedAccessException)
            {
                // The card keeps the previous summary when this pass cannot write one.
            }
        });
    }

    /// <summary>The card sent only an id. Selecting a workspace does not delete or spend anything.</summary>
    public void OpenUsageLedgerPlace(UsageLedgerPlaceRef place)
    {
        _dispatcher.Invoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(place.WorktreeId))
            {
                var worktree = _workspaceState.GetWorktree(place.WorktreeId);
                if (worktree is null)
                {
                    StatusMessage = "사용량: 그 작업의 워크트리를 찾지 못했습니다.";
                    return;
                }

                Sidebar.SelectWorktreeCommand.Execute(worktree);
                StatusMessage = $"사용량: {worktree.Name}";
                return;
            }

            if (!string.IsNullOrWhiteSpace(place.ProjectId))
            {
                var project = _workspaceState.GetProject(place.ProjectId);
                if (project is null)
                {
                    StatusMessage = "사용량: 그 작업의 작업공간을 찾지 못했습니다.";
                    return;
                }

                Sidebar.SelectProjectCommand.Execute(project);
                StatusMessage = $"사용량: {project.Name}";
            }
        });
    }

    private List<UsageLedgerPlace> CaptureUsageLedgerPlaces()
    {
        var places = new List<UsageLedgerPlace>();
        foreach (var project in _workspaceState.GetAllProjects())
        {
            if (!project.IsRealPath || string.IsNullOrWhiteSpace(project.RootPath))
            {
                continue;
            }

            places.Add(new UsageLedgerPlace(project.Id, null, project.Name, project.RootPath));
        }

        foreach (var worktree in _workspaceState.GetAllWorktrees())
        {
            if (!worktree.IsRealPath || string.IsNullOrWhiteSpace(worktree.Path))
            {
                continue;
            }

            var projectName = _workspaceState.GetProject(worktree.ProjectId)?.Name ?? "";
            var label = string.IsNullOrWhiteSpace(projectName) ? worktree.Name : projectName + " · " + worktree.Name;
            places.Add(new UsageLedgerPlace(worktree.ProjectId, worktree.Id, label, worktree.Path));
        }

        return places;
    }
}
