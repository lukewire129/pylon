using System.Diagnostics;
using System.Text;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public enum GitRemoteHostKind
{
    None,
    GitHub,
    GitLab,
    Bitbucket,
    Unknown
}

public sealed record DiscoveredWorktree(string Path, string Branch);

public sealed record DiffPair(string OldContent, string NewContent, string StatusLabel);

public sealed record GitRemoteSyncStatus(int AheadCount, int BehindCount, bool HasUpstream)
{
    public static GitRemoteSyncStatus None { get; } = new(0, 0, false);
    public bool HasDifference => AheadCount > 0 || BehindCount > 0;
    public string CompactBadgeText
    {
        get
        {
            if (BehindCount > 0 && AheadCount > 0) return $"↓{BehindCount} ↑{AheadCount}";
            if (BehindCount > 0) return $"↓{BehindCount}";
            if (AheadCount > 0) return $"↑{AheadCount}";
            return string.Empty;
        }
    }
}

public sealed record GitRemoteInfo(string Name, string Url);

public interface IGitService
{
    Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(string worktreeId, string directoryPath, bool isRealPath, CancellationToken cancellationToken = default);
    Task<DiffPair> GetFileDiffContentsAsync(GitFileChange change, string rootPath, CancellationToken cancellationToken = default);
    Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default);
    Task<GitOperationResult> AddWorktreeAsync(
        string repositoryPath,
        string targetPath,
        string branchName,
        bool createNewBranch,
        string? baseBranch = null,
        CancellationToken cancellationToken = default);
    Task<GitOperationResult> CreateBranchAsync(
        string repositoryPath,
        string branchName,
        string? baseBranch = null,
        bool checkoutAfterCreate = true,
        CancellationToken cancellationToken = default);
    Task<string> GetDiffStatAsync(
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    Task<GitOperationResult> RemoveWorktreeAsync(
        string repositoryPath,
        string worktreePath,
        bool force = false,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "워크트리 제거가 지원되지 않습니다."));
    Task<GitOperationResult> DeleteLocalBranchAsync(
        string repositoryPath,
        string branchName,
        bool force = false,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "로컬 브랜치 삭제가 지원되지 않습니다."));
    Task<GitOperationResult> CommitAllAsync(
        string workingDirectory,
        string message,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "커밋이 지원되지 않습니다."));
    Task<GitOperationResult> CommitStagedAsync(
        string workingDirectory,
        string message,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "스테이징 커밋이 지원되지 않습니다."));
    Task<GitOperationResult> StageFileAsync(
        string workingDirectory,
        string relativePath,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "스테이징이 지원되지 않습니다."));
    Task<GitOperationResult> UnstageFileAsync(
        string workingDirectory,
        string relativePath,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "스테이징 해제가 지원되지 않습니다."));
    Task<GitOperationResult> StageAllAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "전체 스테이징이 지원되지 않습니다."));
    Task<GitOperationResult> UnstageAllAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "전체 스테이징 해제가 지원되지 않습니다."));
    Task<GitOperationResult> PushBranchAsync(
        string workingDirectory,
        string branchName,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "푸시가 지원되지 않습니다."));
    Task<GitOperationResult> PullBranchAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "풀이 지원되지 않습니다."));
    Task<GitRemoteSyncStatus> GetRemoteSyncStatusAsync(
        string workingDirectory,
        bool fetchFirst = false,
        CancellationToken cancellationToken = default) => Task.FromResult(GitRemoteSyncStatus.None);
    Task<GitOperationResult> MergeBranchIntoBaseAsync(
        string repositoryPath,
        string sourceBranch,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "머지가 지원되지 않습니다."));
    Task<string?> GetPullRequestCreateUrlAsync(
        string workingDirectory,
        string sourceBranch,
        string? targetBranch = null,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    Task<GitRemoteHostKind> DetectRemoteHostKindAsync(
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default) => Task.FromResult(GitRemoteHostKind.None);
    /// <summary>Remotes of the repository with their fetch URLs (empty when there are none or it is not a repository).</summary>
    Task<IReadOnlyList<GitRemoteInfo>> GetRemotesAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitRemoteInfo>>([]);
    /// <summary>
    /// `git fetch --no-tags &lt;remote&gt; &lt;refspec&gt;`: only adds objects and refs, never touches the working tree or the
    /// checked-out branch. Remote and refspec are validated; anything unusual is refused.
    /// </summary>
    Task<GitOperationResult> FetchRefAsync(
        string repositoryPath,
        string remote,
        string refspec,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "fetch가 지원되지 않습니다."));
    /// <summary>
    /// `git branch --set-upstream-to=&lt;remote&gt;/&lt;branch&gt; &lt;branch&gt;`: makes the local branch track the
    /// remote branch of the same name. Only writes branch configuration.
    /// </summary>
    Task<GitOperationResult> SetBranchUpstreamAsync(
        string workingDirectory,
        string branchName,
        string remote,
        CancellationToken cancellationToken = default) => Task.FromResult(new GitOperationResult(false, "원격 추적 설정이 지원되지 않습니다."));
    IReadOnlyList<string> DiscoverExternalReferencedGitRepos(string workingDirectory) => [];
    Task<int> GetUnpushedCommitCountAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default) => Task.FromResult(0);

    /// <summary>
    /// How many commits <paramref name="revision"/> has that main (or master) doesn't, with the base used;
    /// null when the repository has neither (then nothing can be compared).
    /// </summary>
    Task<(string BaseBranch, int Count)?> GetCommitsNotInMainAsync(
        string workingDirectory,
        string revision = "HEAD",
        CancellationToken cancellationToken = default) => Task.FromResult<(string, int)?>(null);

    /// <summary>The latest <paramref name="maxCount"/> commits reachable from HEAD, newest first.</summary>
    Task<IReadOnlyList<GitCommitInfo>> GetCommitHistoryAsync(
        string workingDirectory,
        int maxCount = 200,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommitInfo>>([]);

    /// <summary>The files <paramref name="hash"/> changed against its first parent.</summary>
    Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(
        string workingDirectory,
        string hash,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommitFile>>([]);

    /// <summary>A file before (first parent) and after <paramref name="hash"/>.</summary>
    Task<DiffPair> GetCommitFileDiffAsync(
        string workingDirectory,
        string hash,
        GitCommitFile file,
        CancellationToken cancellationToken = default) => Task.FromResult(new DiffPair(string.Empty, string.Empty, file.StatusCode));
}

public sealed class GitService : IGitService
{
    private const int GitReadTimeoutMs = 5000;
    private const int GitWriteTimeoutMs = 20000;
    private const int ProcessKillWaitTimeoutMs = 1500;

    public async Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
        {
            return "main";
        }

        var result = await RunGitAsync(directoryPath, ["branch", "--show-current"], GitReadTimeoutMs, cancellationToken);
        var branch = result.StdOut.Trim();
        return string.IsNullOrWhiteSpace(branch) ? "HEAD" : branch;
    }

    public async Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        var result = await RunGitAsync(
            directoryPath,
            ["rev-parse", "--is-inside-work-tree"],
            GitReadTimeoutMs,
            cancellationToken);

        return result.ExitCode == 0 &&
               string.Equals(result.StdOut.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return [];
        }

        var result = await RunGitAsync(
            directoryPath,
            ["for-each-ref", "--format=%(HEAD)%09%(refname)%09%(refname:short)%09%(symref)", "refs/heads", "refs/remotes"],
            GitReadTimeoutMs,
            cancellationToken);

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return [];
        }

        var branches = new List<GitBranchInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }

            var headMarker = parts[0].Trim();
            var fullRef = parts[1].Trim();
            var shortName = parts[2].Trim();
            var symRef = parts.Length >= 4 ? parts[3].Trim() : string.Empty;

            if (string.IsNullOrWhiteSpace(shortName))
            {
                continue;
            }

            var isRemote = fullRef.StartsWith("refs/remotes/", StringComparison.Ordinal);
            if (isRemote && (!string.IsNullOrWhiteSpace(symRef) || fullRef.EndsWith("/HEAD", StringComparison.Ordinal)))
            {
                continue;
            }

            var key = $"{(isRemote ? "R" : "L")}:{shortName}";
            if (!seen.Add(key))
            {
                continue;
            }

            var isCurrent = !isRemote && string.Equals(headMarker, "*", StringComparison.Ordinal);
            branches.Add(new GitBranchInfo(shortName, isCurrent, isRemote));
        }

        return branches
            .OrderByDescending(b => b.IsCurrent)
            .ThenBy(b => b.IsRemote)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<GitOperationResult> AddWorktreeAsync(
        string repositoryPath,
        string targetPath,
        string branchName,
        bool createNewBranch,
        string? baseBranch = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "프로젝트 폴더를 찾을 수 없습니다.");
        }

        if (!await IsGitRepositoryAsync(repositoryPath, cancellationToken))
        {
            return new GitOperationResult(false, "선택한 프로젝트 폴더가 Git 저장소가 아닙니다.");
        }

        if (!TryValidateBranchName(branchName, allowHead: false, out var normalizedBranch, out var branchError))
        {
            return new GitOperationResult(false, branchError);
        }

        string? normalizedBase = null;
        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            if (!TryValidateBranchName(baseBranch, allowHead: true, out var parsedBase, out var baseError))
            {
                return new GitOperationResult(false, baseError);
            }

            normalizedBase = parsedBase;
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return new GitOperationResult(false, "워크트리 생성 경로를 입력해 주세요.");
        }

        string fullTargetPath;
        try
        {
            fullTargetPath = Path.GetFullPath(targetPath.Trim());
        }
        catch (Exception ex)
        {
            return new GitOperationResult(false, $"유효하지 않은 워크트리 경로입니다: {ex.Message}");
        }

        if (File.Exists(fullTargetPath))
        {
            return new GitOperationResult(false, "대상 경로에 동일한 이름의 파일이 이미 존재합니다.");
        }

        if (Directory.Exists(fullTargetPath) && Directory.EnumerateFileSystemEntries(fullTargetPath).Any())
        {
            return new GitOperationResult(false, "대상 경로가 이미 존재하며 비어 있지 않습니다. 다른 경로를 선택해 주세요.");
        }

        try
        {
            var parentDirectory = Path.GetDirectoryName(fullTargetPath);
            if (!string.IsNullOrWhiteSpace(parentDirectory) && !Directory.Exists(parentDirectory))
            {
                Directory.CreateDirectory(parentDirectory);
            }
        }
        catch (Exception ex)
        {
            return new GitOperationResult(false, $"워크트리 상위 폴더를 생성하지 못했습니다: {ex.Message}");
        }

        var args = new List<string> { "worktree", "add" };
        if (createNewBranch)
        {
            args.Add("-b");
            args.Add(normalizedBranch);
            args.Add(fullTargetPath);
            if (!string.IsNullOrWhiteSpace(normalizedBase))
            {
                args.Add(normalizedBase);
            }
        }
        else
        {
            args.Add(fullTargetPath);
            args.Add(normalizedBranch);
        }

        var result = await RunGitAsync(repositoryPath, args, GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return new GitOperationResult(
                false,
                FormatGitFailureMessage("Git 워크트리를 생성하지 못했습니다", result.StdErr, result.StdOut));
        }

        return new GitOperationResult(
            true,
            $"워크트리({normalizedBranch})를 생성했습니다.",
            CreatedPath: fullTargetPath,
            BranchName: normalizedBranch);
    }

    public async Task<GitOperationResult> CreateBranchAsync(
        string repositoryPath,
        string branchName,
        string? baseBranch = null,
        bool checkoutAfterCreate = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "프로젝트 폴더를 찾을 수 없습니다.");
        }

        if (!await IsGitRepositoryAsync(repositoryPath, cancellationToken))
        {
            return new GitOperationResult(false, "선택한 프로젝트 폴더가 Git 저장소가 아닙니다.");
        }

        if (!TryValidateBranchName(branchName, allowHead: false, out var normalizedBranch, out var branchError))
        {
            return new GitOperationResult(false, branchError);
        }

        string? normalizedBase = null;
        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            if (!TryValidateBranchName(baseBranch, allowHead: true, out var parsedBase, out var baseError))
            {
                return new GitOperationResult(false, baseError);
            }

            normalizedBase = parsedBase;
        }

        var args = checkoutAfterCreate
            ? new List<string> { "checkout", "-b", normalizedBranch }
            : new List<string> { "branch", normalizedBranch };

        if (!string.IsNullOrWhiteSpace(normalizedBase))
        {
            args.Add(normalizedBase);
        }

        var result = await RunGitAsync(repositoryPath, args, GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return new GitOperationResult(
                false,
                FormatGitFailureMessage("Git 브랜치를 생성하지 못했습니다", result.StdErr, result.StdOut));
        }

        var fullRepoPath = Path.GetFullPath(repositoryPath.Trim());
        var successMessage = checkoutAfterCreate
            ? $"브랜치 '{normalizedBranch}'을(를) 생성하고 전환했습니다."
            : $"브랜치 '{normalizedBranch}'을(를) 생성했습니다.";

        return new GitOperationResult(
            true,
            successMessage,
            CreatedPath: fullRepoPath,
            BranchName: normalizedBranch);
    }

    public async Task<string> GetDiffStatAsync(
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default)
    {
        if (!isRealPath || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return string.Empty;
        }

        var diffResult = await RunGitAsync(directoryPath, ["diff", "--stat"], GitReadTimeoutMs, cancellationToken);
        var statusResult = await RunGitAsync(directoryPath, ["status", "--short"], GitReadTimeoutMs, cancellationToken);

        var sb = new StringBuilder();
        if (diffResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(diffResult.StdOut))
        {
            sb.AppendLine(diffResult.StdOut.Trim());
        }

        if (statusResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(statusResult.StdOut))
        {
            var statusLines = statusResult.StdOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r'))
                .Take(20)
                .ToList();
            if (statusLines.Count > 0)
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine("[git status]");
                foreach (var line in statusLines)
                {
                    sb.AppendLine(line);
                }
            }
        }

        return sb.ToString().Trim();
    }

    public async Task<GitOperationResult> RemoveWorktreeAsync(
        string repositoryPath,
        string worktreePath,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "프로젝트 저장소 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(worktreePath))
        {
            return new GitOperationResult(false, "제거할 워크트리 경로가 비어 있습니다.");
        }

        var normalizedRepo = Path.GetFullPath(repositoryPath.Trim()).TrimEnd('\\', '/');
        var normalizedWt = Path.GetFullPath(worktreePath.Trim()).TrimEnd('\\', '/');
        if (string.Equals(normalizedRepo, normalizedWt, StringComparison.OrdinalIgnoreCase))
        {
            return new GitOperationResult(false, "원본 프로젝트 루트 폴더는 워크트리로 제거할 수 없습니다.");
        }

        var args = force
            ? new List<string> { "worktree", "remove", "--force", normalizedWt }
            : new List<string> { "worktree", "remove", normalizedWt };

        var result = await RunGitAsync(normalizedRepo, args, GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            var combinedErr = $"{result.StdErr}\n{result.StdOut}";
            var isNotAWorkingTree = combinedErr.Contains("is not a working tree", StringComparison.OrdinalIgnoreCase);

            if (isNotAWorkingTree)
            {
                await RunGitAsync(normalizedRepo, ["worktree", "prune"], GitWriteTimeoutMs, cancellationToken);

                if (!Directory.Exists(normalizedWt))
                {
                    return new GitOperationResult(true, $"이미 제거된 워크트리 정리 완료: {normalizedWt}", CreatedPath: normalizedWt);
                }

                if (force)
                {
                    try
                    {
                        DeleteDirectoryForce(normalizedWt);
                        return new GitOperationResult(true, $"잔여 워크트리 폴더 정리 완료: {normalizedWt}", CreatedPath: normalizedWt);
                    }
                    catch (Exception ex)
                    {
                        return new GitOperationResult(false, $"잔여 폴더를 삭제하지 못했습니다: {ex.Message}");
                    }
                }
            }

            return new GitOperationResult(
                false,
                FormatGitFailureMessage("Git 워크트리를 제거하지 못했습니다", result.StdErr, result.StdOut));
        }

        return new GitOperationResult(true, $"워크트리 제거 완료: {normalizedWt}", CreatedPath: normalizedWt);
    }

    private static void DeleteDirectoryForce(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch
            {
                // Best-effort attribute reset for git read-only object files
            }
        }

        Directory.Delete(path, recursive: true);
    }

    public async Task<GitOperationResult> DeleteLocalBranchAsync(
        string repositoryPath,
        string branchName,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "프로젝트 저장소 폴더를 찾을 수 없습니다.");
        }

        var trimmedBranch = branchName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedBranch))
        {
            return new GitOperationResult(false, "삭제할 브랜치 이름이 비어 있습니다.");
        }

        if (string.Equals(trimmedBranch, "main", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedBranch, "master", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedBranch, "develop", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedBranch, "dev", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedBranch, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return new GitOperationResult(false, $"기본 보호 브랜치('{trimmedBranch}')는 삭제할 수 없습니다.");
        }

        var args = new List<string> { "branch", force ? "-D" : "-d", trimmedBranch };
        var result = await RunGitAsync(repositoryPath, args, GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return new GitOperationResult(
                false,
                FormatGitFailureMessage($"로컬 브랜치 '{trimmedBranch}'를 삭제하지 못했습니다", result.StdErr, result.StdOut));
        }

        return new GitOperationResult(true, $"로컬 브랜치 '{trimmedBranch}' 삭제 완료", BranchName: trimmedBranch);
    }

    public async Task<GitOperationResult> CommitAllAsync(
        string workingDirectory,
        string message,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return new GitOperationResult(false, "커밋 메시지를 입력해 주세요.");
        }

        var addResult = await RunGitAsync(workingDirectory, ["add", "-A"], GitWriteTimeoutMs, cancellationToken);
        if (addResult.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("변경 파일 스테이징 실패", addResult.StdErr, addResult.StdOut));
        }

        var commitResult = await RunGitAsync(workingDirectory, ["commit", "-m", message.Trim()], GitWriteTimeoutMs, cancellationToken);
        if (commitResult.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("커밋 실패", commitResult.StdErr, commitResult.StdOut));
        }

        return new GitOperationResult(true, $"커밋 완료: {message.Trim()}");
    }

    public async Task<GitOperationResult> CommitStagedAsync(
        string workingDirectory,
        string message,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return new GitOperationResult(false, "커밋 메시지를 입력해 주세요.");
        }

        var commitResult = await RunGitAsync(workingDirectory, ["commit", "-m", message.Trim()], GitWriteTimeoutMs, cancellationToken);
        if (commitResult.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("커밋 실패", commitResult.StdErr, commitResult.StdOut));
        }

        return new GitOperationResult(true, $"스테이징 커밋 완료: {message.Trim()}");
    }

    public async Task<GitOperationResult> StageFileAsync(
        string workingDirectory,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return new GitOperationResult(false, "스테이징할 파일 경로가 없습니다.");
        }

        var gitRel = relativePath.Replace('\\', '/');
        var result = await RunGitAsync(workingDirectory, ["add", "--", gitRel], GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("스테이징 실패", result.StdErr, result.StdOut));
        }

        return new GitOperationResult(true, $"스테이징 완료: {gitRel}");
    }

    public async Task<GitOperationResult> UnstageFileAsync(
        string workingDirectory,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return new GitOperationResult(false, "스테이징 해제할 파일 경로가 없습니다.");
        }

        var gitRel = relativePath.Replace('\\', '/');
        var result = await RunGitAsync(workingDirectory, ["restore", "--staged", "--", gitRel], GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            // Fallback for repositories without an initial HEAD commit
            result = await RunGitAsync(workingDirectory, ["rm", "--cached", "--", gitRel], GitWriteTimeoutMs, cancellationToken);
            if (result.ExitCode != 0)
            {
                return new GitOperationResult(false, FormatGitFailureMessage("스테이징 해제 실패", result.StdErr, result.StdOut));
            }
        }

        return new GitOperationResult(true, $"스테이징 해제 완료: {gitRel}");
    }

    public async Task<GitOperationResult> StageAllAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        var result = await RunGitAsync(workingDirectory, ["add", "-A"], GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("전체 스테이징 실패", result.StdErr, result.StdOut));
        }

        return new GitOperationResult(true, "모든 변경 파일을 스테이징했습니다.");
    }

    public async Task<GitOperationResult> UnstageAllAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        var result = await RunGitAsync(workingDirectory, ["restore", "--staged", "."], GitWriteTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            result = await RunGitAsync(workingDirectory, ["reset", "HEAD"], GitWriteTimeoutMs, cancellationToken);
            if (result.ExitCode != 0)
            {
                return new GitOperationResult(false, FormatGitFailureMessage("전체 스테이징 해제 실패", result.StdErr, result.StdOut));
            }
        }

        return new GitOperationResult(true, "모든 스테이징을 해제했습니다.");
    }

    public async Task<GitOperationResult> PushBranchAsync(
        string workingDirectory,
        string branchName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        var effectiveBranch = string.IsNullOrWhiteSpace(branchName)
            ? await GetCurrentBranchAsync(workingDirectory, cancellationToken)
            : branchName.Trim();

        var pushResult = await RunGitAsync(workingDirectory, ["push", "-u", "origin", effectiveBranch], GitWriteTimeoutMs, cancellationToken);
        if (pushResult.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage("푸시 실패", pushResult.StdErr, pushResult.StdOut));
        }

        return new GitOperationResult(true, $"원격 푸시 완료: origin/{effectiveBranch}", BranchName: effectiveBranch);
    }

    public async Task<GitOperationResult> PullBranchAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        var pullResult = await RunGitAsync(workingDirectory, ["pull", "--ff-only"], GitWriteTimeoutMs, cancellationToken);
        if (pullResult.ExitCode != 0)
        {
            var err = !string.IsNullOrWhiteSpace(pullResult.StdErr) ? pullResult.StdErr.Trim() : pullResult.StdOut.Trim();
            if (err.Contains("Not possible to fast-forward", StringComparison.OrdinalIgnoreCase) ||
                err.Contains("diverging", StringComparison.OrdinalIgnoreCase))
            {
                return new GitOperationResult(false, $"원격과 분기되어 자동 fast-forward pull이 불가합니다. 터미널에서 rebase/merge를 진행해 주세요: {err}");
            }

            return new GitOperationResult(false, FormatGitFailureMessage("풀 실패", pullResult.StdErr, pullResult.StdOut));
        }

        var summary = string.IsNullOrWhiteSpace(pullResult.StdOut)
            ? "원격 최신 변경사항을 가져왔습니다."
            : pullResult.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last().Trim();
        return new GitOperationResult(true, $"원격 풀 완료: {summary}");
    }

    public async Task<GitRemoteSyncStatus> GetRemoteSyncStatusAsync(
        string workingDirectory,
        bool fetchFirst = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return GitRemoteSyncStatus.None;
        }

        if (fetchFirst)
        {
            await RunGitAsync(workingDirectory, ["fetch", "--quiet"], GitWriteTimeoutMs, cancellationToken);
        }

        var result = await RunGitAsync(
            workingDirectory,
            ["rev-list", "--left-right", "--count", "@{upstream}...HEAD"],
            GitReadTimeoutMs,
            cancellationToken);

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            return GitRemoteSyncStatus.None;
        }

        var parts = result.StdOut.Trim().Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], out var behind) &&
            int.TryParse(parts[1], out var ahead))
        {
            return new GitRemoteSyncStatus(ahead, behind, HasUpstream: true);
        }

        return GitRemoteSyncStatus.None;
    }

    public async Task<GitOperationResult> MergeBranchIntoBaseAsync(
        string repositoryPath,
        string sourceBranch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "원본 프로젝트 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(sourceBranch))
        {
            return new GitOperationResult(false, "머지할 브랜치 이름이 비어 있습니다.");
        }

        var baseBranch = await GetCurrentBranchAsync(repositoryPath, cancellationToken);
        if (string.Equals(baseBranch, sourceBranch.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new GitOperationResult(false, $"이미 '{baseBranch}' 브랜치입니다.");
        }

        var mergeResult = await RunGitAsync(repositoryPath, ["merge", sourceBranch.Trim()], GitWriteTimeoutMs, cancellationToken);
        if (mergeResult.ExitCode != 0)
        {
            return new GitOperationResult(false, FormatGitFailureMessage($"'{baseBranch}'에 머지 실패", mergeResult.StdErr, mergeResult.StdOut));
        }

        return new GitOperationResult(true, $"'{sourceBranch.Trim()}' → '{baseBranch}' 머지 완료", BranchName: baseBranch);
    }

    public async Task<string?> GetPullRequestCreateUrlAsync(
        string workingDirectory,
        string sourceBranch,
        string? targetBranch = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        var remoteResult = await RunGitAsync(workingDirectory, ["remote", "get-url", "origin"], GitReadTimeoutMs, cancellationToken);
        if (remoteResult.ExitCode != 0 || string.IsNullOrWhiteSpace(remoteResult.StdOut))
        {
            return null;
        }

        var effectiveSource = string.IsNullOrWhiteSpace(sourceBranch)
            ? await GetCurrentBranchAsync(workingDirectory, cancellationToken)
            : sourceBranch.Trim();

        return BuildPullRequestCreateUrl(remoteResult.StdOut.Trim(), effectiveSource, targetBranch);
    }

    public async Task<IReadOnlyList<GitRemoteInfo>> GetRemotesAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return [];
        }

        var result = await RunGitAsync(repositoryPath, ["remote", "-v"], GitReadTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return [];
        }

        // "origin\thttps://host/o/r.git (fetch)"
        var remotes = new List<GitRemoteInfo>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.EndsWith("(fetch)", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line[..^"(fetch)".Length].Trim().Split(['\t', ' '], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && !remotes.Any(r => r.Name == parts[0] && r.Url == parts[1]))
            {
                remotes.Add(new GitRemoteInfo(parts[0], parts[1]));
            }
        }

        // `git remote -v` shows URLs after `insteadOf` rewriting; also report the configured ones so a
        // remote can be recognised by either form (an alias like gh:owner/repo, or the rewritten URL).
        var configured = await RunGitAsync(repositoryPath, ["config", "--get-regexp", @"^remote\..+\.url$"], GitReadTimeoutMs, cancellationToken);
        if (configured.ExitCode == 0)
        {
            foreach (var line in configured.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || !parts[0].StartsWith("remote.", StringComparison.Ordinal) || !parts[0].EndsWith(".url", StringComparison.Ordinal))
                {
                    continue;
                }

                var name = parts[0]["remote.".Length..^".url".Length];
                if (!remotes.Any(r => r.Name == name && r.Url == parts[1]))
                {
                    remotes.Add(new GitRemoteInfo(name, parts[1]));
                }
            }
        }

        return remotes;
    }

    private const int GitFetchTimeoutMs = 90_000;

    public async Task<GitOperationResult> FetchRefAsync(
        string repositoryPath,
        string remote,
        string refspec,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return new GitOperationResult(false, "프로젝트 폴더를 찾을 수 없습니다.");
        }

        if (!IsSafeRemoteName(remote) || !IsSafeRefspec(refspec))
        {
            return new GitOperationResult(false, "fetch 대상이 올바르지 않습니다.");
        }

        var result = await RunGitAsync(repositoryPath, ["fetch", "--no-tags", remote, refspec], GitFetchTimeoutMs, cancellationToken);
        return result.ExitCode == 0
            ? new GitOperationResult(true, $"{remote}에서 {refspec}을(를) 가져왔습니다.")
            : new GitOperationResult(false, FormatGitFailureMessage("Git fetch에 실패했습니다", result.StdErr, result.StdOut));
    }

    public async Task<GitOperationResult> SetBranchUpstreamAsync(
        string workingDirectory,
        string branchName,
        string remote,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitOperationResult(false, "작업 폴더를 찾을 수 없습니다.");
        }

        if (!IsSafeRemoteName(remote))
        {
            return new GitOperationResult(false, "원격 이름이 올바르지 않습니다.");
        }

        if (!TryValidateBranchName(branchName, allowHead: false, out var branch, out var branchError))
        {
            return new GitOperationResult(false, branchError);
        }

        var result = await RunGitAsync(
            workingDirectory,
            ["branch", $"--set-upstream-to={remote}/{branch}", branch],
            GitWriteTimeoutMs,
            cancellationToken);
        return result.ExitCode == 0
            ? new GitOperationResult(true, $"{branch} 브랜치가 {remote}/{branch}를 추적합니다.", BranchName: branch)
            : new GitOperationResult(false, FormatGitFailureMessage("원격 추적을 설정하지 못했습니다", result.StdErr, result.StdOut));
    }

    public static bool IsSafeRemoteName(string? remote)
        => !string.IsNullOrWhiteSpace(remote)
            && !remote.StartsWith('-')
            && remote.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public static bool IsSafeRefspec(string? refspec)
    {
        if (string.IsNullOrWhiteSpace(refspec) || refspec.StartsWith('-') || refspec.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // "[+]src[:dst]" built from letters, digits and ./_- only (no spaces, globs or option-like parts).
        return refspec.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':' or '+')
            && refspec.Count(c => c == ':') <= 1
            && refspec.LastIndexOf('+') <= 0;
    }

    public async Task<GitRemoteHostKind> DetectRemoteHostKindAsync(
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default)
    {
        if (!isRealPath || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return GitRemoteHostKind.None;
        }

        var remoteResult = await RunGitAsync(directoryPath, ["remote", "get-url", "origin"], GitReadTimeoutMs, cancellationToken);
        if (remoteResult.ExitCode != 0 || string.IsNullOrWhiteSpace(remoteResult.StdOut))
        {
            return GitRemoteHostKind.None;
        }

        return DetectRemoteHostKind(remoteResult.StdOut.Trim());
    }

    public static GitRemoteHostKind DetectRemoteHostKind(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return GitRemoteHostKind.None;
        }

        var cleaned = remoteUrl.Trim();
        if (cleaned.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            var colonIdx = cleaned.IndexOf(':');
            if (colonIdx > 4)
            {
                cleaned = $"https://{cleaned[4..colonIdx]}/{cleaned[(colonIdx + 1)..].TrimStart('/')}";
            }
        }
        else if (cleaned.StartsWith("ssh://git@", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = "https://" + cleaned["ssh://git@".Length..];
        }

        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri))
        {
            return GitRemoteHostKind.None;
        }

        if (uri.Host.Contains("github", StringComparison.OrdinalIgnoreCase))
        {
            return GitRemoteHostKind.GitHub;
        }

        if (uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
        {
            return GitRemoteHostKind.GitLab;
        }

        if (uri.Host.Contains("bitbucket", StringComparison.OrdinalIgnoreCase))
        {
            return GitRemoteHostKind.Bitbucket;
        }

        return GitRemoteHostKind.Unknown;
    }

    public async Task<int> GetUnpushedCommitCountAsync(
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return 0;
        }

        var result = await RunGitAsync(workingDirectory, ["rev-list", "--count", "@{upstream}..HEAD"], GitReadTimeoutMs, cancellationToken);
        if (result.ExitCode == 0 && int.TryParse(result.StdOut.Trim(), out var count))
        {
            return count;
        }

        return 0;
    }

    public async Task<(string BaseBranch, int Count)?> GetCommitsNotInMainAsync(
        string workingDirectory,
        string revision = "HEAD",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        // The local branch first; a clone that never checked main out still has origin/main.
        foreach (var candidate in new[] { "main", "master", "origin/main", "origin/master" })
        {
            var refName = candidate.StartsWith("origin/", StringComparison.Ordinal) ? $"refs/remotes/{candidate}" : $"refs/heads/{candidate}";
            var exists = await RunGitAsync(workingDirectory, ["rev-parse", "--verify", "--quiet", refName], GitReadTimeoutMs, cancellationToken);
            if (exists.ExitCode != 0)
            {
                continue;
            }

            var count = await RunGitAsync(workingDirectory, ["rev-list", "--count", $"{candidate}..{revision}"], GitReadTimeoutMs, cancellationToken);
            return count.ExitCode == 0 && int.TryParse(count.StdOut.Trim(), out var n) ? (candidate, n) : null;
        }

        return null;
    }

    public async Task<IReadOnlyList<GitCommitInfo>> GetCommitHistoryAsync(
        string workingDirectory,
        int maxCount = 200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return [];
        }

        var result = await RunGitAsync(
            workingDirectory,
            ["log", $"--max-count={maxCount}", $"--format={GitHistoryParser.LogFormat}"],
            GitReadTimeoutMs,
            cancellationToken);
        return result.ExitCode == 0 ? GitHistoryParser.ParseLog(result.StdOut) : [];
    }

    public async Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(
        string workingDirectory,
        string hash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return [];
        }

        // --root lists the first commit's files; -m --first-parent gives a merge its changes against the branch it merged into.
        var result = await RunGitAsync(
            workingDirectory,
            ["diff-tree", "-r", "--root", "-M", "--name-status", "--no-commit-id", "-m", "--first-parent", hash],
            GitReadTimeoutMs,
            cancellationToken);
        return result.ExitCode == 0 ? GitHistoryParser.ParseNameStatus(result.StdOut) : [];
    }

    public async Task<DiffPair> GetCommitFileDiffAsync(
        string workingDirectory,
        string hash,
        GitCommitFile file,
        CancellationToken cancellationToken = default)
    {
        var oldContent = string.Empty;
        if (file.StatusCode != "A")
        {
            var before = await RunGitAsync(workingDirectory, ["show", $"{hash}^:{file.OldPath ?? file.Path}"], GitReadTimeoutMs, cancellationToken);
            if (before.ExitCode == 0)
            {
                oldContent = before.StdOut;
            }
        }

        var newContent = string.Empty;
        if (file.StatusCode != "D")
        {
            var after = await RunGitAsync(workingDirectory, ["show", $"{hash}:{file.Path}"], GitReadTimeoutMs, cancellationToken);
            if (after.ExitCode == 0)
            {
                newContent = after.StdOut;
            }
        }

        return new DiffPair(oldContent, newContent, file.StatusCode);
    }

    public IReadOnlyList<string> DiscoverExternalReferencedGitRepos(string workingDirectory)
    {
        return FindExternalReferencedGitRepos(workingDirectory);
    }

    public static IReadOnlyList<string> FindExternalReferencedGitRepos(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return [];
        }

        var currentGitRoot = FindGitRoot(workingDirectory);
        var normalizedCurrentRoot = string.IsNullOrWhiteSpace(currentGitRoot)
            ? Path.GetFullPath(workingDirectory).TrimEnd('\\', '/')
            : currentGitRoot.TrimEnd('\\', '/');

        var discoveredRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectFiles = CollectSolutionAndProjectFiles(workingDirectory, maxDepth: 3);

        foreach (var file in projectFiles)
        {
            string content;
            try
            {
                content = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            var fileDir = Path.GetDirectoryName(file);
            if (string.IsNullOrWhiteSpace(fileDir))
            {
                continue;
            }

            foreach (var rawRef in ExtractRelativeProjectReferences(file, content))
            {
                if (!rawRef.Contains("..", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var normalizedRef = rawRef.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    var fullRefPath = Path.GetFullPath(Path.Combine(fileDir, normalizedRef));
                    var probeDir = File.Exists(fullRefPath)
                        ? Path.GetDirectoryName(fullRefPath)
                        : (Directory.Exists(fullRefPath) ? fullRefPath : Path.GetDirectoryName(fullRefPath));

                    if (string.IsNullOrWhiteSpace(probeDir) || !Directory.Exists(probeDir))
                    {
                        continue;
                    }

                    var refGitRoot = FindGitRoot(probeDir);
                    if (string.IsNullOrWhiteSpace(refGitRoot))
                    {
                        continue;
                    }

                    var normalizedRefRoot = refGitRoot.TrimEnd('\\', '/');
                    if (!string.Equals(normalizedRefRoot, normalizedCurrentRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        discoveredRoots.Add(normalizedRefRoot);
                    }
                }
                catch
                {
                    // Skip malformed paths.
                }
            }
        }

        return discoveredRoots.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> CollectSolutionAndProjectFiles(string rootDir, int maxDepth)
    {
        var results = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0 && results.Count < 80)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var ext = Path.GetExtension(file);
                    if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(file);
                    }
                }

                if (depth < maxDepth)
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        var name = Path.GetFileName(sub);
                        if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(".vs", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch
            {
                // Skip unreadable directories.
            }
        }

        return results;
    }

    private static IEnumerable<string> ExtractRelativeProjectReferences(string filePath, string content)
    {
        var ext = Path.GetExtension(filePath);
        if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         content,
                         @"<ProjectReference\b[^>]*\bInclude\s*=\s*""([^""]+)""",
                         System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                yield return m.Groups[1].Value;
            }

            yield break;
        }

        if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         content,
                         @"<Project\b[^>]*\bPath\s*=\s*""([^""]+)""",
                         System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                yield return m.Groups[1].Value;
            }

            yield break;
        }

        if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         content,
                         @"Project\(""[^""]+""\)\s*=\s*""[^""]+""\s*,\s*""([^""]+)""",
                         System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                yield return m.Groups[1].Value;
            }
        }
    }

    private static string? FindGitRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            var gitDir = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(gitDir) || File.Exists(gitDir))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static string? BuildPullRequestCreateUrl(string remoteUrl, string sourceBranch, string? targetBranch = null)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl) || string.IsNullOrWhiteSpace(sourceBranch))
        {
            return null;
        }

        var cleaned = remoteUrl.Trim();
        if (cleaned.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^4];
        }

        // Convert SSH remote (git@host:org/repo) to HTTPS
        if (cleaned.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            var colonIdx = cleaned.IndexOf(':');
            if (colonIdx > 4)
            {
                var host = cleaned[4..colonIdx];
                var repoPath = cleaned[(colonIdx + 1)..].TrimStart('/');
                cleaned = $"https://{host}/{repoPath}";
            }
        }
        else if (cleaned.StartsWith("ssh://git@", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = "https://" + cleaned["ssh://git@".Length..];
        }

        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var baseRepoUrl = cleaned.TrimEnd('/');
        var encodedSource = Uri.EscapeDataString(sourceBranch.Trim());
        var encodedTarget = string.IsNullOrWhiteSpace(targetBranch) ? null : Uri.EscapeDataString(targetBranch.Trim());

        if (uri.Host.Contains("github", StringComparison.OrdinalIgnoreCase))
        {
            return encodedTarget is not null
                ? $"{baseRepoUrl}/compare/{encodedTarget}...{encodedSource}?expand=1"
                : $"{baseRepoUrl}/compare/{encodedSource}?expand=1";
        }

        if (uri.Host.Contains("bitbucket", StringComparison.OrdinalIgnoreCase))
        {
            return $"{baseRepoUrl}/pull-requests/new?source={encodedSource}";
        }

        // Default to GitLab (supports gitlab.com and self-hosted GitLab servers)
        var targetQuery = encodedTarget is not null ? $"&merge_request%5Btarget_branch%5D={encodedTarget}" : string.Empty;
        return $"{baseRepoUrl}/-/merge_requests/new?merge_request%5Bsource_branch%5D={encodedSource}{targetQuery}";
    }

    public async Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
        {
            return [];
        }

        var result = await RunGitAsync(directoryPath, ["worktree", "list", "--porcelain"], GitReadTimeoutMs, cancellationToken);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
        {
            var fallbackBranch = await GetCurrentBranchAsync(directoryPath, cancellationToken);
            return [new DiscoveredWorktree(directoryPath, fallbackBranch)];
        }

        var worktrees = new List<DiscoveredWorktree>();
        string? currentPath = null;
        string? currentBranch = null;

        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    worktrees.Add(new DiscoveredWorktree(
                        currentPath.Replace('/', '\\'),
                        currentBranch ?? "detached"));
                }

                currentPath = null;
                currentBranch = null;
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                currentPath = line["worktree ".Length..].Trim();
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                var rawRef = line["branch ".Length..].Trim();
                const string headsPrefix = "refs/heads/";
                currentBranch = rawRef.StartsWith(headsPrefix, StringComparison.Ordinal)
                    ? rawRef[headsPrefix.Length..]
                    : rawRef;
            }
        }

        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            worktrees.Add(new DiscoveredWorktree(
                currentPath.Replace('/', '\\'),
                currentBranch ?? "detached"));
        }

        return worktrees;
    }

    public async Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(
        string worktreeId,
        string directoryPath,
        bool isRealPath,
        CancellationToken cancellationToken = default)
    {
        if (!isRealPath || !Directory.Exists(directoryPath))
        {
            return BuildDemoChanges(worktreeId, directoryPath);
        }

        var result = await RunGitAsync(directoryPath, ["status", "--porcelain", "-uall"], GitReadTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return [];
        }

        var changes = new List<GitFileChange>();
        foreach (var rawLine in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4)
            {
                continue;
            }

            var indexChar = line[0];
            var workTreeChar = line[1];
            var relPath = line[3..].Trim().Trim('"');
            if (relPath.Contains(" -> ", StringComparison.Ordinal))
            {
                relPath = relPath.Split(" -> ", StringSplitOptions.RemoveEmptyEntries).Last().Trim('"');
            }

            var normalizedPath = relPath.Replace('\\', '/');
            var fullPath = Path.Combine(directoryPath, relPath.Replace('/', Path.DirectorySeparatorChar));

            if (indexChar == '?' && workTreeChar == '?')
            {
                changes.Add(new GitFileChange(
                    normalizedPath,
                    fullPath,
                    "A",
                    MapStatusLabel("A"),
                    0,
                    0,
                    false,
                    worktreeId,
                    IsStaged: false));
                continue;
            }

            if (indexChar is not (' ' or '?' or '!'))
            {
                var stagedCode = NormalizeStatusCode(indexChar.ToString());
                changes.Add(new GitFileChange(
                    normalizedPath,
                    fullPath,
                    stagedCode,
                    MapStatusLabel(stagedCode),
                    0,
                    0,
                    false,
                    worktreeId,
                    IsStaged: true));
            }

            if (workTreeChar is not (' ' or '?' or '!'))
            {
                var unstagedCode = NormalizeStatusCode(workTreeChar.ToString());
                changes.Add(new GitFileChange(
                    normalizedPath,
                    fullPath,
                    unstagedCode,
                    MapStatusLabel(unstagedCode),
                    0,
                    0,
                    false,
                    worktreeId,
                    IsStaged: false));
            }
        }

        return changes;
    }

    public async Task<DiffPair> GetFileDiffContentsAsync(
        GitFileChange change,
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        if (change.IsVirtual)
        {
            var entry = DemoFileRepository.FindFile(change.WorktreeId, change.RelativePath);
            if (entry is null)
            {
                return new DiffPair(string.Empty, string.Empty, change.StatusLabel);
            }

            return new DiffPair(
                entry.PreviousContent ?? string.Empty,
                entry.CurrentContent,
                entry.GitStatusLabel ?? change.StatusLabel);
        }

        var gitRel = change.RelativePath.Replace('\\', '/');
        if (change.IsStaged)
        {
            var stagedOld = string.Empty;
            if (!string.Equals(change.StatusCode, "A", StringComparison.Ordinal))
            {
                var headResult = await RunGitAsync(rootPath, ["show", $"HEAD:{gitRel}"], GitReadTimeoutMs, cancellationToken);
                if (headResult.ExitCode == 0)
                {
                    stagedOld = headResult.StdOut;
                }
            }

            var stagedNew = string.Empty;
            if (!string.Equals(change.StatusCode, "D", StringComparison.Ordinal))
            {
                var indexResult = await RunGitAsync(rootPath, ["show", $":{gitRel}"], GitReadTimeoutMs, cancellationToken);
                if (indexResult.ExitCode == 0)
                {
                    stagedNew = indexResult.StdOut;
                }
            }

            return new DiffPair(stagedOld, stagedNew, $"{change.StatusLabel} (스테이징됨)");
        }

        var oldContent = string.Empty;
        if (!string.Equals(change.StatusCode, "?", StringComparison.Ordinal) &&
            !string.Equals(change.StatusCode, "A", StringComparison.Ordinal))
        {
            var indexResult = await RunGitAsync(rootPath, ["show", $":{gitRel}"], GitReadTimeoutMs, cancellationToken);
            if (indexResult.ExitCode == 0)
            {
                oldContent = indexResult.StdOut;
            }
            else
            {
                var headResult = await RunGitAsync(rootPath, ["show", $"HEAD:{gitRel}"], GitReadTimeoutMs, cancellationToken);
                if (headResult.ExitCode == 0)
                {
                    oldContent = headResult.StdOut;
                }
            }
        }

        var newContent = string.Empty;
        if (File.Exists(change.FullPath))
        {
            newContent = await File.ReadAllTextAsync(change.FullPath, cancellationToken);
        }

        return new DiffPair(oldContent, newContent, change.StatusLabel);
    }

    private static IReadOnlyList<GitFileChange> BuildDemoChanges(string worktreeId, string rootPath)
    {
        var files = DemoFileRepository.GetFilesForWorktree(worktreeId);
        var list = new List<GitFileChange>();

        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.GitStatusCode))
            {
                continue;
            }

            var oldLines = (file.PreviousContent ?? string.Empty).Split('\n');
            var newLines = file.CurrentContent.Split('\n');
            var additions = Math.Max(1, newLines.Length - (string.IsNullOrEmpty(file.PreviousContent) ? 0 : oldLines.Length / 2));
            var deletions = string.IsNullOrEmpty(file.PreviousContent) ? 0 : Math.Max(1, oldLines.Length / 3);

            list.Add(new GitFileChange(
                file.RelativePath,
                $"{rootPath}\\{file.RelativePath.Replace('/', '\\')}",
                file.GitStatusCode,
                file.GitStatusLabel ?? MapStatusLabel(file.GitStatusCode),
                additions,
                deletions,
                true,
                worktreeId));
        }

        return list;
    }

    private static string NormalizeStatusCode(string raw)
    {
        if (raw.Contains('?'))
        {
            return "A";
        }

        if (raw.Contains('D'))
        {
            return "D";
        }

        if (raw.Contains('A'))
        {
            return "A";
        }

        return "M";
    }

    private static string MapStatusLabel(string code)
    {
        return code switch
        {
            "A" => "추가됨",
            "D" => "삭제됨",
            "M" => "수정됨",
            _ => "변경됨"
        };
    }

    private static bool TryValidateBranchName(
        string? branchName,
        bool allowHead,
        out string normalized,
        out string errorMessage)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(branchName))
        {
            errorMessage = "브랜치 이름을 입력해 주세요.";
            return false;
        }

        var candidate = branchName.Trim();
        foreach (var ch in candidate)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                errorMessage = "브랜치 이름에는 공백이나 제어 문자를 사용할 수 없습니다.";
                return false;
            }
        }

        if (candidate.StartsWith('-'))
        {
            errorMessage = "브랜치 이름은 '-'로 시작할 수 없습니다.";
            return false;
        }

        if (candidate.StartsWith('/') || candidate.EndsWith('/') || candidate.Contains("//", StringComparison.Ordinal))
        {
            errorMessage = "브랜치 이름에 잘못된 슬래시('/') 형식이 포함되어 있습니다.";
            return false;
        }

        if (candidate.StartsWith('.') || candidate.EndsWith('.') || candidate.Contains("..", StringComparison.Ordinal))
        {
            errorMessage = "브랜치 이름에 허용되지 않는 '.' 또는 '..' 패턴이 포함되어 있습니다.";
            return false;
        }

        if (candidate.Contains("@{", StringComparison.Ordinal) ||
            candidate.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) >= 0 ||
            string.Equals(candidate, "@", StringComparison.Ordinal))
        {
            errorMessage = "브랜치 이름에 Git에서 허용되지 않는 특수 문자가 포함되어 있습니다.";
            return false;
        }

        if (!allowHead && string.Equals(candidate, "HEAD", StringComparison.Ordinal))
        {
            errorMessage = "'HEAD'는 브랜치 이름으로 사용할 수 없습니다.";
            return false;
        }

        foreach (var segment in candidate.Split('/'))
        {
            if (segment.Length == 0 ||
                segment.StartsWith('.') ||
                segment.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "브랜치 이름의 경로 구간 형식이 올바르지 않습니다.";
                return false;
            }
        }

        normalized = candidate;
        errorMessage = string.Empty;
        return true;
    }

    private static string FormatGitFailureMessage(string prefix, string stdErr, string stdOut)
    {
        var detail = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"{prefix}. Git 명령이 오류 코드로 종료되었습니다.";
        }

        return $"{prefix}: {detail}";
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            startInfo.Environment["GCM_INTERACTIVE"] = "never";

            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("safe.directory=*");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("core.quotepath=false");

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty, "git 프로세스를 시작하지 못했습니다.");
            }

            try
            {
                process.StandardInput.Close();
            }
            catch
            {
                // Ignore if process already exited.
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdOut = await stdoutTask.ConfigureAwait(false);
            var stdErr = await stderrTask.ConfigureAwait(false);

            return (process.ExitCode, stdOut, stdErr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            return (-1, string.Empty, "Git 명령 실행 시간이 초과되었거나 취소되었습니다.");
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            return (-1, string.Empty, ex.Message);
        }
        finally
        {
            // Dispose() does not end git.exe. On Windows a live process whose
            // WorkingDirectory is the inspected folder keeps that directory locked.
            TryKillProcess(process);
            process?.Dispose();
        }
    }

    private static void TryKillProcess(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            // Wait even after a normal exit so the working-directory handle is released.
            process.WaitForExit(ProcessKillWaitTimeoutMs);
        }
        catch
        {
            // Best-effort process cleanup on timeout/cancellation.
        }
    }
}
