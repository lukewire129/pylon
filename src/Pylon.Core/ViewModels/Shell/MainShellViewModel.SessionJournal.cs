using Pylon.Core.Plugins.SessionJournal;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    /// <summary>Opens the worktree or project a morning-briefing row names. The card only sent an id.</summary>
    public void OpenSessionJournalPlace(SessionJournalPlace place)
    {
        _dispatcher.Invoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(place.WorktreeId))
            {
                var worktree = _workspaceState.GetWorktree(place.WorktreeId);
                if (worktree is null)
                {
                    StatusMessage = "아침 브리핑: 그 세션의 워크트리를 찾지 못했습니다.";
                    return;
                }

                Sidebar.SelectWorktreeCommand.Execute(worktree);
                StatusMessage = $"아침 브리핑: {worktree.Name}";
                return;
            }

            if (!string.IsNullOrWhiteSpace(place.ProjectId))
            {
                var project = _workspaceState.GetProject(place.ProjectId);
                if (project is null)
                {
                    StatusMessage = "아침 브리핑: 그 세션의 작업공간을 찾지 못했습니다.";
                    return;
                }

                Sidebar.SelectProjectCommand.Execute(project);
                StatusMessage = $"아침 브리핑: {project.Name}";
            }
        });
    }

    private void PublishSessionJournal()
    {
        // File lock and disk writes stay off the UI thread. The snapshot is already a copy.
        var snapshots = _agentQuotaService.GetInstalledAgentQuotas().ToList();
        _ = Task.Run(() =>
        {
            try
            {
                SessionJournalStore.PublishCurrentQuotas(snapshots);
            }
            catch (IOException)
            {
                // The quota chip still updates if the briefing file cannot be written.
            }
            catch (UnauthorizedAccessException)
            {
                // The quota chip still updates if the briefing file cannot be written.
            }
        });
    }
}
