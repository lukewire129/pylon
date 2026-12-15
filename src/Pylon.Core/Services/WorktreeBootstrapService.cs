using System.Diagnostics;
using System.Text;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public sealed record WorktreeBootstrapCopyResult(
    IReadOnlyList<string> CopiedRelativePaths,
    string Summary);

public sealed record WorktreeSetupRunResult(
    bool Succeeded,
    int ExitCode,
    string Output);

public static class WorktreeBootstrapService
{
    public const string WorktreeIncludeFileName = ".worktreeinclude";

    private static readonly string[] DefaultConfigFileNames =
    [
        ".env",
        ".env.local",
        ".env.development",
        ".env.development.local",
        ".env.test",
        "appsettings.Development.json",
        "appsettings.Local.json",
        "local.settings.json"
    ];

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        ".idea",
        ".next",
        "dist",
        "build"
    };

    public static WorktreeBootstrapCopyResult CopyIncludedFiles(string sourceRootPath, string targetWorktreePath)
    {
        if (string.IsNullOrWhiteSpace(sourceRootPath) ||
            string.IsNullOrWhiteSpace(targetWorktreePath) ||
            !Directory.Exists(sourceRootPath) ||
            !Directory.Exists(targetWorktreePath))
        {
            return new WorktreeBootstrapCopyResult([], string.Empty);
        }

        var fullSource = Path.GetFullPath(sourceRootPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullTarget = Path.GetFullPath(targetWorktreePath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            return new WorktreeBootstrapCopyResult([], string.Empty);
        }

        var copied = new List<string>();
        var copiedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryCopyFile(string sourceFile)
        {
            if (!File.Exists(sourceFile))
            {
                return;
            }

            var fullFile = Path.GetFullPath(sourceFile);
            if (!fullFile.StartsWith(fullSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var relative = Path.GetRelativePath(fullSource, fullFile);
            if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith("..", StringComparison.Ordinal) || !copiedSet.Add(relative))
            {
                return;
            }

            var destFile = Path.Combine(fullTarget, relative);
            if (File.Exists(destFile))
            {
                // Never overwrite tracked files already checked out by git worktree
                return;
            }

            try
            {
                var destDir = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrWhiteSpace(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                File.Copy(fullFile, destFile, overwrite: false);
                copied.Add(relative.Replace('\\', '/'));
            }
            catch
            {
                // Best-effort copy; ignore locked or transient files
            }
        }

        // 1. Default local config files at root
        foreach (var fileName in DefaultConfigFileNames)
        {
            TryCopyFile(Path.Combine(fullSource, fileName));
        }

        // 2. Default local config files in immediate 1-level subdirectories (e.g. src/.env, Api/appsettings.Development.json)
        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(fullSource))
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrWhiteSpace(dirName) || SkippedDirectoryNames.Contains(dirName))
                {
                    continue;
                }

                foreach (var fileName in DefaultConfigFileNames)
                {
                    TryCopyFile(Path.Combine(subDir, fileName));
                }
            }
        }
        catch
        {
            // Ignore inaccessible directories
        }

        // 3. Explicit .worktreeinclude rules
        var includeFile = Path.Combine(fullSource, WorktreeIncludeFileName);
        if (File.Exists(includeFile))
        {
            try
            {
                foreach (var rawLine in File.ReadAllLines(includeFile))
                {
                    var pattern = rawLine.Trim();
                    if (string.IsNullOrWhiteSpace(pattern) || pattern.StartsWith('#'))
                    {
                        continue;
                    }

                    var normalizedPattern = pattern.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    if (normalizedPattern.Contains("..", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var directPath = Path.Combine(fullSource, normalizedPattern);
                    if (File.Exists(directPath))
                    {
                        TryCopyFile(directPath);
                        continue;
                    }

                    if (Directory.Exists(directPath))
                    {
                        foreach (var f in Directory.EnumerateFiles(directPath, "*", SearchOption.AllDirectories))
                        {
                            TryCopyFile(f);
                        }

                        continue;
                    }

                    // Glob pattern (e.g. certs/*.pfx or config/*.json)
                    var dirPart = Path.GetDirectoryName(normalizedPattern);
                    var filePattern = Path.GetFileName(normalizedPattern);
                    var searchDir = string.IsNullOrWhiteSpace(dirPart)
                        ? fullSource
                        : Path.Combine(fullSource, dirPart);

                    if (!string.IsNullOrWhiteSpace(filePattern) && Directory.Exists(searchDir))
                    {
                        foreach (var f in Directory.EnumerateFiles(searchDir, filePattern, SearchOption.TopDirectoryOnly))
                        {
                            TryCopyFile(f);
                        }
                    }
                }
            }
            catch
            {
                // Best-effort .worktreeinclude parsing
            }
        }

        var summary = copied.Count > 0
            ? $"로컬 설정 {copied.Count}개 자동 복사 ({string.Join(", ", copied.Take(3))}{(copied.Count > 3 ? " 외" : "")})"
            : string.Empty;

        return new WorktreeBootstrapCopyResult(copied, summary);
    }

    /// <summary>
    /// The setup command the user saved on the project, if any.
    /// A <c>.pylon/setup.ps1</c> that merely exists in the repository is not a command.
    /// The copy inside the new worktree is judged by <see cref="WorktreeSetupConfirmation"/>.
    /// </summary>
    public static string? ResolveSetupCommand(ProjectModel? project)
    {
        if (project is null || string.IsNullOrWhiteSpace(project.SetupCommand))
        {
            return null;
        }

        return project.SetupCommand.Trim();
    }

    /// <summary>
    /// Runs a PowerShell command in the worktree. A caller that passes
    /// <see cref="WorktreeSetupConfirmation.ScriptCommand"/> must already have a decision
    /// that allows that script to run.
    /// </summary>
    public static async Task<WorktreeSetupRunResult> RunSetupCommandAsync(
        string targetWorktreePath,
        string setupCommand,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetWorktreePath) ||
            !Directory.Exists(targetWorktreePath) ||
            string.IsNullOrWhiteSpace(setupCommand))
        {
            return new WorktreeSetupRunResult(false, -1, "실행할 셋업 경로 또는 명령이 올바르지 않습니다.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = targetWorktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(setupCommand);

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new WorktreeSetupRunResult(false, -1, "셋업 프로세스를 시작하지 못했습니다.");
            }

            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                var combined = string.IsNullOrWhiteSpace(stderr)
                    ? stdout
                    : (string.IsNullOrWhiteSpace(stdout) ? stderr : $"{stdout}\r\n{stderr}");

                return new WorktreeSetupRunResult(process.ExitCode == 0, process.ExitCode, combined);
            }
            catch
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Ignore best-effort cleanup errors.
                }

                throw;
            }
        }
        catch (Exception ex)
        {
            return new WorktreeSetupRunResult(false, -1, ex.Message);
        }
    }
}
