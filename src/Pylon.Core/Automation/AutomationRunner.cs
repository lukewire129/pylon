using System.Diagnostics;
using System.Text;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <param name="InTerminal">Started in a workspace's terminal: Pylon did not wait for it, so there is no exit code to judge.</param>
/// <param name="Interrupted">Completion detection was lost (restart, sleep, cancelled wait). Never recorded as success.</param>
/// <param name="Unknown">The run ended without a trustworthy completion signal.</param>
/// <param name="Skipped">Skipped intentionally by a deterministic gate (missed: skip, check script, or daily cap).</param>
public sealed record AutomationRunResult(
    bool Started,
    int ExitCode,
    bool TimedOut,
    string Output,
    TimeSpan Duration,
    string? Error,
    bool InTerminal = false,
    bool Interrupted = false,
    bool Unknown = false,
    bool Skipped = false)
{
    public bool Succeeded => Started && !TimedOut && !Interrupted && !Unknown && !Skipped && ExitCode == 0;

    public string ResultText => Skipped ? (string.IsNullOrWhiteSpace(Error) ? "건너뜀" : Error)
        : Interrupted ? "실행이 중단됨 (완료를 확인하지 못함)"
        : Unknown ? "완료 여부를 알 수 없음"
        : !Started ? $"시작하지 못함: {Error}"
        : InTerminal ? "작업공간 터미널에서 시작함"
        : TimedOut ? "시간 초과로 중단"
        : ExitCode == 0 ? "성공"
        : $"실패 (종료 코드 {ExitCode})";
}

public interface IAutomationRunner
{
    /// <summary>Runs the bot's agent once in the bot's folder with the automation's prompt and waits for it to end.</summary>
    Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken);
}

/// <summary>
/// Runs an automation as one headless agent run (<c>claude -p</c>, <c>codex exec -</c>, or <c>agy -p</c>)
/// in the bot's folder, with the prompt on stdin.
/// The bot's own CLAUDE.md / AGENTS.md / SOUL.md / MEMORY.md are what make it "that bot"; nothing of an earlier chat is resumed.
/// </summary>
public sealed class AutomationRunner : IAutomationRunner
{
    private const int MaxOutputChars = 400_000;

    public Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
    {
        var normalized = NormalizeAgent(agent);
        if (BuildArguments(normalized, definition.Permission) is not { } args)
        {
            return Task.FromResult(new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero,
                $"자동화는 비대화형 실행을 지원하는 에이전트(Claude, Codex, Antigravity)만 실행할 수 있습니다. (이 봇의 에이전트: {agent})"));
        }

        if (ResolveAgentCommand(normalized) is not { } command)
        {
            return Task.FromResult(new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero,
                $"{normalized} 명령을 찾을 수 없습니다. 해당 에이전트 CLI가 설치되어 있고 PATH에 있는지 확인하세요."));
        }

        var workDir = definition.ExecutionDirectory;
        if (definition.IsStandalone)
        {
            try
            {
                Directory.CreateDirectory(workDir);
                var memoryFile = Path.Combine(workDir, "MEMORY.md");
                if (!File.Exists(memoryFile))
                {
                    File.WriteAllText(memoryFile, "# MEMORY\n\n한 줄에 하나, 날짜를 붙여 적는다.\n", new UTF8Encoding(false));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero,
                    $"자동화 작업 폴더를 만들지 못했습니다: {ex.Message}"));
            }
        }
        else if (!Directory.Exists(workDir))
        {
            return Task.FromResult(new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero,
                $"실행 폴더를 찾을 수 없습니다: {workDir}"));
        }

        return RunProcessAsync(command.FileName, [.. command.LeadingArgs, .. args], workDir,
            BuildPrompt(definition), definition.Timeout, cancellationToken);
    }

    private static string NormalizeAgent(string? agent) =>
        (agent ?? "claude").Trim().ToLowerInvariant() switch
        {
            "" or "claude" or "claude-code" => "claude",
            "codex" or "openai-codex" => "codex",
            "agy" or "antigravity" or "antigravity-cli" => "agy",
            var other => other
        };

    /// <summary>The arguments after the program name, or null when that agent cannot be run unattended.</summary>
    public static IReadOnlyList<string>? BuildArguments(string? agent, AutomationPermission permission)
    {
        // The prompt goes in on stdin, so nothing the user wrote is ever parsed as a command-line argument.
        switch (NormalizeAgent(agent))
        {
            case "claude":
            {
                var args = new List<string> { "-p", "--output-format", "text" };
                switch (permission)
                {
                    case AutomationPermission.Read:
                        // No editing tools, no shell and no sub-agents: a shell command or a helper agent could write
                        // files just as well. (Seen in a real run: with only the editing tools off it tried PowerShell,
                        // and with the shell off too it tried a sub-agent.)
                        args.AddRange(["--disallowedTools", "Edit", "Write", "NotebookEdit", "Bash", "PowerShell", "Agent", "Task"]);
                        break;
                    case AutomationPermission.Full:
                        args.Add("--dangerously-skip-permissions");
                        break;
                    default:
                        args.AddRange(["--permission-mode", "acceptEdits"]);
                        break;
                }

                return args;
            }

            case "codex":
            {
                var args = new List<string> { "exec", "--skip-git-repo-check", "--ephemeral", "--color", "never" };
                switch (permission)
                {
                    case AutomationPermission.Read:
                        args.AddRange(["--sandbox", "read-only"]);
                        break;
                    case AutomationPermission.Full:
                        args.Add("--dangerously-bypass-approvals-and-sandbox");
                        break;
                    default:
                        args.AddRange(["--sandbox", "workspace-write"]);
                        break;
                }

                args.Add("-");
                return args;
            }

            case "agy":
            {
                var args = new List<string> { "-p", "--output-format", "text" };
                switch (permission)
                {
                    case AutomationPermission.Read:
                        args.AddRange(["--mode", "plan"]);
                        break;
                    case AutomationPermission.Full:
                        args.Add("--dangerously-skip-permissions");
                        break;
                    default:
                        args.AddRange(["--mode", "accept-edits"]);
                        break;
                }

                return args;
            }

            default:
                return null;
        }
    }

    /// <summary>What the agent is told: that nobody is watching, then the automation's own text.</summary>
    public static string BuildPrompt(AutomationDefinition definition) =>
        definition.UsesBot
            ? $"""
              [Pylon 자동화: {definition.Name}] 정해진 때에 혼자 실행된 것이다. 사용자는 지금 보고 있지 않으니 되묻지 말고 끝까지 한다.
              평소처럼 `.memory/SOUL.md`와 `.memory/MEMORY.md`를 먼저 읽고, 남길 것은 `.memory/MEMORY.md`에 적는다.
              마지막에는 사용자가 나중에 읽을 결과를 짧게 정리해서 답한다.

              ---
              {definition.Prompt}
              """
            : $"""
              [Pylon 자동화: {definition.Name}] 정해진 때에 혼자 실행된 것이다. 사용자는 지금 보고 있지 않으니 되묻지 말고 끝까지 한다.
              이 폴더의 `MEMORY.md`를 먼저 읽고, 다음 실행에도 남길 사실은 `MEMORY.md`에 한 줄씩 날짜를 붙여 적는다.
              마지막에는 사용자가 나중에 읽을 결과를 짧게 정리해서 답한다.

              ---
              {definition.Prompt}
              """;

    // Native .exe installs are started directly; npm .cmd shims need cmd.exe in front.
    private static (string FileName, IReadOnlyList<string> LeadingArgs)? ResolveAgentCommand(string normalizedAgent)
    {
        var path = EnvironmentPath.Refresh();
        if (PylonDoctor.FindOnPath($"{normalizedAgent}.exe", path).FirstOrDefault() is { } exe)
        {
            return (exe, []);
        }

        if (PylonDoctor.FindOnPath($"{normalizedAgent}.cmd", path).FirstOrDefault() is { } cmd)
        {
            return ("cmd.exe", ["/d", "/c", cmd]);
        }

        return null;
    }

    public static async Task<AutomationRunResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        string stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        // A run of its own, not a Pylon terminal session: the agent hooks must not report it as one.
        foreach (var name in startInfo.Environment.Keys.Where(k => k.StartsWith("PYLON_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            startInfo.Environment.Remove(name);
        }

        var watch = Stopwatch.StartNew();
        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("프로세스를 시작할 수 없습니다.");
        }
        catch (Exception ex)
        {
            return new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
        }

        using (process)
        {
            var stdout = ReadCappedAsync(process.StandardOutput);
            var stderr = ReadCappedAsync(process.StandardError);
            try
            {
                await process.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The program ended without reading its input; its exit code and output say why.
            }

            var timedOut = false;
            var interrupted = false;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                interrupted = cancellationToken.IsCancellationRequested;
                timedOut = !interrupted;
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            }

            var output = await stdout.ConfigureAwait(false);
            var errors = await stderr.ConfigureAwait(false);
            if (errors.Trim().Length > 0)
            {
                output = output.TrimEnd() + "\n\n[오류 출력]\n" + errors.Trim();
            }

            watch.Stop();
            var exited = false;
            var exitCode = -1;
            try
            {
                exited = process.HasExited;
                if (exited)
                {
                    exitCode = process.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
                exited = false;
            }

            if (!timedOut && !interrupted && !exited)
            {
                return new AutomationRunResult(true, -1, false, output.Trim(), watch.Elapsed, null, Unknown: true);
            }

            return new AutomationRunResult(true, timedOut || interrupted ? -1 : exitCode, timedOut, output.Trim(), watch.Elapsed, null,
                Interrupted: interrupted);
        }
    }

    // Keeps reading to the end so the program never blocks on a full pipe, but keeps only the first part.
    private static async Task<string> ReadCappedAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (text.Length < MaxOutputChars)
                {
                    text.Append(buffer, 0, Math.Min(read, MaxOutputChars - text.Length));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The pipe closed with the process.
        }

        return text.ToString();
    }
}
