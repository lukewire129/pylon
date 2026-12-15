using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Pylon.Core.Plugins.InstructionHealth;

internal readonly record struct InstructionGitResult(int ExitCode, string StdOut)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Read-only git dates for the staleness check. Arguments go through ArgumentList, never a shell.
/// A missing git, or a folder that is not a repository, yields no dates and no staleness warning.
/// </summary>
internal static class InstructionHealthGit
{
    private const int TimeoutMs = 8_000;

    public static async Task<DateTimeOffset?> HeadAtAsync(string root, CancellationToken cancellationToken)
    {
        var result = await RunAsync(root, ["log", "-1", "--format=%cI"], cancellationToken).ConfigureAwait(false);
        return result.Ok ? ParseTime(result.StdOut) : null;
    }

    public static async Task<DateTimeOffset?> FileAtAsync(string root, string relativePath, CancellationToken cancellationToken)
    {
        if (!IsSafeRelative(relativePath))
        {
            return null;
        }

        var result = await RunAsync(root, ["log", "-1", "--format=%cI", "--", relativePath], cancellationToken).ConfigureAwait(false);
        return result.Ok ? ParseTime(result.StdOut) : null;
    }

    private static bool IsSafeRelative(string relativePath) =>
        relativePath.Length > 0 &&
        relativePath.Length <= InstructionHealthRules.MaxRelativeChars &&
        !relativePath.StartsWith('-') &&
        !relativePath.Contains("..", StringComparison.Ordinal) &&
        !relativePath.Contains(':') &&
        !relativePath.Any(char.IsControl);

    private static DateTimeOffset? ParseTime(string text)
    {
        var line = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        return DateTimeOffset.TryParse(line.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;
    }

    private static async Task<InstructionGitResult> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new InstructionGitResult(-1, "");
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
                return new InstructionGitResult(-1, "");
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
            timeout.CancelAfter(TimeoutMs);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new InstructionGitResult(process.ExitCode, await stdout.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            return new InstructionGitResult(-1, "");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            TryKill(process);
            return new InstructionGitResult(-1, "");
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
