using System.Diagnostics;
using System.Text;
using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public sealed record DiscoveredWorktree(string Path, string Branch);

public sealed record DiffPair(string OldContent, string NewContent, string StatusLabel);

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

        var result = await RunGitAsync(directoryPath, ["status", "--porcelain"], GitReadTimeoutMs, cancellationToken);
        if (result.ExitCode != 0)
        {
            return [];
        }

        var changes = new List<GitFileChange>();
        foreach (var rawLine in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawLine.Length < 4)
            {
                continue;
            }

            var statusPart = rawLine[..2].Trim();
            var relPath = rawLine[3..].Trim().Trim('"');
            if (relPath.Contains(" -> ", StringComparison.Ordinal))
            {
                relPath = relPath.Split(" -> ", StringSplitOptions.RemoveEmptyEntries).Last();
            }

            var normalizedCode = NormalizeStatusCode(statusPart);
            var fullPath = Path.Combine(directoryPath, relPath.Replace('/', Path.DirectorySeparatorChar));

            changes.Add(new GitFileChange(
                relPath.Replace('\\', '/'),
                fullPath,
                normalizedCode,
                MapStatusLabel(normalizedCode),
                0,
                0,
                false,
                worktreeId));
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

        var oldContent = string.Empty;
        if (!string.Equals(change.StatusCode, "?", StringComparison.Ordinal) &&
            !string.Equals(change.StatusCode, "A", StringComparison.Ordinal))
        {
            var gitRel = change.RelativePath.Replace('\\', '/');
            var headResult = await RunGitAsync(rootPath, ["show", $"HEAD:{gitRel}"], GitReadTimeoutMs, cancellationToken);
            if (headResult.ExitCode == 0)
            {
                oldContent = headResult.StdOut;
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
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty, "git 프로세스를 시작하지 못했습니다.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdOut = await stdoutTask;
            var stdErr = await stderrTask;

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
                process.WaitForExit(ProcessKillWaitTimeoutMs);
            }
        }
        catch
        {
            // Best-effort process cleanup on timeout/cancellation.
        }
    }
}
