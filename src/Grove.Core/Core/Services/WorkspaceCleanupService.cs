using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Sidebar;

namespace Grove.Core.Core.Services;

/// <summary>What closing the last card of a workspace may offer to clean up.</summary>
public enum WorkspaceCleanupKind
{
    /// <summary>A git worktree other than the main checkout: folder and branch removed when nothing would be lost.</summary>
    RemoveWorktree,

    /// <summary>The main repository: only dropped from Grove's list, files untouched.</summary>
    ForgetProject
}

public sealed record WorkspaceCleanupCheck(
    WorkspaceCleanupKind Kind,
    bool CanProceed,
    string Title,
    string Message)
{
    /// <summary>
    /// A worktree is removed without asking once the check passed (nothing would be lost: no uncommitted
    /// changes, no commits main/master lacks); only dropping a project from the list is asked first.
    /// </summary>
    public bool AsksFirst => Kind == WorkspaceCleanupKind.ForgetProject;
}

public sealed record WorkspaceCleanupResult(bool Succeeded, string Message, bool BranchDeleted = false);

/// <summary>
/// Shared by the WPF app and the `grove` TUI so both apply the same safety rules:
/// never clean a workspace still open somewhere, never the main checkout, refuse while there are
/// uncommitted changes or commits main/master doesn't have (they'd be lost with the branch).
/// </summary>
public sealed class WorkspaceCleanupService
{
    private readonly IGitService _git;

    public WorkspaceCleanupService(IGitService git)
    {
        _git = git;
    }

    public static bool IsMainCheckout(WorktreeModel worktree, ProjectModel project) =>
        string.IsNullOrWhiteSpace(worktree.Path) ||
        WorkspacePath.IsSame(worktree.Path, project.RootPath);

    public async Task<WorkspaceCleanupCheck> CheckWorktreeAsync(
        WorktreeModel worktree,
        ProjectModel project,
        CancellationToken cancellationToken = default)
    {
        var title = $"워크트리 '{worktree.Name}' 정리";
        if (IsMainCheckout(worktree, project))
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title, "main 저장소는 정리하지 않습니다.");
        }

        if (!worktree.IsRealPath || !Directory.Exists(worktree.Path))
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, true, title,
                $"'{worktree.Name}' 폴더가 이미 없습니다. 목록에서 제거할까요?");
        }

        var changes = await _git.GetChangedFilesAsync(worktree.Id, worktree.Path, worktree.IsRealPath, cancellationToken).ConfigureAwait(false);
        if (changes.Count > 0)
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title,
                $"'{worktree.Name}'에 커밋하지 않은 변경 {changes.Count}개가 있어 정리하지 않았습니다. 커밋하거나 되돌린 뒤 다시 닫아 주세요.");
        }

        var branch = string.IsNullOrWhiteSpace(worktree.BranchName) ? "(브랜치 없음)" : worktree.BranchName;
        var notInMain = await _git.GetCommitsNotInMainAsync(worktree.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (notInMain is not { } diff)
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title,
                $"main / master 브랜치를 찾지 못해 '{branch}'를 비교할 수 없습니다. 정리하지 않았습니다.");
        }

        if (diff.Count > 0)
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title,
                $"브랜치 '{branch}'가 {diff.BaseBranch}와 다릅니다 ({diff.BaseBranch}에 없는 커밋 {diff.Count}개). " +
                "병합하거나 확인한 뒤 다시 닫아 주세요. 정리하지 않았습니다.");
        }

        return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, true, title,
            $"'{worktree.Name}'은(는) {diff.BaseBranch}와 같습니다. 폴더 {worktree.Path}와 브랜치 '{branch}'를 삭제합니다.");
    }

    public static WorkspaceCleanupCheck CheckProject(ProjectModel project, int registeredWorktreeCount)
    {
        var title = $"작업공간 '{project.Name}' 제거";
        if (registeredWorktreeCount > 0)
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.ForgetProject, false, title,
                $"'{project.Name}'에 워크트리 {registeredWorktreeCount}개가 등록되어 있어 목록에서 제거하지 않았습니다.");
        }

        return new WorkspaceCleanupCheck(WorkspaceCleanupKind.ForgetProject, true, title,
            $"'{project.Name}'의 카드를 모두 닫았습니다. 작업공간 목록에서 제거할까요?\n\n" +
            $"폴더와 파일은 그대로 둡니다: {project.RootPath}");
    }

    /// <summary>
    /// Removes the worktree on disk (never forced) and its branch when main/master already has all of its
    /// commits (otherwise only when git considers it merged). State is not touched.
    /// </summary>
    public async Task<WorkspaceCleanupResult> RemoveWorktreeAsync(
        WorktreeModel worktree,
        ProjectModel project,
        CancellationToken cancellationToken = default)
    {
        if (IsMainCheckout(worktree, project))
        {
            return new WorkspaceCleanupResult(false, "main 저장소는 정리하지 않습니다.");
        }

        // Compared before the folder goes: the branch's own commits are read in the worktree.
        var branchInMain = worktree.IsRealPath && Directory.Exists(worktree.Path) &&
                           await _git.GetCommitsNotInMainAsync(worktree.Path, cancellationToken: cancellationToken).ConfigureAwait(false) is { Count: 0 };

        if (worktree.IsRealPath && Directory.Exists(worktree.Path))
        {
            // Daemon shells (detached, or kept by another window) keep the folder as their cwd: end them first.
            await EndDaemonSessionsInAsync(worktree.Path).ConfigureAwait(false);

            // ConPTY children may still hold the directory for a moment after the last card closed.
            GitOperationResult result = new(false, string.Empty);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                result = await _git.RemoveWorktreeAsync(project.RootPath, worktree.Path, force: false, cancellationToken).ConfigureAwait(false);
                if (result.Succeeded || !Directory.Exists(worktree.Path))
                {
                    break;
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }

            if (!result.Succeeded && Directory.Exists(worktree.Path))
            {
                return new WorkspaceCleanupResult(false, $"워크트리 '{worktree.Name}'를 삭제하지 못했습니다: {result.Message}");
            }
        }

        var branchDeleted = false;
        if (!string.IsNullOrWhiteSpace(worktree.BranchName))
        {
            // Every commit is in main/master: safe to force (`-d` alone would also check the main checkout's
            // current branch, which may be something else). Otherwise `-d` keeps unmerged branches.
            var branchResult = await _git.DeleteLocalBranchAsync(project.RootPath, worktree.BranchName, force: branchInMain, cancellationToken).ConfigureAwait(false);
            branchDeleted = branchResult.Succeeded;
        }

        var message = branchDeleted
            ? $"워크트리 '{worktree.Name}'의 폴더와 브랜치 '{worktree.BranchName}'를 삭제했습니다."
            : $"워크트리 '{worktree.Name}'를 정리했습니다. 브랜치 '{worktree.BranchName}'는 병합되지 않아 남겨 두었습니다.";
        return new WorkspaceCleanupResult(true, message, branchDeleted);
    }

    /// <summary>
    /// Ends every terminal-daemon session whose working directory is <paramref name="directory"/> or inside it,
    /// so no shell holds the folder when it is deleted. Returns how many were ended. Best effort: no daemon, no-op.
    /// </summary>
    public static async Task<int> EndDaemonSessionsInAsync(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return 0;
        }

        try
        {
            var root = Path.GetFullPath(directory.Trim()).TrimEnd('\\', '/');
            var sessions = await GroveTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false);
            var ended = 0;
            foreach (var s in sessions)
            {
                if (string.IsNullOrWhiteSpace(s.WorkingDirectory))
                {
                    continue;
                }

                var cwd = Path.GetFullPath(s.WorkingDirectory.Trim()).TrimEnd('\\', '/');
                var inside = string.Equals(cwd, root, StringComparison.OrdinalIgnoreCase) ||
                             cwd.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (inside && await GroveTerminalDaemonClient.KillSessionAsync(s.SessionKey).ConfigureAwait(false))
                {
                    ended++;
                }
            }

            if (ended > 0)
            {
                await Task.Delay(300).ConfigureAwait(false); // let the killed shells let go of the folder
            }

            return ended;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// The workspace still has a terminal open (an app tab or a TUI card, agent or plain shell) or an agent
    /// running there. Sessions in <paramref name="endingSessionKeys"/> are being closed right now and don't count.
    /// </summary>
    public static bool IsWorkspaceInUse(
        IEnumerable<DaemonSessionInfo> sessions,
        string boardKey,
        IReadOnlyCollection<ProjectModel> projects,
        IReadOnlyCollection<WorktreeModel> worktrees,
        IReadOnlyCollection<string>? endingSessionKeys = null) =>
        sessions.Any(s =>
            s.IsRunning &&
            (endingSessionKeys is null || !endingSessionKeys.Contains(s.SessionKey, StringComparer.OrdinalIgnoreCase)) &&
            (s.ClientCount > 0 || !string.IsNullOrWhiteSpace(s.ActiveAgent)) &&
            string.Equals(AgentActivityBoard.ResolveBoardKeyForDirectory(s.WorkingDirectory, projects, worktrees), boardKey, StringComparison.OrdinalIgnoreCase));
}
