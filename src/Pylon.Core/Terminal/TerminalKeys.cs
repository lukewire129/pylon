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
        VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28, VkDelete = 0x2E;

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
