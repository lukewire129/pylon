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

    /// <summary>True when non-whitespace text has been typed at the shell prompt without submitting yet.</summary>
    public bool HasPendingTypedInput
    {
        get
        {
            lock (_sync)
            {
                for (var i = 0; i < _typedLine.Length; i++)
                {
                    if (!char.IsWhiteSpace(_typedLine[i]))
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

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

    /// <summary>Clears any detected active agent and resets the pending typed command buffer.</summary>
    public void Reset()
    {
        lock (_sync)
        {
            ActiveAgent = null;
            _typedLine.Clear();
        }
    }

    /// <summary>
    /// Raw keyboard input sent to the shell; a submitted "claude"/"codex"/"agy" line starts an agent.
    /// Understands both plain VT input and ConPTY win32-input-mode key events (CSI Vk;Sc;Uc;Kd;Cs;Rc _)
    /// sent by xterm.js in the desktop GUI.
    /// </summary>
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

            for (var i = 0; i < cleaned.Length; i++)
            {
                var ch = cleaned[i];
                if (ch == '\x1b')
                {
                    if (TryConsumeWin32InputEvent(cleaned, ref i, out var shouldReturn))
                    {
                        if (shouldReturn)
                        {
                            return;
                        }

                        continue;
                    }

                    // Non-win32 escape sequence (arrow keys, Alt+Enter, etc.): reset typed line and stop.
                    _typedLine.Clear();
                    return;
                }

                if (ProcessPlainInputCharLocked(ch))
                {
                    return;
                }
            }
        }
    }

    private bool ProcessPlainInputCharLocked(char ch)
    {
        if (ch is '\r' or '\n')
        {
            return TrySubmitTypedLineLocked();
        }

        if (ch is '\b' or '\x7f')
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

        return false;
    }

    private bool TrySubmitTypedLineLocked()
    {
        var agent = ParseAgentFromCommandLine(_typedLine.ToString());
        _typedLine.Clear();
        if (agent.HasValue)
        {
            ActiveAgent = agent;
            _lastActivatedAt = _utcNow();
            return true;
        }

        return false;
    }

    // Parses one ConPTY win32-input-mode event: ESC [ Vk ; Sc ; Uc ; Kd ; Cs ; Rc _
    // Advances index to the closing '_' when matched.
    private bool TryConsumeWin32InputEvent(string text, ref int index, out bool activatedAgent)
    {
        activatedAgent = false;
        if (index + 2 >= text.Length || text[index + 1] != '[')
        {
            return false;
        }

        var end = index + 2;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == ';'))
        {
            end++;
        }

        if (end >= text.Length || text[end] != '_')
        {
            return false;
        }

        var paramSpan = text.AsSpan(index + 2, end - (index + 2));
        index = end;

        // Defaults per ConPTY win32-input-mode spec: Vk=0, Sc=0, Uc=0, Kd=0, Cs=0, Rc=1.
        Span<int> fields = stackalloc int[6];
        fields[5] = 1;
        var fieldIdx = 0;
        var cur = 0;
        var hasDigits = false;
        for (var p = 0; p < paramSpan.Length; p++)
        {
            var c = paramSpan[p];
            if (c == ';')
            {
                if (fieldIdx < fields.Length && hasDigits)
                {
                    fields[fieldIdx] = cur;
                }

                fieldIdx++;
                cur = 0;
                hasDigits = false;
            }
            else
            {
                cur = cur * 10 + (c - '0');
                hasDigits = true;
            }
        }

        if (fieldIdx < fields.Length && hasDigits)
        {
            fields[fieldIdx] = cur;
        }

        var vk = fields[0];
        var uc = fields[2];
        var keyDown = fields[3] != 0;
        var controlState = fields[4];
        var repeatCount = Math.Clamp(fields[5], 1, 32);

        // Ignore key-up events without disturbing the typed line.
        if (!keyDown)
        {
            return true;
        }

        // Ignore modifier-only presses (Shift, Ctrl, Alt, CapsLock, IME, Win keys) without clearing.
        if (uc == 0 && IsModifierVirtualKey(vk))
        {
            return true;
        }

        const int RightAltPressed = 0x0001;
        const int LeftAltPressed = 0x0002;
        const int RightCtrlPressed = 0x0004;
        const int LeftCtrlPressed = 0x0008;
        const int ShiftPressed = 0x0010;

        var ctrl = (controlState & (LeftCtrlPressed | RightCtrlPressed)) != 0;
        var alt = (controlState & (LeftAltPressed | RightAltPressed)) != 0;
        var shift = (controlState & ShiftPressed) != 0;

        if (vk == 0x0D || uc is '\r' or '\n')
        {
            if (shift || ctrl || alt)
            {
                // Shift+Enter / Alt+Enter / Ctrl+Enter adds a newline in shell instead of running the command.
                _typedLine.Clear();
                return true;
            }

            activatedAgent = TrySubmitTypedLineLocked();
            return true;
        }

        if (vk == 0x08 || uc is '\b' or '\x7f')
        {
            for (var r = 0; r < repeatCount && _typedLine.Length > 0; r++)
            {
                _typedLine.Length--;
            }

            return true;
        }

        if (ctrl || alt || vk == 0x09 || uc == 0)
        {
            // Navigation keys (arrows/Home/End/Esc), Tab completion, Ctrl+C, etc.
            _typedLine.Clear();
            return true;
        }

        if (uc >= 0x20 && uc <= 0xFFFF && !char.IsControl((char)uc))
        {
            var ch = (char)uc;
            for (var r = 0; r < repeatCount && _typedLine.Length < 256; r++)
            {
                _typedLine.Append(ch);
            }
        }

        return true;
    }

    private static bool IsModifierVirtualKey(int vk) => vk is
        0x10 or 0x11 or 0x12 or 0x14 or 0x15 or 0x17 or 0x18 or 0x19 or
        0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    public void OnOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var title = TerminalTranscriptBuffer.TryExtractOscTitle(chunk);
        var titleAgent = TerminalTranscriptBuffer.TryDetectAgentFromTitle(title);
        var isShellReset = TerminalTranscriptBuffer.IsShellResetOscTitle(chunk);
        var looksLikePrompt = TerminalTranscriptBuffer.LooksLikePowerShellPrompt(chunk);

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
                (isShellReset || looksLikePrompt))
            {
                ActiveAgent = null;
                return;
            }

            if (!ActiveAgent.HasValue && !isShellReset && !looksLikePrompt)
            {
                var outputAgent = TerminalTranscriptBuffer.TryDetectAgentFromOutput(chunk);
                if (outputAgent.HasValue)
                {
                    ActiveAgent = outputAgent;
                    _lastActivatedAt = _utcNow();
                }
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
            "grok" => AgentType.Grok,
            _ => null
        };
    }
}
