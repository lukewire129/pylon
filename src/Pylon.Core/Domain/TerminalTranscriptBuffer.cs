using System.Text;
using System.Text.RegularExpressions;

namespace Pylon.Core.Domain;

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

    public void Clear()
    {
        lock (_sync)
        {
            _buffer.Clear();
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

    /// <summary>
    /// Strips terminal query sequences (DSR, DA, XTVERSION, DECRQM, Kitty keyboard query, OSC color queries)
    /// so replaying historical output into xterm.js never triggers synthetic replies back into a live PTY.
    /// </summary>
    public static string StripTerminalQueries(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        return TerminalQueryRegex().Replace(raw, string.Empty);
    }

    public static string SanitizeForReplay(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // Remove terminal query/device-status-report sequences so replaying into xterm.js never triggers synthetic replies.
        var cleaned = StripTerminalQueries(raw);
        // Remove screen-clear / alt-screen toggles from historical replay so scrollback remains readable.
        cleaned = AltScreenToggleRegex().Replace(cleaned, string.Empty);
        return cleaned;
    }

    public static string? TryExtractOscWorkingDirectory(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        string? best = null;
        var bestIdx = -1;

        var osc99Matches = Osc99PathRegex().Matches(chunk);
        if (osc99Matches.Count > 0)
        {
            var last = osc99Matches[^1];
            var candidate = last.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                best = candidate;
                bestIdx = last.Index;
            }
        }

        var osc7Matches = Osc7PathRegex().Matches(chunk);
        if (osc7Matches.Count > 0)
        {
            var last = osc7Matches[^1];
            if (last.Index > bestIdx)
            {
                var raw = Uri.UnescapeDataString(last.Groups[1].Value.Trim());
                // file://HOST/C:/path -> C:\path on Windows
                if (raw.Length >= 3 && raw[0] == '/' && char.IsLetter(raw[1]) && raw[2] == ':')
                {
                    raw = raw[1..].Replace('/', '\\');
                }

                if (!string.IsNullOrWhiteSpace(raw))
                {
                    best = raw;
                }
            }
        }

        return best;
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
            if (AgentPresenceTracker.IsShellTitle(cleaned) ||
                cleaned.StartsWith("Administrator:", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("관리자:", StringComparison.Ordinal) ||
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
        if (lower.Contains("grok")) return AgentType.Grok;
        return null;
    }

    /// <summary>
    /// Detects agents that do not set an OSC window title (notably Antigravity CLI / agy)
    /// from their startup banner or folder-trust prompt.
    /// </summary>
    public static AgentType? TryDetectAgentFromOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return null;
        }

        if (!chunk.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var plain = AnsiEscapeRegex().Replace(chunk, string.Empty);
        if (AgyBannerRegex().IsMatch(plain))
        {
            return AgentType.Agy;
        }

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

    [GeneratedRegex(@"\x1B(?:\[[\?>=]?[0-9;]*[nc]|\[>[0-9;]*q|\[\?[0-9;]*\$p|\[\?u|\]1[012];\?(?:\x07|\x1B\\)|\]4;[0-9]+;\?(?:\x07|\x1B\\))", RegexOptions.Compiled)]
    private static partial Regex TerminalQueryRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"(?:^|[\r\n])PS [A-Za-z]:\\[^\r\n]*>\s*$", RegexOptions.Compiled)]
    private static partial Regex PowerShellPromptRegex();

    [GeneratedRegex(@"\x1B\[\?(?:1049|47|1047)[hl]", RegexOptions.Compiled)]
    private static partial Regex AltScreenToggleRegex();

    [GeneratedRegex(@"\x1B\]9;9;([^\x07\x1B]+)(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex Osc99PathRegex();

    [GeneratedRegex(@"\x1B\]7;file://[^/\x07\x1B]*(/[^\x07\x1B]+)(?:\x07|\x1B\\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex Osc7PathRegex();

    [GeneratedRegex(@"\x1B\](?:0|2);([^\x07\x1B]+)(?:\x07|\x1B\\)", RegexOptions.Compiled)]
    private static partial Regex OscWindowTitleRegex();

    [GeneratedRegex(@"Antigravity\s+CLI\s+(?:\d+\.\d+|requires\s+permission)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex AgyBannerRegex();
}
