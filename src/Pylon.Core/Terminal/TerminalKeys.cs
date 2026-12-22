namespace Pylon.Core.Terminal;

/// <summary>
/// Key sequences that a plain VT stream cannot express. Enter and Shift+Enter are both "\r" in VT,
/// so a pane has to be told which one was pressed in another way.
/// terminal.html (the WPF pane) builds the same sequences in script; keep the two in step.
/// </summary>
public static class TerminalKeys
{
    /// <summary>ESC + CR, read as Alt+Enter. Agent TUIs (Claude Code, Codex, Gemini) take it as "new line".</summary>
    public const string EscEnter = "\x1b\r";

    /// <summary>
    /// Backtab (Shift+Tab) in VT: CSI Z. Unlike Enter, Tab and Shift+Tab are distinct in plain VT,
    /// so ConPTY can deliver this to agent TUIs (agy, Claude Code, Codex) without win32-input-mode.
    /// </summary>
    public const string BackTab = "\x1b[Z";

    /// <summary>
    /// A real Shift+Enter key press and release in ConPTY's win32-input-mode form
    /// (CSI Vk ; Sc ; Uc ; Kd ; Cs ; Rc _). The shell sees the Shift flag, so PSReadLine adds a line.
    /// </summary>
    public const string Win32ShiftEnter = "\x1b[13;28;13;1;16;1_\x1b[13;28;13;0;16;1_";

    // ConPTY reads win32-input-mode sequences from Windows 11 on; older builds would print them as text.
    // Callers pass the ConPTY build (ConPtyApi.EffectiveBuild): the bundled OpenConsole reads them on Windows 10 too.
    private const int FirstBuildWithWin32Input = 22000;

    /// <summary>
    /// Whether the running agent reads ESC+CR as "new line". Every agent does, Antigravity (agy) included:
    /// agy (bubbletea v2) treats the win32 Shift+Enter key event as plain Enter and submits, as tried through ConPTY.
    /// Pass the result as <c>agentActive</c> to <see cref="ShiftEnter(bool, int)"/> / <see cref="FromKey(ushort, char, bool, bool, bool, bool, int)"/>.
    /// </summary>
    public static bool UsesEscEnter(Pylon.Core.Domain.AgentType? agent) => agent.HasValue;

    /// <summary>What to send to the pane for Shift+Enter, so it adds a line instead of submitting.</summary>
    public static string ShiftEnter(bool agentActive, int osBuild) =>
        agentActive || osBuild < FirstBuildWithWin32Input ? EscEnter : Win32ShiftEnter;

    public static string ShiftEnter(bool agentActive) =>
        ShiftEnter(agentActive, Pylon.Core.Services.ConPtyApi.EffectiveBuild);

    private const ushort VkBack = 0x08, VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B,
        VkPrior = 0x21, VkNext = 0x22, VkEnd = 0x23, VkHome = 0x24,
        VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28, VkDelete = 0x2E,
        VkProcessKey = 0xE5;

    private const ushort ScanEsc = 0x01, ScanBack = 0x0E, ScanTab = 0x0F, ScanEnter = 0x1C,
        ScanHome = 0x47, ScanUp = 0x48, ScanPrior = 0x49, ScanLeft = 0x4B,
        ScanRight = 0x4D, ScanEnd = 0x4F, ScanDown = 0x50, ScanNext = 0x51, ScanDelete = 0x53;

    /// <summary>
    /// Recovers the underlying virtual key from the hardware PS/2 Set-1 scan code when a Korean/CJK IME
    /// masks special keys (Tab, Shift+Tab, Enter, Esc, arrows) as <c>VK_PROCESSKEY (0xE5)</c> or <c>0</c>.
    /// Committed printable characters are never overridden.
    /// </summary>
    public static ushort ResolveVirtualKey(ushort vk, ushort scanCode, char ch)
    {
        var isControlOrEmpty = ch is '\0' or '\t' or '\r' or '\b' or '\x1b';
        if ((vk == VkProcessKey && isControlOrEmpty) || (vk == 0 && ch == '\0'))
        {
            return scanCode switch
            {
                ScanEsc => VkEscape,
                ScanBack => VkBack,
                ScanTab => VkTab,
                ScanEnter => VkReturn,
                ScanHome => VkHome,
                ScanUp => VkUp,
                ScanPrior => VkPrior,
                ScanLeft => VkLeft,
                ScanRight => VkRight,
                ScanEnd => VkEnd,
                ScanDown => VkDown,
                ScanNext => VkNext,
                ScanDelete => VkDelete,
                _ => vk
            };
        }

        return vk;
    }

    /// <summary>
    /// Translates a VT/Kitty/modifyOtherKeys escape sequence delivered as raw characters from an outer
    /// terminal (e.g. <c>CSI Z</c>, <c>CSI 9;2u</c>, <c>CSI 27;2;9~</c>, <c>CSI 13;2u</c>) into the
    /// ConPTY-safe sequence expected by shells and agent TUIs (agy, Claude Code, Codex).
    /// Returns true when <paramref name="seq"/> was recognized (including key-release sequences that
    /// intentionally translate to empty string).
    /// </summary>
    public static bool TryTranslateVtKeySequence(
        ReadOnlySpan<char> seq,
        bool agentActive,
        int osBuild,
        out string translated)
    {
        translated = string.Empty;
        if (seq.Length < 3 || seq[0] != '\x1b' || seq[1] != '[')
        {
            return false;
        }

        var body = seq[2..^1];
        var final = seq[^1];

        // Plain VT BackTab: CSI Z
        if (final == 'Z' && body.IsEmpty)
        {
            translated = BackTab;
            return true;
        }

        // Kitty keyboard protocol: CSI keycode ; modifiers[:eventType] u
        if (final == 'u' && !body.IsEmpty)
        {
            var semi = body.IndexOf(';');
            if (semi > 0 && semi + 1 < body.Length)
            {
                var keyPart = body[..semi];
                var colonInKey = keyPart.IndexOf(':');
                if (colonInKey >= 0) keyPart = keyPart[..colonInKey];

                var modPart = body[(semi + 1)..];
                var eventType = 1;
                var colonInMod = modPart.IndexOf(':');
                if (colonInMod >= 0)
                {
                    if (!int.TryParse(modPart[(colonInMod + 1)..], out eventType))
                    {
                        eventType = 1;
                    }
                    modPart = modPart[..colonInMod];
                }

                if (int.TryParse(keyPart, out var keycode) && int.TryParse(modPart, out var modifier))
                {
                    // Modifier 2 = Shift only (1 + 1). Event type 3 = key release (swallow).
                    if (keycode == 9 && modifier == 2)
                    {
                        translated = eventType == 3 ? string.Empty : BackTab;
                        return true;
                    }

                    if (keycode == 13 && modifier == 2)
                    {
                        translated = eventType == 3 ? string.Empty : ShiftEnter(agentActive, osBuild);
                        return true;
                    }
                }
            }
        }

        // xterm modifyOtherKeys: CSI 27 ; modifier ; keycode ~
        if (final == '~' && body.StartsWith("27;", StringComparison.Ordinal))
        {
            var rest = body[3..];
            var semi = rest.IndexOf(';');
            if (semi > 0 && semi + 1 < rest.Length &&
                int.TryParse(rest[..semi], out var modifier) &&
                int.TryParse(rest[(semi + 1)..], out var keycode) &&
                modifier == 2)
            {
                if (keycode == 9)
                {
                    translated = BackTab;
                    return true;
                }

                if (keycode == 13)
                {
                    translated = ShiftEnter(agentActive, osBuild);
                    return true;
                }
            }
        }

        return false;
    }

    public static bool TryTranslateVtKeySequence(ReadOnlySpan<char> seq, bool agentActive, out string translated) =>
        TryTranslateVtKeySequence(seq, agentActive, Pylon.Core.Services.ConPtyApi.EffectiveBuild, out translated);

    /// <summary>
    /// What one console key press becomes on its way to a pane. The TUI and `pylon doctor --keys` both
    /// use it, so the diagnosis shows exactly what the TUI would send. Empty when the key sends nothing.
    /// </summary>
    /// <param name="vk">Windows virtual key code.</param>
    /// <param name="ch">The character the console gave for the key ('\0' when none).</param>
    public static string FromKey(ushort vk, char ch, bool ctrl, bool shift, bool alt, bool agentActive, int osBuild)
    {
        var isEnter = vk == VkReturn || ch == '\r';
        if (isEnter && shift && !ctrl && !alt)
        {
            return ShiftEnter(agentActive, osBuild);
        }

        // Alt+Enter (and host terminals like Windows Terminal whose shift+enter binding sends ESC+CR,
        // which ConPTY delivers to ReadConsoleInput as VK_RETURN + ALT) must stay ESC+CR instead of submitting.
        if (isEnter && alt && !ctrl && !shift)
        {
            return EscEnter;
        }

        // Console hosts report Shift+Tab as VK_TAB with Shift set (UnicodeChar is often '\0', not '\t').
        // Agent TUIs (agy, Claude Code, Codex) cycle execution modes on backtab (CSI Z), not on plain Tab.
        var isTab = vk == VkTab || ch == '\t';
        if (isTab)
        {
            return shift && !ctrl && !alt ? BackTab : "\t";
        }

        return vk switch
        {
            VkReturn => "\r",
            VkBack => "\x7f",
            VkEscape => "\x1b",
            VkUp => "\x1b[A",
            VkDown => "\x1b[B",
            VkRight => "\x1b[C",
            VkLeft => "\x1b[D",
            VkHome => "\x1b[H",
            VkEnd => "\x1b[F",
            VkDelete => "\x1b[3~",
            VkPrior => "\x1b[5~",
            VkNext => "\x1b[6~",
            _ when ctrl && vk >= 0x41 && vk <= 0x5A => ((char)(vk - 0x40)).ToString(),
            _ => ch != '\0' ? ch.ToString() : string.Empty
        };
    }

    public static string FromKey(ushort vk, char ch, bool ctrl, bool shift, bool alt, bool agentActive) =>
        FromKey(vk, ch, ctrl, shift, alt, agentActive, Pylon.Core.Services.ConPtyApi.EffectiveBuild);

    /// <summary>A sequence written so a person can read it: control characters as ESC, CR, ^B, ...</summary>
    public static string Describe(string sequence)
    {
        if (string.IsNullOrEmpty(sequence))
        {
            return "(보내지 않음)";
        }

        var parts = new List<string>();
        var text = new System.Text.StringBuilder();
        void Flush()
        {
            if (text.Length > 0)
            {
                parts.Add(text.ToString());
                text.Clear();
            }
        }

        foreach (var c in sequence)
        {
            var name = c switch
            {
                '\x1b' => "ESC",
                '\r' => "CR",
                '\n' => "LF",
                '\t' => "TAB",
                '\x7f' => "DEL",
                ' ' => "SPACE",
                < ' ' => "^" + (char)(c + 0x40),
                _ => null
            };
            if (name is null)
            {
                text.Append(c);
            }
            else
            {
                Flush();
                parts.Add(name);
            }
        }

        Flush();
        return string.Join(' ', parts);
    }
}
