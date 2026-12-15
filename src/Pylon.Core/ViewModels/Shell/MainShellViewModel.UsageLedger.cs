using Pylon.Core.Domain;
using Pylon.Core.Plugins.UsageLedger;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    private readonly UsageLedgerPublishGate _usageLedgerPublishes = new();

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
