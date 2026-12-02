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
}

public sealed class GitService : IGitService
{
    private const int GitCommandTimeoutMs = 5000;

    public async Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
        {
            return "main";
        }

        var result = await RunGitAsync(directoryPath, "branch --show-current", cancellationToken);
        var branch = result.Output.Trim();
        return string.IsNullOrWhiteSpace(branch) ? "HEAD" : branch;
    }

    public async Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directoryPath))
        {
            return [];
        }

        var result = await RunGitAsync(directoryPath, "worktree list --porcelain", cancellationToken);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            var fallbackBranch = await GetCurrentBranchAsync(directoryPath, cancellationToken);
            return [new DiscoveredWorktree(directoryPath, fallbackBranch)];
        }

        var worktrees = new List<DiscoveredWorktree>();
        string? currentPath = null;
        string? currentBranch = null;

        foreach (var rawLine in result.Output.Split('\n'))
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

        var result = await RunGitAsync(directoryPath, "status --porcelain", cancellationToken);
        if (result.ExitCode != 0)
        {
            return [];
        }

        var changes = new List<GitFileChange>();
        foreach (var rawLine in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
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
            var headResult = await RunGitAsync(rootPath, $"show \"HEAD:{gitRel}\"", cancellationToken);
            if (headResult.ExitCode == 0)
            {
                oldContent = headResult.Output;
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

    private static async Task<(int ExitCode, string Output)> RunGitAsync(
        string workingDirectory,
        string arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(GitCommandTimeoutMs);

            var outputTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var output = await outputTask;

            return (process.ExitCode, output);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }
}
