using Pylon.Core.Domain;
using Pylon.Core.Plugins.InstructionHealth;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Yes/No question before the instruction-health card starts an agent.
    /// The prompt's default button is No. A null handler means this host cannot ask, so nothing is started.
    /// </summary>
    public Func<InstructionHealthPrompt, bool>? ConfirmInstructionHealth { get; set; }

    /// <summary>Refreshes the summary the card reads. Safe to call before <see cref="InstructionHealthStore.UseStateFile"/>.</summary>
    public async Task PublishInstructionHealthAsync()
    {
        if (!IsCardPluginOn(InstructionHealthPaths.PluginId))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(InstructionHealthStore.ConfiguredStateFile))
        {
            return;
        }

        var roots = CaptureInstructionRoots();
        try
        {
            await InstructionHealthStore.TryPublishAsync(
                InstructionHealthStore.ConfiguredStateFile,
                roots,
                DateTimeOffset.Now).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The card keeps the previous summary when this pass cannot write one.
        }
    }

    /// <summary>The card sent only a finding id. The scan is repeated, and the person is asked before an agent starts.</summary>
    public async Task<InstructionHealthStartResult> StartFixFromInstructionCardAsync(string? findingId)
    {
        if (string.IsNullOrWhiteSpace(InstructionHealthStore.ConfiguredStateFile))
        {
            return FinishInstruction(new InstructionHealthStartResult(
                InstructionHealthStartKind.Refused,
                "지침 요약을 찾을 수 없습니다."));
        }

        var roots = CaptureInstructionRoots();
        var result = await InstructionHealthStart.TryStartAsync(
            new InstructionHealthCatalog(ct => InstructionHealthScanner.ScanAsync(roots, ct)),
            findingId,
            AskInstructionHealth,
            LaunchInstructionFix,
            InstructionHealthStart.LooksInstalled,
            DirectoryBusyAsync,
            InstructionHealthStart.DefaultContextRoot).ConfigureAwait(false);
        return FinishInstruction(result);
    }

    private bool? AskInstructionHealth(InstructionHealthPrompt prompt)
    {
        var handler = ConfirmInstructionHealth;
        if (handler is null)
        {
            return null;
        }

        return OnUiThread(() => handler(prompt));
    }

    private async Task<bool> DirectoryBusyAsync(string path, CancellationToken cancellationToken)
    {
        if (OnUiThread(() => Workspace.FindTerminalForDirectory(path) is not null))
        {
            return true;
        }

        try
        {
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return sessions.Any(session => session.IsRunning && WorkspacePath.IsSame(session.WorkingDirectory, path));
        }
        catch (Exception)
        {
            // A daemon that is not running cannot hide a live terminal. An open tab was already checked.
            return false;
        }
    }

    private InstructionHealthStartResult LaunchInstructionFix(InstructionHealthLaunch launch)
    {
        return OnUiThread(() =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(launch.WorktreeId) &&
                    _workspaceState.GetWorktree(launch.WorktreeId) is { } worktree &&
                    WorkspacePath.IsSame(worktree.Path, launch.RootPath))
                {
                    StartAgent(worktree.Id, launch.Agent, launch.LaunchCommand);
                    return new InstructionHealthStartResult(
                        InstructionHealthStartKind.Started,
                        "에이전트를 시작했습니다: " + worktree.Name);
                }

                var project = _workspaceState.GetProject(launch.ProjectId);
                if (project is not null && project.IsRealPath && WorkspacePath.IsSame(project.RootPath, launch.RootPath))
                {
                    OpenPowerShellForPath(project.RootPath, project.Name, launch.LaunchCommand, null, project.Id);
                    return new InstructionHealthStartResult(
                        InstructionHealthStartKind.Started,
                        "에이전트를 시작했습니다: " + project.Name);
                }

                return new InstructionHealthStartResult(
                    InstructionHealthStartKind.Refused,
                    "이 폴더에 연결된 작업공간이 없습니다.");
            }
            catch (Exception ex)
            {
                return new InstructionHealthStartResult(
                    InstructionHealthStartKind.Failed,
                    "에이전트를 시작하지 못했습니다: " + ex.Message);
            }
        });
    }

    private List<InstructionHealthRoot> CaptureInstructionRoots()
    {
        var projects = _workspaceState.GetAllProjects().ToList();
        var worktrees = _workspaceState.GetAllWorktrees().ToList();
        var roots = new List<InstructionHealthRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string projectId, string projectName, string path, string? worktreeId)
        {
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var full = WorkspacePath.Normalize(path);
            if (full.Length == 0 || !seen.Add(full))
            {
                return;
            }

            roots.Add(new InstructionHealthRoot(projectId, projectName, path, worktreeId));
        }

        foreach (var project in projects)
        {
            if (!project.IsRealPath || string.IsNullOrWhiteSpace(project.RootPath))
            {
                continue;
            }

            var worktree = worktrees.FirstOrDefault(item => item.IsRealPath && WorkspacePath.IsSame(item.Path, project.RootPath));
            Add(project.Id, project.Name, project.RootPath, worktree?.Id);
        }

        foreach (var worktree in worktrees)
        {
            if (!worktree.IsRealPath || string.IsNullOrWhiteSpace(worktree.Path))
            {
                continue;
            }

            var project = projects.FirstOrDefault(item => string.Equals(item.Id, worktree.ProjectId, StringComparison.OrdinalIgnoreCase));
            Add(worktree.ProjectId, project?.Name ?? worktree.Name, worktree.Path, worktree.Id);
        }

        return roots;
    }

    private InstructionHealthStartResult FinishInstruction(InstructionHealthStartResult result)
    {
        _dispatcher.Invoke(() => StatusMessage = result.Message);
        return result;
    }
}
