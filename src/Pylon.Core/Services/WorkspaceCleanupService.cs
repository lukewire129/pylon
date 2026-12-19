using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Sidebar;

namespace Pylon.Core.Services;

/// <summary>What workspace cleanup may perform (explicitly for a worktree, or on closing the last card of a main project).</summary>
public enum WorkspaceCleanupKind
{
    /// <summary>A git worktree other than the main checkout: folder and branch removed when nothing would be lost.</summary>
    RemoveWorktree,

    /// <summary>The main repository: only dropped from Pylon's list, files untouched.</summary>
    ForgetProject
}

public sealed record WorkspaceCleanupCheck(
    WorkspaceCleanupKind Kind,
    bool CanProceed,
    string Title,
    string Message)
{
    /// <summary>
    /// Cleanup always asks the user to confirm before removing a worktree or dropping a project from the list.
    /// </summary>
    public bool AsksFirst => true;
}

public sealed record WorkspaceCleanupResult(bool Succeeded, string Message, bool BranchDeleted = false);

/// <summary>
/// Shared by the WPF app and the `pylon` TUI so both apply the same safety rules:
/// never clean a workspace still open somewhere, never the main checkout, refuse uncommitted changes
/// or detached commits main/master doesn't have. A named branch ahead of main/master may remove its
/// folder only while keeping the local branch untouched; merged branches are removed with the folder.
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
                $"'{worktree.Name}'에 커밋하지 않은 변경 {changes.Count}개가 있어 정리하지 않았습니다. 커밋하거나 되돌린 뒤 다시 시도해 주세요.");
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
            if (string.IsNullOrWhiteSpace(worktree.BranchName))
            {
                return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title,
                    $"현재 브랜치가 없고 {diff.BaseBranch}에 없는 커밋 {diff.Count}개가 있어 정리하지 않았습니다. " +
                    "브랜치를 만들거나 병합한 뒤 다시 시도해 주세요.");
            }

            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, true, title,
                $"브랜치 '{branch}'에 {diff.BaseBranch}에 없는 커밋 {diff.Count}개가 있습니다.\n\n" +
                $"폴더 {worktree.Path}만 삭제하고, 브랜치 '{branch}'는 메인 저장소에 남겨 둘까요?\n" +
                $"나중에 다시 쓰려면: git switch {branch}");
        }

        return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, true, title,
            $"'{worktree.Name}'은(는) {diff.BaseBranch}와 같습니다. 폴더 {worktree.Path}와 브랜치 '{branch}'를 삭제할까요?");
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
    /// Removes the worktree on disk (never forced), and deletes its branch only when main/master already
    /// has all of its commits. Unmerged branches are always left untouched (never passed to git branch -d,
    /// which would also delete a branch pushed to its own upstream). State is not touched.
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
        if (branchInMain && !string.IsNullOrWhiteSpace(worktree.BranchName))
        {
            // Every commit is in main/master: safe to force (`-d` alone would also check the main checkout's
            // current branch, which may be something else).
            var branchResult = await _git.DeleteLocalBranchAsync(project.RootPath, worktree.BranchName, force: true, cancellationToken).ConfigureAwait(false);
            branchDeleted = branchResult.Succeeded;
        }

        var message = branchDeleted
            ? $"워크트리 '{worktree.Name}'의 폴더와 브랜치 '{worktree.BranchName}'를 삭제했습니다."
            : !string.IsNullOrWhiteSpace(worktree.BranchName)
                ? $"워크트리 '{worktree.Name}' 폴더를 삭제했습니다. 브랜치 '{worktree.BranchName}'는 메인 저장소에 남겨 두었습니다."
                : $"워크트리 '{worktree.Name}' 폴더를 삭제했습니다.";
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
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false);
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
                if (inside && await PylonTerminalDaemonClient.KillSessionAsync(s.SessionKey).ConfigureAwait(false))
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
