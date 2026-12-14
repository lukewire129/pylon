namespace Pylon.Core.Plugins.WorktreeHygiene;

public enum WorktreeHygieneRemovalKind
{
    Removed,
    Cancelled,
    Refused,
    Failed
}

public sealed record WorktreeHygieneRemovalResult(
    WorktreeHygieneRemovalKind Kind,
    string Message,
    string? RegisteredWorktreeId = null,
    bool BranchDeleted = false)
{
    public bool Succeeded => Kind == WorktreeHygieneRemovalKind.Removed;
}

public interface IWorktreeHygieneCatalog
{
    Task<IReadOnlyList<WorktreeHygieneSnapshot>> LoadAsync(CancellationToken cancellationToken);
}

public sealed class WorktreeHygieneCatalog : IWorktreeHygieneCatalog
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<WorktreeHygieneSnapshot>>> _load;

    public WorktreeHygieneCatalog(Func<CancellationToken, Task<IReadOnlyList<WorktreeHygieneSnapshot>>> load)
    {
        _load = load;
    }

    public Task<IReadOnlyList<WorktreeHygieneSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
        _load(cancellationToken);
}

/// <summary>
/// Deletes one worktree the card named by id. The page's other fields are ignored.
/// The list is read again after the person answers, and git is read again after that.
/// A main checkout, an open or running agent, uncommitted files, and unpushed commits are refused here
/// even when the summary that filled the card said otherwise.
/// </summary>
public static class WorktreeHygieneRemoval
{
    /// <summary>
    /// <paramref name="confirm"/> returns true for Yes, false for No, and null when no dialog can be shown.
    /// Null and false both leave the worktree in place.
    /// </summary>
    public static async Task<WorktreeHygieneRemovalResult> TryRemoveAsync(
        IWorktreeHygieneCatalog catalog,
        string? worktreeId,
        Func<WorktreeHygienePrompt, bool?> confirm,
        CancellationToken cancellationToken = default)
    {
        if (!WorktreeHygieneRules.IsId(worktreeId))
        {
            return Refuse("어떤 워크트리인지 알 수 없습니다.");
        }

        // Stay on the caller's context until the dialog returns. The WPF window calls this on the UI thread,
        // and MessageBox has to be shown there. Git work after the answer does not.
        var before = await FindAsync(catalog, worktreeId!, cancellationToken);
        if (before is null)
        {
            return Refuse("그 워크트리를 찾지 못했습니다. 목록이 갱신되었을 수 있습니다.");
        }

        var beforeVerdict = WorktreeHygieneRules.Decide(before);
        if (!beforeVerdict.CanAct)
        {
            return Refuse(BlockedMessage(beforeVerdict));
        }

        var answer = confirm(WorktreeHygieneRules.BuildPrompt(before, beforeVerdict));
        if (answer is null)
        {
            return Refuse("확인 창을 열 수 없어 삭제하지 않았습니다.");
        }

        if (answer == false)
        {
            return new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Cancelled,
                "삭제를 취소했습니다. 워크트리는 그대로입니다.");
        }

        var after = await FindAsync(catalog, worktreeId!, cancellationToken).ConfigureAwait(false);
        if (after is null || !SamePlace(before, after))
        {
            return Refuse("확인하는 동안 워크트리가 바뀌어 삭제하지 않았습니다.");
        }

        var afterVerdict = WorktreeHygieneRules.Decide(after);
        if (afterVerdict.Action != beforeVerdict.Action)
        {
            return Refuse("확인하는 동안 상태가 바뀌어 삭제하지 않았습니다. " + ReasonSuffix(afterVerdict));
        }

        if (after.Unlisted)
        {
            return await RemoveUnlistedAsync(after, cancellationToken).ConfigureAwait(false);
        }

        var project = new WorktreeHygieneProject(after.ProjectId, after.ProjectName, after.RepositoryPath);
        var live = await WorktreeHygieneScanner.InspectAsync(
            project,
            after.WorktreePath,
            after.IsOpen,
            after.IsRunning,
            after.RegisteredWorktreeId,
            after.SizeBytes,
            after.SizeMeasuredAt,
            cancellationToken).ConfigureAwait(false);
        if (live is null)
        {
            return Refuse("확인하는 동안 워크트리를 다시 찾지 못해 삭제하지 않았습니다.");
        }

        if (WorktreeHygieneRules.IsMainCheckout(live))
        {
            return Refuse("메인 워크트리는 삭제하지 않습니다.");
        }

        if (live.IsOpen || live.IsRunning)
        {
            return Refuse("열려 있거나 실행 중인 에이전트의 워크트리는 삭제하지 않습니다.");
        }

        if (live.Locked)
        {
            return Refuse("잠긴 워크트리는 삭제하지 않습니다.");
        }

        var liveVerdict = WorktreeHygieneRules.Decide(live);
        if (liveVerdict.Action != beforeVerdict.Action)
        {
            return Refuse("확인하는 동안 Git 상태가 바뀌어 삭제하지 않았습니다. " + ReasonSuffix(liveVerdict));
        }

        if (liveVerdict.Action == WorktreeHygieneActions.Remove &&
            (live.UncommittedCount is null or > 0 || live.UnpushedCount is null or > 0 || !live.MergeKnown || !live.Merged))
        {
            return Refuse("커밋하지 않은 변경이나 푸시하지 않은 커밋이 있어 삭제하지 않았습니다.");
        }

        var removed = await WorktreeHygieneGit.RemoveWorktreeAsync(live.RepositoryPath, live.WorktreePath, cancellationToken).ConfigureAwait(false);
        if (!removed.Ok || await StillListedAsync(live, cancellationToken).ConfigureAwait(false))
        {
            return new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Failed,
                "워크트리를 삭제하지 못했습니다. 폴더는 그대로 두었습니다.");
        }

        if (Directory.Exists(live.WorktreePath))
        {
            return new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Failed,
                "워크트리 등록은 지웠지만 폴더가 남아 있습니다. 브랜치는 삭제하지 않았습니다.");
        }

        var branchDeleted = false;
        if (WorktreeHygieneRules.MayDeleteBranch(live))
        {
            var deleted = await WorktreeHygieneGit.DeleteMergedBranchAsync(live.RepositoryPath, live.Branch, live.HeadSha, cancellationToken).ConfigureAwait(false);
            branchDeleted = deleted.Ok;
        }

        var message = liveVerdict.Action == WorktreeHygieneActions.Prune
            ? branchDeleted
                ? $"워크트리 '{live.Branch}'의 등록과 브랜치를 정리했습니다."
                : $"워크트리 '{live.Branch}'의 등록만 정리했습니다. 브랜치는 남겨 두었습니다."
            : branchDeleted
                ? $"워크트리 '{live.Branch}'의 폴더와 브랜치를 삭제했습니다."
                : $"워크트리 '{live.Branch}' 폴더를 삭제했습니다. 브랜치 '{live.Branch}'는 남겨 두었습니다.";
        return new WorktreeHygieneRemovalResult(WorktreeHygieneRemovalKind.Removed, message, live.RegisteredWorktreeId, branchDeleted);
    }

    /// <summary>
    /// Git no longer lists this worktree, so there is nothing for git to remove. Deletes the leftover folder
    /// when there is one; the caller then forgets Pylon's entry. The branch is not touched.
    /// </summary>
    private static async Task<WorktreeHygieneRemovalResult> RemoveUnlistedAsync(
        WorktreeHygieneSnapshot target,
        CancellationToken cancellationToken)
    {
        if (target.IsOpen || target.IsRunning)
        {
            return Refuse("열려 있거나 실행 중인 에이전트의 워크트리는 삭제하지 않습니다.");
        }

        var records = await WorktreeHygieneGit.ListAsync(target.RepositoryPath, cancellationToken).ConfigureAwait(false);
        if (records is null)
        {
            return Refuse("Git 워크트리 목록을 읽지 못해 정리하지 않았습니다.");
        }

        if (records.Any(record => WorkspacePathSame(record.Path, target.WorktreePath)))
        {
            return Refuse("확인하는 동안 Git이 이 워크트리를 다시 등록해 정리하지 않았습니다.");
        }

        // The folder must not hold the repository or a worktree git still knows.
        if (Pylon.Core.Domain.WorkspacePath.IsSameOrUnder(target.RepositoryPath, target.WorktreePath) ||
            records.Any(record => Pylon.Core.Domain.WorkspacePath.IsSameOrUnder(record.Path, target.WorktreePath)))
        {
            return Refuse("이 폴더 안에 다른 워크트리나 저장소가 있어 정리하지 않았습니다.");
        }

        var folderDeleted = false;
        if (Directory.Exists(target.WorktreePath))
        {
            // A worktree keeps a .git file. A .git directory means someone made this folder a repository of its own.
            if (Directory.Exists(Path.Combine(target.WorktreePath, ".git")))
            {
                return Refuse("이 폴더는 독립된 Git 저장소라 지우지 않았습니다.");
            }

            if (!TryDeleteFolder(target.WorktreePath))
            {
                return new WorktreeHygieneRemovalResult(
                    WorktreeHygieneRemovalKind.Failed,
                    "남은 폴더를 다 지우지 못했습니다. Pylon 목록은 그대로 두었습니다.");
            }

            folderDeleted = true;
        }

        return new WorktreeHygieneRemovalResult(
            WorktreeHygieneRemovalKind.Removed,
            folderDeleted
                ? $"Git 목록에 없던 워크트리 '{target.Branch}'의 남은 폴더를 지우고 Pylon 목록에서 정리했습니다."
                : $"Git 목록에 없던 워크트리 '{target.Branch}'를 Pylon 목록에서 정리했습니다.",
            target.RegisteredWorktreeId);
    }

    private static bool TryDeleteFolder(string path)
    {
        try
        {
            DeleteTree(new DirectoryInfo(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Reported through the Directory.Exists check below.
        }

        return !Directory.Exists(path);
    }

    // Links are removed as links: a junction to a shared node_modules must not take its target with it.
    // Read-only is cleared first, because git writes its object files read-only.
    private static void DeleteTree(DirectoryInfo directory)
    {
        if (!IsLink(directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child)
                {
                    DeleteTree(child);
                }
                else
                {
                    entry.Attributes = FileAttributes.Normal;
                    entry.Delete();
                }
            }
        }

        directory.Attributes &= ~FileAttributes.ReadOnly;
        directory.Delete();
    }

    private static bool IsLink(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null;

    private static async Task<bool> StillListedAsync(WorktreeHygieneSnapshot live, CancellationToken cancellationToken)
    {
        var records = await WorktreeHygieneGit.ListAsync(live.RepositoryPath, cancellationToken).ConfigureAwait(false);
        // A failed listing is treated as "still there": the branch is left alone until a later pass can see the folder is gone.
        if (records is null)
        {
            return true;
        }

        return records.Any(record => WorkspacePathSame(record.Path, live.WorktreePath));
    }

    private static bool WorkspacePathSame(string left, string right) =>
        Pylon.Core.Domain.WorkspacePath.IsSame(left, right);

    private static async Task<WorktreeHygieneSnapshot?> FindAsync(
        IWorktreeHygieneCatalog catalog,
        string worktreeId,
        CancellationToken cancellationToken)
    {
        var snapshots = await catalog.LoadAsync(cancellationToken);
        return snapshots.FirstOrDefault(snapshot => string.Equals(snapshot.Id, worktreeId, StringComparison.Ordinal));
    }

    private static bool SamePlace(WorktreeHygieneSnapshot before, WorktreeHygieneSnapshot after) =>
        WorkspacePathSame(before.RepositoryPath, after.RepositoryPath) &&
        WorkspacePathSame(before.WorktreePath, after.WorktreePath);

    private static WorktreeHygieneRemovalResult Refuse(string message) =>
        new(WorktreeHygieneRemovalKind.Refused, message);

    private static string BlockedMessage(WorktreeHygieneVerdict verdict)
    {
        var why = ReasonSuffix(verdict);
        return string.IsNullOrWhiteSpace(why)
            ? "이 워크트리는 정리 대상이 아닙니다."
            : "이 워크트리는 정리 대상이 아닙니다. " + why;
    }

    private static string ReasonSuffix(WorktreeHygieneVerdict verdict) =>
        string.Join(", ", verdict.Reasons.Select(WorktreeHygieneRules.ReasonText));
}
