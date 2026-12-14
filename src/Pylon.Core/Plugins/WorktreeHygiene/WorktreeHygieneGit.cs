using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>One row of <c>git worktree list --porcelain</c>. The path is whatever git printed.</summary>
internal sealed record GitWorktreeRecord(
    string Path,
    string? HeadSha,
    string Branch,
    string? BranchRef,
    bool Locked,
    int Index);

internal readonly record struct GitCommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Git reads and the two write commands this card is allowed to run.
/// Arguments go through <see cref="ProcessStartInfo.ArgumentList"/>, never a shell.
/// <c>worktree remove --force</c> and <c>branch -D</c> are not commands this type can issue.
/// </summary>
internal static partial class WorktreeHygieneGit
{
    private const int ReadTimeoutMs = 20_000;
    private const int WriteTimeoutMs = 60_000;

    private static readonly string[] BaseCandidates = ["main", "master", "origin/main", "origin/master"];

    [GeneratedRegex("^[0-9a-fA-F]{7,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShaPattern();

    public static async Task<IReadOnlyList<GitWorktreeRecord>?> ListAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            return null;
        }

        var result = await RunAsync(repositoryPath, ["worktree", "list", "--porcelain"], ReadTimeoutMs, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return ParsePorcelain(result.StdOut);
    }

    public static IReadOnlyList<GitWorktreeRecord> ParsePorcelain(string text)
    {
        var records = new List<GitWorktreeRecord>();
        string? path = null;
        string? sha = null;
        string branch = "";
        string? branchRef = null;
        var locked = false;
        var saw = false;

        void Flush()
        {
            if (!saw || string.IsNullOrWhiteSpace(path))
            {
                path = null;
                sha = null;
                branch = "";
                branchRef = null;
                locked = false;
                saw = false;
                return;
            }

            records.Add(new GitWorktreeRecord(path.Trim(), NormalizeSha(sha), branch, branchRef, locked, records.Count));
            path = null;
            sha = null;
            branch = "";
            branchRef = null;
            locked = false;
            saw = false;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length == 0)
            {
                Flush();
                continue;
            }

            saw = true;
            if (raw.StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = raw["worktree ".Length..];
            }
            else if (raw.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                sha = raw["HEAD ".Length..].Trim();
            }
            else if (raw.StartsWith("branch ", StringComparison.Ordinal))
            {
                branchRef = raw["branch ".Length..].Trim();
                const string heads = "refs/heads/";
                branch = branchRef.StartsWith(heads, StringComparison.Ordinal) ? branchRef[heads.Length..] : branchRef;
            }
            else if (raw.StartsWith("detached", StringComparison.Ordinal))
            {
                branch = "HEAD";
                branchRef = null;
            }
            else if (raw.StartsWith("locked", StringComparison.Ordinal))
            {
                locked = true;
            }
        }

        Flush();
        return records;
    }

    public static async Task<string?> FindBaseAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        foreach (var candidate in BaseCandidates)
        {
            var refName = candidate.StartsWith("origin/", StringComparison.Ordinal)
                ? "refs/remotes/" + candidate
                : "refs/heads/" + candidate;
            var exists = await RunAsync(repositoryPath, ["rev-parse", "--verify", "--quiet", refName], ReadTimeoutMs, cancellationToken).ConfigureAwait(false);
            if (exists.Ok)
            {
                return candidate;
            }
        }

        return null;
    }

    public static async Task<int?> CountUncommittedAsync(string worktreePath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktreePath))
        {
            return 0;
        }

        var result = await RunAsync(worktreePath, ["status", "--porcelain", "-uall"], ReadTimeoutMs, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return result.StdOut.Split('\n').Count(line => line.TrimEnd('\r').Length > 0);
    }

    public static async Task<bool?> IsAncestorAsync(string repositoryPath, string sha, string baseBranch, CancellationToken cancellationToken)
    {
        if (!IsSha(sha) || !BaseCandidates.Contains(baseBranch, StringComparer.Ordinal))
        {
            return null;
        }

        var result = await RunAsync(
            repositoryPath,
            ["merge-base", "--is-ancestor", sha, baseBranch],
            ReadTimeoutMs,
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            return true;
        }

        if (result.ExitCode == 1)
        {
            // A squash or rebase merge (the usual PR merge) leaves the branch's own commits out of the
            // default branch's history even though their content is in. Count that as merged too.
            return await ContentAlreadyInBaseAsync(repositoryPath, sha, baseBranch, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// True when merging <paramref name="sha"/> into the default branch would change nothing:
    /// the merge result tree equals the default branch's tree. Read-only (<c>merge-tree --write-tree</c>
    /// only writes loose objects). A conflict, an old git, or any failure is false, so the worktree stays kept.
    /// </summary>
    private static async Task<bool> ContentAlreadyInBaseAsync(string repositoryPath, string sha, string baseBranch, CancellationToken cancellationToken)
    {
        var merged = await RunAsync(
            repositoryPath,
            ["merge-tree", "--write-tree", baseBranch, sha],
            ReadTimeoutMs,
            cancellationToken).ConfigureAwait(false);
        if (!merged.Ok)
        {
            return false;
        }

        var resultTree = merged.StdOut.Split('\n')[0].Trim();
        if (!IsSha(resultTree))
        {
            return false;
        }

        var baseTree = await RunAsync(
            repositoryPath,
            ["rev-parse", "--verify", "--quiet", baseBranch + "^{tree}"],
            ReadTimeoutMs,
            cancellationToken).ConfigureAwait(false);
        return baseTree.Ok && string.Equals(baseTree.StdOut.Trim(), resultTree, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Commits on this worktree that a remote does not have.
    /// No upstream and already contained in the default branch counts as zero: those commits live on the default branch.
    /// No upstream and not contained, or no way to tell, is null so the worktree is not a delete candidate.
    /// </summary>
    public static async Task<int?> CountUnpushedAsync(
        string repositoryPath,
        string? branchName,
        string sha,
        string? baseBranch,
        bool? merged,
        CancellationToken cancellationToken)
    {
        if (!IsSha(sha))
        {
            return null;
        }

        if (branchName is not null && await IsSafeBranchNameAsync(repositoryPath, branchName, cancellationToken).ConfigureAwait(false))
        {
            var ahead = await RunAsync(
                repositoryPath,
                ["rev-list", "--count", branchName + "@{upstream}.." + sha],
                ReadTimeoutMs,
                cancellationToken).ConfigureAwait(false);
            if (ahead.Ok && int.TryParse(ahead.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                return count;
            }
        }

        if (baseBranch is null || merged is null || !BaseCandidates.Contains(baseBranch, StringComparer.Ordinal))
        {
            return null;
        }

        if (merged == true)
        {
            return 0;
        }

        var unique = await RunAsync(
            repositoryPath,
            ["rev-list", "--count", baseBranch + ".." + sha],
            ReadTimeoutMs,
            cancellationToken).ConfigureAwait(false);
        if (unique.Ok && int.TryParse(unique.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uniqueCount))
        {
            return uniqueCount;
        }

        return null;
    }

    public static async Task<DateTimeOffset?> LastCommitAtAsync(string repositoryPath, string sha, CancellationToken cancellationToken)
    {
        if (!IsSha(sha))
        {
            return null;
        }

        var result = await RunAsync(repositoryPath, ["log", "-1", "--format=%cI", sha], ReadTimeoutMs, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return null;
        }

        return DateTimeOffset.TryParse(result.StdOut.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;
    }

    public static async Task<bool> IsSafeBranchNameAsync(string repositoryPath, string branchName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal) ||
            branchName.StartsWith('-') ||
            branchName.Any(char.IsControl) ||
            WorktreeHygieneRules.IsProtectedBranchName(branchName))
        {
            return false;
        }

        var result = await RunAsync(repositoryPath, ["check-ref-format", "--branch", branchName], ReadTimeoutMs, cancellationToken).ConfigureAwait(false);
        return result.Ok && string.Equals(result.StdOut.Trim(), branchName, StringComparison.Ordinal);
    }

    /// <summary><c>git worktree remove</c> without <c>--force</c>. Git itself refuses a dirty tree and the main checkout.</summary>
    public static async Task<GitCommandResult> RemoveWorktreeAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || worktreePath.StartsWith('-') || worktreePath.Any(char.IsControl))
        {
            return new GitCommandResult(1, "", "worktree path was refused");
        }

        return await RunAsync(repositoryPath, ["worktree", "remove", "--", worktreePath], WriteTimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>git branch -d</c> first. A squash or rebase merge makes git refuse that ("not fully merged") even though
    /// the scan proved the content is in the default branch, so then the ref is deleted only if it still points at
    /// <paramref name="expectedSha"/> (compare-and-delete). <c>branch -D</c> is never issued.
    /// </summary>
    public static async Task<GitCommandResult> DeleteMergedBranchAsync(string repositoryPath, string branchName, string? expectedSha, CancellationToken cancellationToken)
    {
        if (!await IsSafeBranchNameAsync(repositoryPath, branchName, cancellationToken).ConfigureAwait(false))
        {
            return new GitCommandResult(1, "", "branch name was refused");
        }

        var soft = await RunAsync(repositoryPath, ["branch", "-d", "--", branchName], WriteTimeoutMs, cancellationToken).ConfigureAwait(false);
        if (soft.Ok || !IsSha(expectedSha))
        {
            return soft;
        }

        return await RunAsync(repositoryPath, ["update-ref", "-d", "refs/heads/" + branchName, expectedSha!], WriteTimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public static bool IsSha(string? sha) => sha is not null && ShaPattern().IsMatch(sha);

    private static string? NormalizeSha(string? sha) => IsSha(sha) ? sha!.ToLowerInvariant() : null;

    private static async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new GitCommandResult(-1, "", "working directory is missing");
        }

        Process? process = null;
        try
        {
            var start = new ProcessStartInfo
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
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GCM_INTERACTIVE"] = "never";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("safe.directory=*");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.quotepath=false");
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            process = Process.Start(start);
            if (process is null)
            {
                return new GitCommandResult(-1, "", "git did not start");
            }

            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The process can exit before the stream is closed.
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new GitCommandResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            return new GitCommandResult(-1, "", "git timed out");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            TryKill(process);
            return new GitCommandResult(-1, "", ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryKill(Process? process)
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
                process.WaitForExit(2_000);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }
}
