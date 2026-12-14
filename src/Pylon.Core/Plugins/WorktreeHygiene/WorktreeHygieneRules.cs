using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;

namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>
/// What the card may suggest, and what the core will still refuse at delete time.
/// The plugin never decides this. It only displays the grade the core already wrote.
/// </summary>
public static class WorktreeHygieneGrades
{
    public const string Safe = "safe";
    public const string Caution = "caution";
    public const string Blocked = "blocked";
}

public static class WorktreeHygieneActions
{
    /// <summary>Delete the worktree folder and, when git agrees, its merged branch.</summary>
    public const string Remove = "remove";

    /// <summary>The folder is already gone. Drop git's worktree registration. The branch stays unless it is merged and has nothing unpushed.</summary>
    public const string Prune = "prune";

    public const string None = "none";
}

/// <summary>Stable reason codes. The card translates them; the summary does not carry prose that could hide a path.</summary>
public static class WorktreeHygieneReasons
{
    public const string Main = "main";
    public const string Locked = "locked";
    public const string Running = "running";
    public const string Open = "open";
    public const string Missing = "missing";
    public const string UnknownStatus = "unknown-status";
    public const string Dirty = "dirty";
    public const string Unpushed = "unpushed";
    public const string UnknownBase = "unknown-base";
    public const string Unmerged = "unmerged";

    /// <summary>Pylon still lists the worktree, but git's worktree list no longer has it.</summary>
    public const string Unlisted = "unlisted";

    public static readonly IReadOnlyList<string> All =
    [
        Main, Locked, Running, Open, Missing, UnknownStatus, Dirty, Unpushed, UnknownBase, Unmerged, Unlisted
    ];
}

/// <summary>
/// One worktree as the scanner saw it. Paths stay in this process. They are not part of the summary
/// written for the plugin, because a path usually contains the account name.
/// </summary>
public sealed record WorktreeHygieneSnapshot(
    string Id,
    string ProjectId,
    string ProjectName,
    string RepositoryPath,
    string WorktreePath,
    string? RegisteredWorktreeId,
    string Branch,
    string? BranchRef,
    string? HeadSha,
    bool IsMain,
    bool FolderExists,
    bool Locked,
    int? UncommittedCount,
    int? UnpushedCount,
    bool Merged,
    bool MergeKnown,
    string? BaseBranch,
    bool IsOpen,
    bool IsRunning,
    long? SizeBytes,
    DateTimeOffset? SizeMeasuredAt,
    DateTimeOffset? LastActivityAt,
    // Git no longer lists this worktree (removed or pruned outside Pylon); only Pylon's own entry is left.
    // Git facts above are not meaningful for such a row.
    bool Unlisted = false);

public sealed record WorktreeHygieneVerdict(string Grade, string Action, IReadOnlyList<string> Reasons)
{
    public bool CanAct => Action is WorktreeHygieneActions.Remove or WorktreeHygieneActions.Prune;
}

/// <summary>
/// The yes/no question shown before anything is deleted.
/// <see cref="DefaultIsYes"/> is false: the dialog's default button is No, so Enter does not delete.
/// </summary>
public sealed record WorktreeHygienePrompt(string Title, string Message)
{
    public bool DefaultIsYes => false;
}

/// <summary>
/// Pure classification. No git, no disk walk, no UI.
/// Open questions this settles, on the safe side:
/// merge is "every commit is already in the local default branch", not a pull-request lookup;
/// a missing folder may only lose its git registration, and an unmerged branch is kept;
/// partial deletion (node_modules only) is not a grade here.
/// </summary>
public static partial class WorktreeHygieneRules
{
    public const int IdHexLength = 20;

    [GeneratedRegex("^wt_[0-9a-f]{20}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    /// <summary>Hash of the normalized folder. The id is not a path and not a Pylon worktree id.</summary>
    public static string IdFor(string worktreePath)
    {
        var normalized = WorkspacePath.Normalize(worktreePath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        return "wt_" + hash[..IdHexLength];
    }

    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    public static bool IsMainCheckout(WorktreeHygieneSnapshot snapshot) =>
        snapshot.IsMain || WorkspacePath.IsSame(snapshot.WorktreePath, snapshot.RepositoryPath);

    public static WorktreeHygieneVerdict Decide(WorktreeHygieneSnapshot snapshot)
    {
        if (snapshot.Unlisted)
        {
            return DecideUnlisted(snapshot);
        }

        var reasons = new List<string>();
        if (IsMainCheckout(snapshot))
        {
            reasons.Add(WorktreeHygieneReasons.Main);
        }

        if (snapshot.Locked)
        {
            reasons.Add(WorktreeHygieneReasons.Locked);
        }

        if (snapshot.IsRunning)
        {
            reasons.Add(WorktreeHygieneReasons.Running);
        }

        if (snapshot.IsOpen)
        {
            reasons.Add(WorktreeHygieneReasons.Open);
        }

        if (!snapshot.FolderExists)
        {
            reasons.Add(WorktreeHygieneReasons.Missing);
        }

        if (snapshot.UncommittedCount is null)
        {
            reasons.Add(WorktreeHygieneReasons.UnknownStatus);
        }
        else if (snapshot.UncommittedCount > 0)
        {
            reasons.Add(WorktreeHygieneReasons.Dirty);
        }

        // Null means we could not prove the commits are on a remote or on the default branch.
        if (snapshot.UnpushedCount is null || snapshot.UnpushedCount > 0)
        {
            reasons.Add(WorktreeHygieneReasons.Unpushed);
        }

        if (!snapshot.MergeKnown)
        {
            reasons.Add(WorktreeHygieneReasons.UnknownBase);
        }
        else if (!snapshot.Merged)
        {
            reasons.Add(WorktreeHygieneReasons.Unmerged);
        }

        var protectedWorktree = IsMainCheckout(snapshot) || snapshot.Locked || snapshot.IsOpen || snapshot.IsRunning;
        var statusUnknown = snapshot.UncommittedCount is null;
        var dirty = snapshot.UncommittedCount > 0;
        var wouldLoseCommits = snapshot.UnpushedCount is null || snapshot.UnpushedCount > 0 || !snapshot.MergeKnown || !snapshot.Merged;

        string action;
        if (protectedWorktree || statusUnknown || dirty)
        {
            action = WorktreeHygieneActions.None;
        }
        else if (!snapshot.FolderExists)
        {
            // The files are already gone. Dropping the stale registration does not delete the branch.
            action = WorktreeHygieneActions.Prune;
        }
        else if (wouldLoseCommits)
        {
            action = WorktreeHygieneActions.None;
        }
        else
        {
            action = WorktreeHygieneActions.Remove;
        }

        var grade = protectedWorktree || statusUnknown || dirty
            ? WorktreeHygieneGrades.Blocked
            : action == WorktreeHygieneActions.Remove
                ? WorktreeHygieneGrades.Safe
                : WorktreeHygieneGrades.Caution;

        return new WorktreeHygieneVerdict(grade, action, reasons);
    }

    // Git has nothing to say about this folder any more, so there is no commit to lose through git.
    // What is left is Pylon's entry and, sometimes, a leftover folder; the person is asked before either goes.
    private static WorktreeHygieneVerdict DecideUnlisted(WorktreeHygieneSnapshot snapshot)
    {
        var reasons = new List<string>();
        if (IsMainCheckout(snapshot))
        {
            reasons.Add(WorktreeHygieneReasons.Main);
        }

        if (snapshot.IsRunning)
        {
            reasons.Add(WorktreeHygieneReasons.Running);
        }

        if (snapshot.IsOpen)
        {
            reasons.Add(WorktreeHygieneReasons.Open);
        }

        if (!snapshot.FolderExists)
        {
            reasons.Add(WorktreeHygieneReasons.Missing);
        }

        reasons.Add(WorktreeHygieneReasons.Unlisted);

        var inUse = IsMainCheckout(snapshot) || snapshot.IsOpen || snapshot.IsRunning;
        return inUse
            ? new WorktreeHygieneVerdict(WorktreeHygieneGrades.Blocked, WorktreeHygieneActions.None, reasons)
            : new WorktreeHygieneVerdict(WorktreeHygieneGrades.Caution, WorktreeHygieneActions.Prune, reasons);
    }

    /// <summary>True only when the branch ref is an ordinary local branch we are willing to pass to <c>git branch -d</c>.</summary>
    public static bool MayDeleteBranch(WorktreeHygieneSnapshot snapshot)
    {
        if (snapshot.UnpushedCount is not 0 || !snapshot.MergeKnown || !snapshot.Merged)
        {
            return false;
        }

        if (string.IsNullOrEmpty(snapshot.BranchRef) ||
            !snapshot.BranchRef.StartsWith("refs/heads/", StringComparison.Ordinal))
        {
            return false;
        }

        var name = snapshot.BranchRef["refs/heads/".Length..];
        if (!string.Equals(name, snapshot.Branch, StringComparison.Ordinal))
        {
            return false;
        }

        // The default branch is never an acceptable delete target, even when a snapshot says it is merged into itself.
        return !IsProtectedBranchName(name);
    }

    public static bool IsProtectedBranchName(string? name) =>
        string.Equals(name, "main", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "master", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "HEAD", StringComparison.OrdinalIgnoreCase);

    public static WorktreeHygienePrompt BuildPrompt(WorktreeHygieneSnapshot snapshot, WorktreeHygieneVerdict verdict)
    {
        var branch = string.IsNullOrWhiteSpace(snapshot.Branch) ? "HEAD" : snapshot.Branch;
        var title = "워크트리 정리";
        if (snapshot.Unlisted)
        {
            var folder = !snapshot.FolderExists
                ? "폴더는 이미 없습니다. Pylon 목록에서만 지웁니다."
                : snapshot.SizeBytes == 0
                    ? "남아 있는 빈 폴더를 지우고 Pylon 목록에서도 지웁니다."
                    : $"남아 있는 폴더({FormatBytes(snapshot.SizeBytes)})를 통째로 삭제하고 Pylon 목록에서도 지웁니다.\n" +
                      "Git이 더 이상 관리하지 않는 폴더라, 안에 있는 파일은 되돌릴 수 없습니다.";
            return new WorktreeHygienePrompt(title,
                $"'{branch}' 워크트리 ({snapshot.ProjectName})는 Git 워크트리 목록에 없고 Pylon에만 남아 있습니다.\n\n" +
                $"경로: {snapshot.WorktreePath}\n\n" +
                folder + "\n" +
                $"브랜치 '{branch}'는 건드리지 않습니다.\n\n" +
                "아니오를 누르면 아무것도 지우지 않습니다.\n" +
                "정리할까요?");
        }

        if (verdict.Action == WorktreeHygieneActions.Prune)
        {
            var keepBranch = MayDeleteBranch(snapshot)
                ? $"병합된 브랜치 '{branch}'도 삭제합니다."
                : $"브랜치 '{branch}'는 남겨 둡니다.";
            return new WorktreeHygienePrompt(title,
                $"'{branch}' 워크트리 ({snapshot.ProjectName})의 폴더는 이미 없습니다.\n\n" +
                $"Git이 기억하는 등록만 제거합니다. {keepBranch}\n" +
                $"경로: {snapshot.WorktreePath}\n\n" +
                "아니오를 누르면 등록도 그대로 둡니다.\n" +
                "등록만 정리할까요?");
        }

        var size = FormatBytes(snapshot.SizeBytes);
        var when = snapshot.LastActivityAt is { } at
            ? at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "알 수 없음";
        var baseName = string.IsNullOrWhiteSpace(snapshot.BaseBranch) ? "기본 브랜치" : snapshot.BaseBranch;
        return new WorktreeHygienePrompt(title,
            $"'{branch}' 워크트리 ({snapshot.ProjectName})를 삭제합니다.\n\n" +
            $"경로: {snapshot.WorktreePath}\n" +
            $"크기: {size}\n" +
            $"마지막 커밋: {when}\n\n" +
            $"이 브랜치는 {baseName}에 들어 있는 커밋만 가리키고, 커밋하지 않은 변경과 푸시하지 않은 커밋이 없습니다. " +
            $"폴더와 브랜치 '{branch}'를 함께 삭제합니다.\n\n" +
            "되돌릴 수 없습니다. 아니오를 누르면 아무것도 지우지 않습니다.\n" +
            "삭제할까요?");
    }

    public static string ReasonText(string code) => code switch
    {
        WorktreeHygieneReasons.Main => "메인 워크트리",
        WorktreeHygieneReasons.Locked => "잠긴 워크트리",
        WorktreeHygieneReasons.Running => "에이전트 실행 중",
        WorktreeHygieneReasons.Open => "열려 있는 작업",
        WorktreeHygieneReasons.Missing => "폴더 없음",
        WorktreeHygieneReasons.UnknownStatus => "변경 여부를 확인하지 못함",
        WorktreeHygieneReasons.Dirty => "커밋하지 않은 변경",
        WorktreeHygieneReasons.Unpushed => "푸시하지 않은 커밋",
        WorktreeHygieneReasons.UnknownBase => "기준 브랜치를 찾지 못함",
        WorktreeHygieneReasons.Unmerged => "기본 브랜치에 병합되지 않음",
        WorktreeHygieneReasons.Unlisted => "Git 목록에 없음",
        _ => "확인이 더 필요함"
    };

    public static string FormatBytes(long? bytes)
    {
        if (bytes is null)
        {
            return "크기 미측정";
        }

        var value = bytes.Value;
        if (value < 1024)
        {
            return value.ToString(CultureInfo.InvariantCulture) + " B";
        }

        if (value < 1024 * 1024)
        {
            return (value / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        }

        if (value < 1024L * 1024 * 1024)
        {
            return (value / (1024d * 1024d)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
        }

        return (value / (1024d * 1024d * 1024d)).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
    }
}
