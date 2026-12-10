using System.Text;

namespace Grove.Core.Core.Domain;

/// <summary>
/// Tracks which agent CLI (if any) is running in one terminal session.
/// Agents are recognized from how they were launched (startup command / typed command) or from their
/// self-announcing title ("✳ Claude Code"). Claude Code later retitles the terminal with the
/// conversation topic, so an unrelated title must NOT end the agent: only the shell coming back
/// (its own title or prompt) does.
/// </summary>
public sealed class AgentPresenceTracker
{
    private readonly StringBuilder _typedLine = new();
    private readonly object _sync = new();

    public AgentType? ActiveAgent { get; private set; }

    /// <summary>The session was started with this command (e.g. "claude --resume …").</summary>
    public void OnLaunchCommand(string? commandLine)
    {
        var agent = ParseAgentFromCommandLine(commandLine);
        if (agent.HasValue)
        {
            lock (_sync) ActiveAgent = agent;
        }
    }

    /// <summary>Raw keyboard input sent to the shell; a submitted "claude"/"codex"/"agy" line starts an agent.</summary>
    public void OnInput(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        lock (_sync)
        {
            if (ActiveAgent.HasValue)
            {
                return; // keystrokes inside the agent are not shell commands
            }

            if (data.Contains('\x1b'))
            {
                _typedLine.Clear();
                return;
            }

            foreach (var ch in data)
            {
                if (ch is '\r' or '\n')
                {
                    var agent = ParseAgentFromCommandLine(_typedLine.ToString());
                    _typedLine.Clear();
                    if (agent.HasValue)
                    {
                        ActiveAgent = agent;
                        return;
                    }
                }
                else if (ch is '\b' or '\x7f')
                {
                    if (_typedLine.Length > 0) _typedLine.Length--;
                }
                else if (ch is '\x03' or '\t')
                {
                    _typedLine.Clear();
                }
                else if (!char.IsControl(ch) && _typedLine.Length < 256)
                {
                    _typedLine.Append(ch);
                }
            }
        }
    }

    public void OnOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var title = TerminalTranscriptBuffer.TryExtractOscTitle(chunk);
        var titleAgent = TerminalTranscriptBuffer.TryDetectAgentFromTitle(title);
        lock (_sync)
        {
            if (titleAgent.HasValue)
            {
                ActiveAgent = titleAgent;
                return;
            }

            if (ActiveAgent.HasValue &&
                (IsShellTitle(title) || TerminalTranscriptBuffer.LooksLikePowerShellPrompt(chunk)))
            {
                ActiveAgent = null;
            }
        }
    }

    /// <summary>The shell's own window title: "pwsh", "Windows PowerShell", "관리자: C:\…\pwsh.exe", ….</summary>
    public static bool IsShellTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var t = title.Trim();
        return t.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
            || t.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("Windows PowerShell", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("pwsh.exe", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static AgentType? ParseAgentFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var trimmed = commandLine.Trim();
        var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        var firstToken = (spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed).Trim('"', '\'', '&', ' ').ToLowerInvariant();
        firstToken = Path.GetFileName(firstToken);
        foreach (var ext in new[] { ".exe", ".cmd", ".ps1", ".bat" })
        {
            if (firstToken.EndsWith(ext, StringComparison.Ordinal))
            {
                firstToken = firstToken[..^ext.Length];
                break;
            }
        }

        return firstToken switch
        {
            "claude" => AgentType.Claude,
            "codex" => AgentType.Codex,
            "agy" or "antigravity" => AgentType.Agy,
            _ => null
        };
    }
}
