using System.Text;

namespace Pylon.Core.Domain;

/// <summary>
/// Tracks which agent CLI (if any) is running in one terminal session.
/// Agents are recognized from how they were launched (startup command / typed command) or from their
/// self-announcing title ("✳ Claude Code"). Claude Code later retitles the terminal with the
/// conversation topic, so an unrelated title must NOT end the agent: only the shell coming back
/// (its own title or prompt) does.
/// </summary>
public sealed class AgentPresenceTracker
{
    public static readonly TimeSpan DefaultPromptResetGracePeriod = TimeSpan.FromMilliseconds(800);

    private readonly StringBuilder _typedLine = new();
    private readonly object _sync = new();
    private readonly TimeSpan _promptResetGracePeriod;
    private readonly Func<DateTimeOffset> _utcNow;
    private DateTimeOffset _lastActivatedAt = DateTimeOffset.MinValue;

    public AgentPresenceTracker(TimeSpan? promptResetGracePeriod = null, Func<DateTimeOffset>? utcNow = null)
    {
        _promptResetGracePeriod = promptResetGracePeriod ?? TimeSpan.Zero;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public AgentType? ActiveAgent { get; private set; }

    /// <summary>The session was started with this command (e.g. "claude --resume …").</summary>
    public void OnLaunchCommand(string? commandLine)
    {
        var agent = ParseAgentFromCommandLine(commandLine);
        if (agent.HasValue)
        {
            lock (_sync)
            {
                ActiveAgent = agent;
                _lastActivatedAt = _utcNow();
            }
        }
    }

    /// <summary>An agent hook arrived from this terminal: trust it even if launch/title detection missed the agent.</summary>
    public void OnHookAgent(AgentType agent)
    {
        lock (_sync)
        {
            ActiveAgent = agent;
            _lastActivatedAt = _utcNow();
        }
    }

    /// <summary>Raw keyboard input sent to the shell; a submitted "claude"/"codex"/"agy" line starts an agent.</summary>
    public void OnInput(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        // Unwrap bracketed paste markers so pasting "agy\r" still counts, while keeping arrows / Shift+Enter ignored.
        var cleaned = data.Replace("\x1b[200~", string.Empty, StringComparison.Ordinal)
                          .Replace("\x1b[201~", string.Empty, StringComparison.Ordinal);

        lock (_sync)
        {
            if (ActiveAgent.HasValue)
            {
                return; // keystrokes inside the agent are not shell commands
            }

            if (cleaned.Contains('\x1b'))
            {
                _typedLine.Clear();
                return;
            }

            foreach (var ch in cleaned)
            {
                if (ch is '\r' or '\n')
                {
                    var agent = ParseAgentFromCommandLine(_typedLine.ToString());
                    _typedLine.Clear();
                    if (agent.HasValue)
                    {
                        ActiveAgent = agent;
                        _lastActivatedAt = _utcNow();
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
                _lastActivatedAt = _utcNow();
                return;
            }

            if (ActiveAgent.HasValue &&
                (_utcNow() - _lastActivatedAt) >= _promptResetGracePeriod &&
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
