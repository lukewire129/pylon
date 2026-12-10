using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

/// <summary>What closing the last card of a workspace may offer to clean up.</summary>
public enum WorkspaceCleanupKind
{
    /// <summary>A git worktree other than the main checkout: folder removed, branch deleted only if merged.</summary>
    RemoveWorktree,

    /// <summary>The main repository: only dropped from Grove's list, files untouched.</summary>
    ForgetProject
}

public sealed record WorkspaceCleanupCheck(
    WorkspaceCleanupKind Kind,
    bool CanProceed,
    string Title,
    string Message);

public sealed record WorkspaceCleanupResult(bool Succeeded, string Message, bool BranchDeleted = false);

/// <summary>
/// Shared by the WPF app and the `grove` TUI so both apply the same safety rules:
/// never clean the main checkout, refuse while there are uncommitted changes or unpushed commits,
/// delete the branch only when git considers it merged (`git branch -d`).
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
        string.Equals(NormalizePath(worktree.Path), NormalizePath(project.RootPath), StringComparison.OrdinalIgnoreCase);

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

        var unpushed = await _git.GetUnpushedCommitCountAsync(worktree.Path, cancellationToken).ConfigureAwait(false);
        if (unpushed > 0)
        {
            return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, false, title,
                $"'{worktree.Name}'에 푸시하지 않은 커밋 {unpushed}개가 있어 정리하지 않았습니다. 푸시한 뒤 다시 닫아 주세요.");
        }

        var branch = string.IsNullOrWhiteSpace(worktree.BranchName) ? "(브랜치 없음)" : worktree.BranchName;
        return new WorkspaceCleanupCheck(WorkspaceCleanupKind.RemoveWorktree, true, title,
            $"'{worktree.Name}'의 카드를 모두 닫았습니다. 워크트리 폴더를 삭제할까요?\n\n" +
            $"폴더: {worktree.Path}\n브랜치: {branch} (main에 병합된 경우에만 함께 삭제)");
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

    /// <summary>Removes the worktree on disk (never forced) and deletes its branch if merged. State is not touched.</summary>
    public async Task<WorkspaceCleanupResult> RemoveWorktreeAsync(
        WorktreeModel worktree,
        ProjectModel project,
        CancellationToken cancellationToken = default)
    {
        if (IsMainCheckout(worktree, project))
        {
            return new WorkspaceCleanupResult(false, "main 저장소는 정리하지 않습니다.");
        }

        if (worktree.IsRealPath && Directory.Exists(worktree.Path))
        {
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
            // `git branch -d` refuses unmerged branches: exactly "delete only when merged".
            var branchResult = await _git.DeleteLocalBranchAsync(project.RootPath, worktree.BranchName, force: false, cancellationToken).ConfigureAwait(false);
            branchDeleted = branchResult.Succeeded;
        }

        var message = branchDeleted
            ? $"워크트리 '{worktree.Name}'와 병합된 브랜치 '{worktree.BranchName}'를 정리했습니다."
            : $"워크트리 '{worktree.Name}'를 정리했습니다. 브랜치 '{worktree.BranchName}'는 병합되지 않아 남겨 두었습니다.";
        return new WorkspaceCleanupResult(true, message, branchDeleted);
    }

    private static string NormalizePath(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
