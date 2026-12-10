using System.Text;
using System.Text.RegularExpressions;

namespace Grove.Core.Core.Domain;

public sealed partial class TerminalTranscriptBuffer
{
    public const int DefaultMaxChars = 65536;
    public const int DefaultMaxLines = 400;

    private readonly object _sync = new();
    private readonly StringBuilder _buffer = new();
    private readonly int _maxChars;
    private readonly int _maxLines;

    public TerminalTranscriptBuffer(int maxChars = DefaultMaxChars, int maxLines = DefaultMaxLines)
    {
        _maxChars = maxChars;
        _maxLines = maxLines;
    }

    public bool HasContent
    {
        get
        {
            lock (_sync)
            {
                return _buffer.Length > 0;
            }
        }
    }

    public string? Append(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        var detectedCwd = TryExtractOscWorkingDirectory(chunk);

        lock (_sync)
        {
            _buffer.Append(chunk);
            TrimLocked();
        }

        return detectedCwd;
    }

    public void Seed(string? existingTranscript)
    {
        if (string.IsNullOrEmpty(existingTranscript))
        {
            return;
        }

        lock (_sync)
        {
            _buffer.Clear();
            _buffer.Append(existingTranscript);
            TrimLocked();
        }
    }

    public string GetSnapshot()
    {
        lock (_sync)
        {
            if (_buffer.Length == 0)
            {
                return string.Empty;
            }

            return SanitizeForReplay(_buffer.ToString());
        }
    }

    public static string SanitizeForReplay(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // Remove terminal query/device-status-report sequences so replaying into xterm.js never triggers synthetic replies.
        var cleaned = TerminalQueryRegex().Replace(raw, string.Empty);
        // Remove screen-clear / alt-screen toggles from historical replay so scrollback remains readable.
        cleaned = AltScreenToggleRegex().Replace(cleaned, string.Empty);
        return cleaned;
    }

    public static string? TryExtractOscWorkingDirectory(string chunk)
    {
        var match = Osc99PathRegex().Match(chunk);
        if (!match.Success)
        {
            return null;
        }

        var path = match.Groups[1].Value.Trim();
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    public static string? TryExtractOscTitle(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        var matches = OscWindowTitleRegex().Matches(chunk);
        if (matches.Count == 0)
        {
            return null;
        }

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var raw = matches[i].Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            // Strip leading spinner/status glyphs (e.g., Claude Code "✳ ", "⠂ ", "⠋ ")
            var cleaned = raw.TrimStart('✳', '⠐', '⠂', '⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏', '•', '·', ' ');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            // Ignore generic shell executable titles or raw Windows drive paths
            if (cleaned.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                cleaned.Equals("Windows PowerShell", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("Administrator:", StringComparison.OrdinalIgnoreCase) ||
                (cleaned.Length >= 3 && char.IsLetter(cleaned[0]) && cleaned[1] == ':' && (cleaned[2] == '\\' || cleaned[2] == '/')))
            {
                continue;
            }

            return cleaned.Length <= 56 ? cleaned : cleaned[..56].TrimEnd() + "…";
        }

        return null;
    }

    /// <summary>Agent CLIs announce themselves in the window title (e.g. "✳ Claude Code").</summary>
    public static AgentType? TryDetectAgentFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var lower = title.ToLowerInvariant();
        if (lower.Contains("claude")) return AgentType.Claude;
        if (lower.Contains("codex")) return AgentType.Codex;
        if (lower.Contains("antigravity") || lower.Contains("agy")) return AgentType.Agy;
        return null;
    }

    public static bool IsShellResetOscTitle(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return false;
        }

        var matches = OscWindowTitleRegex().Matches(chunk);
        if (matches.Count == 0)
        {
            return false;
        }

        // Includes localized/elevated forms like "관리자: C:\…\pwsh.exe".
        return AgentPresenceTracker.IsShellTitle(matches[^1].Groups[1].Value);
    }

    public static bool LooksLikePowerShellPrompt(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return false;
        }

        if (TryExtractOscWorkingDirectory(chunk) is not null)
        {
            return true;
        }

        var plain = AnsiEscapeRegex().Replace(chunk, string.Empty);
        return PowerShellPromptRegex().IsMatch(plain);
    }

    public static AgentType? TryDetectAgentFromOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        var plain = AnsiEscapeRegex().Replace(chunk, string.Empty);
        if (plain.Contains("Claude Code", StringComparison.OrdinalIgnoreCase))
        {
            return AgentType.Claude;
        }

        if (plain.Contains("OpenAI Codex", StringComparison.OrdinalIgnoreCase))
        {
            return AgentType.Codex;
        }

        if (plain.Contains("Google Antigravity", StringComparison.OrdinalIgnoreCase) ||
            plain.Contains("Antigravity CLI", StringComparison.OrdinalIgnoreCase))
        {
            return AgentType.Agy;
        }

        return null;
    }

    private void TrimLocked()
    {
        if (_buffer.Length > _maxChars)
        {
            var excess = _buffer.Length - _maxChars;
            _buffer.Remove(0, excess);
        }

        // Keep at most _maxLines newline-delimited lines.
        var text = _buffer.ToString();
        var lineCount = 0;
        var cutIndex = -1;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == '\n')
            {
                lineCount++;
                if (lineCount > _maxLines)
                {
                    cutIndex = i + 1;
                    break;
                }
            }
        }

        if (cutIndex > 0)
        {
            _buffer.Remove(0, cutIndex);
        }
    }

    [GeneratedRegex(@"\x1B(?:\[[\?>=]?[0-9;]*[nc]|\]1[01];\?(?:\x07|\x1B\\))", RegexOptions.Compiled)]
    private static partial Regex TerminalQueryRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"(?:^|[\r\n])PS [A-Za-z]:\\[^\r\n]*>\s*$", RegexOptions.Compiled)]
    private static partial Regex PowerShellPromptRegex();

    [GeneratedRegex(@"\x1B\[\?(?:1049|47|1047)[hl]", RegexOptions.Compiled)]
    private static partial Regex AltScreenToggleRegex();

    [GeneratedRegex(@"\x1B\]9;9;([^\x07\x1B]+)(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex Osc99PathRegex();

    [GeneratedRegex(@"\x1B\](?:0|2);([^\x07\x1B]+)(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex OscWindowTitleRegex();
}
