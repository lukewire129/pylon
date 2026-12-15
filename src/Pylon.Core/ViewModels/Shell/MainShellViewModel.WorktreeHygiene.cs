using Pylon.Core.Plugins.WorktreeHygiene;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Yes/No question before the worktree-hygiene card deletes anything.
    /// The prompt's default button is No. A null handler means this host cannot ask, so nothing is deleted.
    /// </summary>
    public Func<WorktreeHygienePrompt, bool>? ConfirmWorktreeHygiene { get; set; }

    /// <summary>Refreshes the summary the card reads. Safe to call before <see cref="WorktreeHygieneStore.UseStateFile"/>.</summary>
    public async Task PublishWorktreeHygieneAsync()
    {
        if (string.IsNullOrWhiteSpace(WorktreeHygieneStore.ConfiguredStateFile))
        {
            return;
        }

        // Tabs and the sidebar are read on the caller thread. Publish is started from the UI thread.
        var areas = CaptureWorktreeHygieneAreas();
        var activeProjectId = Workspace.ActiveProjectId;
        var activeWorktreeId = Workspace.ActiveWorktreeId;
        var selectedWorktreeId = Sidebar.SelectedWorktreeId;
        var projects = _workspaceState.GetAllProjects().ToList();
        var worktrees = _workspaceState.GetAllWorktrees().ToList();
        try
        {
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false);
            var usage = WorktreeHygieneUsage.Capture(
                projects, worktrees, areas, activeProjectId, activeWorktreeId, selectedWorktreeId, sessions);
            var scanProjects = projects
                .Where(project => project.IsRealPath && !string.IsNullOrWhiteSpace(project.RootPath))
                .Select(project => new WorktreeHygieneProject(project.Id, project.Name, project.RootPath))
                .ToList();
            var links = worktrees
                .Where(worktree => !string.IsNullOrWhiteSpace(worktree.Path))
                .Select(worktree => new WorktreeHygieneLink(worktree.Id, worktree.Path, worktree.ProjectId, worktree.BranchName))
                .ToList();
            await WorktreeHygieneStore.TryPublishAsync(
                WorktreeHygieneStore.ConfiguredStateFile,
                scanProjects,
                links,
                usage,
                DateTimeOffset.Now).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The card keeps the previous summary when this pass cannot write one.
        }
    }

    /// <summary>
    /// A row of the worktree-hygiene card was clicked: goes to that worktree as a click in the sidebar does.
    /// The card sent only an id, a hash of the folder, so it can only name a folder Pylon already lists.
    /// Returns null when it was opened, otherwise why not.
    /// </summary>
    public string? OpenWorktreeFromHygieneCard(string id)
    {
        const string FolderGone = "폴더가 없어 열 수 없습니다.";
        bool Is(string? path) => !string.IsNullOrWhiteSpace(path) &&
            string.Equals(WorktreeHygieneRules.IdFor(path), id, StringComparison.Ordinal);

        if (_workspaceState.GetAllWorktrees().FirstOrDefault(worktree => Is(worktree.Path)) is { } match)
        {
            if (!Directory.Exists(match.Path))
            {
                return FolderGone;
            }

            Sidebar.SelectWorktreeCommand.Execute(match);
            StatusMessage = $"워크트리 정리: {match.Name}";
            return null;
        }

        if (_workspaceState.GetAllProjects().FirstOrDefault(project => Is(project.RootPath)) is { } root)
        {
            if (!Directory.Exists(root.RootPath))
            {
                return FolderGone;
            }

            Sidebar.SelectProjectCommand.Execute(root);
            StatusMessage = $"워크트리 정리: {root.Name}";
            return null;
        }

        return "Pylon 목록에 없는 워크트리라 열 수 없습니다. 그 폴더를 작업공간으로 추가하면 열 수 있습니다.";
    }

    /// <summary>The card sent only an id. Paths and grades are read again here, and the person is asked before anything is removed.</summary>
    public async Task<WorktreeHygieneRemovalResult> RemoveWorktreeFromHygieneCardAsync(string? worktreeId)
    {
        if (string.IsNullOrWhiteSpace(WorktreeHygieneStore.ConfiguredStateFile))
        {
            return Finish(new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Refused,
                "워크트리 요약을 찾을 수 없습니다."));
        }

        var result = await WorktreeHygieneRemoval.TryRemoveAsync(
            new WorktreeHygieneCatalog(ct => LoadWorktreeHygieneAsync(ct)),
            worktreeId,
            AskWorktreeHygiene);
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.RegisteredWorktreeId))
        {
            _workspaceState.DeleteWorktree(result.RegisteredWorktreeId);
        }

        if (result.Succeeded)
        {
            _ = PublishWorktreeHygieneAsync();
        }

        return Finish(result);
    }

    private bool? AskWorktreeHygiene(WorktreeHygienePrompt prompt)
    {
        var handler = ConfirmWorktreeHygiene;
        if (handler is null)
        {
            return null;
        }

        // DefaultIsYes is false. The window maps that to MessageBoxResult.No.
        return handler(prompt);
    }

    private async Task<IReadOnlyList<WorktreeHygieneSnapshot>> LoadWorktreeHygieneAsync(CancellationToken cancellationToken)
    {
        var areas = CaptureWorktreeHygieneAreas();
        var activeProjectId = Workspace.ActiveProjectId;
        var activeWorktreeId = Workspace.ActiveWorktreeId;
        var selectedWorktreeId = Sidebar.SelectedWorktreeId;
        var projects = _workspaceState.GetAllProjects().ToList();
        var worktrees = _workspaceState.GetAllWorktrees().ToList();
        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600, cancellationToken: cancellationToken).ConfigureAwait(false);
        var usage = WorktreeHygieneUsage.Capture(
            projects, worktrees, areas, activeProjectId, activeWorktreeId, selectedWorktreeId, sessions);
        var scanProjects = projects
            .Where(project => project.IsRealPath && !string.IsNullOrWhiteSpace(project.RootPath))
            .Select(project => new WorktreeHygieneProject(project.Id, project.Name, project.RootPath))
            .ToList();
        var links = worktrees
            .Where(worktree => !string.IsNullOrWhiteSpace(worktree.Path))
            .Select(worktree => new WorktreeHygieneLink(worktree.Id, worktree.Path, worktree.ProjectId, worktree.BranchName))
            .ToList();
        var cachePath = WorktreeHygienePaths.SizeCache(WorktreeHygieneStore.ConfiguredStateFile ?? "");
        var cache = string.IsNullOrWhiteSpace(WorktreeHygieneStore.ConfiguredStateFile)
            ? new WorktreeHygieneSizeCache()
            : WorktreeHygieneSizeCache.Load(cachePath);
        var snapshots = await WorktreeHygieneScanner.ScanAsync(
            scanProjects, links, usage, cache, DateTimeOffset.Now, cancellationToken, measure: false).ConfigureAwait(false);
        return snapshots ?? [];
    }

    private List<WorktreeHygieneArea> CaptureWorktreeHygieneAreas()
    {
        var areas = new List<WorktreeHygieneArea>();
        foreach (var tab in Workspace.Tabs)
        {
            areas.Add(new WorktreeHygieneArea(tab.ProjectId, tab.AreaWorktreeId, tab.HasArea));
        }

        return areas;
    }

    private WorktreeHygieneRemovalResult Finish(WorktreeHygieneRemovalResult result)
    {
        _dispatcher.Invoke(() => StatusMessage = result.Message);
        return result;
    }
}
