using Pylon.Core.Domain;
using Pylon.Core.Plugins.Catalog;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    private readonly CancellationTokenSource _prTrafficCts = new();
    private int _prTrafficBusy;
    private int _prTrafficLoopStarted;

    /// <summary>
    /// Refreshes the summary the PR traffic card reads. Git remotes and gh/glab run off the UI thread
    /// after the project list is captured. Safe to call before <see cref="PrTrafficStore.UseStateFile"/>.
    /// </summary>
    public async Task PublishPrTrafficAsync(CancellationToken cancellationToken = default)
    {
        if (!IsCardPluginOn(PrTrafficPaths.PluginId))
        {
            return;
        }

        if (_isShuttingDown || string.IsNullOrWhiteSpace(PrTrafficStore.ConfiguredStateFile))
        {
            return;
        }

        if (Interlocked.Exchange(ref _prTrafficBusy, 1) == 1)
        {
            return;
        }

        try
        {
            var projects = _workspaceState.GetAllProjects()
                .Where(project => project.IsRealPath && !string.IsNullOrWhiteSpace(project.RootPath))
                .Select(project => (project.Id, project.Name, project.RootPath))
                .ToList();
            var links = _workspaceState.GetAllWorktrees()
                .Where(worktree => !string.IsNullOrWhiteSpace(worktree.BranchName))
                .Select(worktree => new PrTrafficWorktreeLink(worktree.ProjectId, worktree.Id, worktree.BranchName))
                .ToList();
            var targets = new List<PrTrafficRepoTarget>();
            foreach (var project in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<GitRemoteInfo> remotes;
                try
                {
                    remotes = await _gitService.GetRemotesAsync(project.RootPath, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    continue;
                }

                var target = PrTrafficRules.Choose(project.Id, project.Name, remotes);
                if (target is not null)
                {
                    targets.Add(target);
                }
            }

            PrTrafficStore.TryPublish(
                PrTrafficStore.ConfiguredStateFile,
                targets,
                links,
                new ProcessCliRunner(),
                DateTimeOffset.Now);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception)
        {
            // The card keeps the previous summary when this pass cannot write one.
        }
        finally
        {
            Interlocked.Exchange(ref _prTrafficBusy, 0);
        }
    }

    /// <summary>Repeats the refresh on a slow interval. The first pass is the one <see cref="PublishPrTrafficAsync"/> already started.</summary>
    public void StartPrTrafficRefresh()
    {
        if (Interlocked.Exchange(ref _prTrafficLoopStarted, 1) == 1)
        {
            return;
        }

        var token = _prTrafficCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(PrTrafficRules.RefreshInterval, token).ConfigureAwait(false);
                    await PublishPrTrafficAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // The next interval tries again.
                }
            }
        }, token);
    }

    private void StopPrTrafficRefresh() => _prTrafficCts.Cancel();

    /// <summary>
    /// "CI 수정 시작" found the PR's branch checked out in the project's own folder, which has no worktree record.
    /// The agent command runs in that folder's terminal. The caller asked <see cref="IsFolderBusyAsync"/> first.
    /// </summary>
    public void StartAgentInProject(string projectId, AgentType agentType, string launchCommand)
    {
        var project = _workspaceState.GetProject(projectId)
            ?? throw new InvalidOperationException("프로젝트를 찾을 수 없습니다.");
        if (!project.IsRealPath || !Directory.Exists(project.RootPath))
        {
            throw new InvalidOperationException("프로젝트 폴더를 찾을 수 없습니다.");
        }

        OpenPowerShellForPath(project.RootPath, project.Name, launchCommand, null, project.Id);
        StatusMessage = $"에이전트 시작: {project.Name} ({AgentTypeMetadata.ToBadgeText(agentType)})";
    }

    /// <summary>A terminal open in this window for the folder, or one still running in the terminal daemon.</summary>
    public Task<bool> IsFolderBusyAsync(string folderPath, CancellationToken cancellationToken = default) =>
        DirectoryBusyAsync(folderPath, cancellationToken);
}
