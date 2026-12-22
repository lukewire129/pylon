namespace Pylon.Core.Terminal;

using Pylon.Core.Domain;

/// <summary>
/// Key sequences that a plain VT stream cannot express. Enter and Shift+Enter are both "\r" in VT,
/// so a pane has to be told which one was pressed in another way.
/// terminal.html (the WPF pane) builds the same sequences in script; keep the two in step.
/// </summary>
public static class TerminalKeys
{
    /// <summary>ESC + CR, read as Alt+Enter. Legacy VT agent TUIs (Claude Code, Codex, Gemini) take it as "new line".</summary>
    public const string EscEnter = "\x1b\r";

    /// <summary>
    /// Backtab (Shift+Tab) in VT: CSI Z. Unlike Enter, Tab and Shift+Tab are distinct in plain VT,
    /// so ConPTY can deliver this to agent TUIs (agy, Claude Code, Codex) without win32-input-mode.
    /// </summary>
    public const string BackTab = "\x1b[Z";

    /// <summary>
    /// A real Shift+Enter key press and release in ConPTY's win32-input-mode form
    /// (CSI Vk ; Sc ; Uc ; Kd ; Cs ; Rc _). Native console apps (PSReadLine, crossterm/grok) see SHIFT_PRESSED.
    /// </summary>
    public const string Win32ShiftEnter = "\x1b[13;28;13;1;16;1_\x1b[13;28;13;0;16;1_";

    /// <summary>
    /// A real Shift+Tab key press and release in ConPTY's win32-input-mode form.
    /// ConPTY delivers VK_TAB + SHIFT_PRESSED to ReadConsoleInputW apps (grok/crossterm, PowerShell)
    /// and automatically translates it to CSI Z (BackTab) for VT-input apps (Claude Code, Codex).
    /// </summary>
    public const string Win32ShiftTab = "\x1b[9;15;0;1;16;1_\x1b[9;15;0;0;16;1_";

    // ConPTY reads win32-input-mode sequences from Windows 11 on; older builds would print them as text.
    // Callers pass the ConPTY build (ConPtyApi.EffectiveBuild): the bundled OpenConsole reads them on Windows 10 too.
    private const int FirstBuildWithWin32Input = 22000;

    /// <summary>
    /// Whether the running agent reads ESC+CR as "new line" when Kitty/modifyOtherKeys is not active.
    /// Grok (Rust crossterm/ratatui) reads Win32 ReadConsoleInputW where ESC+CR becomes Alt+Enter instead
    /// of Shift+Enter, so Grok keeps the native win32 Shift+Enter event unless it negotiates Kitty/modifyOtherKeys.
    /// Pass the result as <c>agentActive</c> to <see cref="ShiftEnter(bool, int)"/> / <see cref="FromKey(ushort, char, bool, bool, bool, bool, int)"/>.
    /// </summary>
    public static bool UsesEscEnter(AgentType? agent) =>
        agent is AgentType.Claude or AgentType.Codex or AgentType.Agy;

    /// <summary>What to send to the pane for Shift+Enter, so it adds a line instead of submitting.</summary>
    public static string ShiftEnter(bool agentActive, int osBuild) =>
        agentActive || osBuild < FirstBuildWithWin32Input ? EscEnter : Win32ShiftEnter;

    public static string ShiftEnter(bool agentActive) =>
        ShiftEnter(agentActive, Pylon.Core.Services.ConPtyApi.EffectiveBuild);

    private const ushort VkBack = 0x08, VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B, VkSpace = 0x20,
        VkPrior = 0x21, VkNext = 0x22, VkEnd = 0x23, VkHome = 0x24,
        VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28, VkInsert = 0x2D, VkDelete = 0x2E,
        VkF1 = 0x70, VkF12 = 0x7B,
        VkProcessKey = 0xE5;

    private const ushort ScanEsc = 0x01, ScanBack = 0x0E, ScanTab = 0x0F, ScanEnter = 0x1C, ScanSpace = 0x39,
        ScanHome = 0x47, ScanUp = 0x48, ScanPrior = 0x49, ScanLeft = 0x4B,
        ScanRight = 0x4D, ScanEnd = 0x4F, ScanDown = 0x50, ScanNext = 0x51, ScanInsert = 0x52, ScanDelete = 0x53;

    private const uint RightAltPressed = 0x0001;
    private const uint LeftAltPressed = 0x0002;
    private const uint RightCtrlPressed = 0x0004;
    private const uint LeftCtrlPressed = 0x0008;
    private const uint ShiftPressed = 0x0010;
    private const uint EnhancedKey = 0x0100;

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
                ScanInsert => VkInsert,
                ScanDelete => VkDelete,
                _ => vk
            };
        }

        return vk;
    }

    /// <summary>
    /// Protocol-aware translation for a VT/Kitty/modifyOtherKeys escape sequence delivered as raw characters
    /// from an outer terminal. Re-encodes Shift+Tab / Shift+Enter according to the inner pane's active
    /// keyboard protocol (Kitty → modifyOtherKeys → win32-input-mode → VT).
    /// </summary>
    public static bool TryTranslateVtKeySequence(
        ReadOnlySpan<char> seq,
        TerminalKeyboardState keyboard,
        AgentType? activeAgent,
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

        int keycode = 0;
        int modifier = 0;
        int eventType = 1;

        if (final == 'Z' && body.IsEmpty)
        {
            keycode = 9;
            modifier = 2;
        }
        else if (final == 'u' && !body.IsEmpty)
        {
            var semi = body.IndexOf(';');
            if (semi > 0 && semi + 1 < body.Length)
            {
                var keyPart = body[..semi];
                var colonInKey = keyPart.IndexOf(':');
                if (colonInKey >= 0) keyPart = keyPart[..colonInKey];

                var modPart = body[(semi + 1)..];
                var colonInMod = modPart.IndexOf(':');
                if (colonInMod >= 0)
                {
                    if (!int.TryParse(modPart[(colonInMod + 1)..], out eventType))
                    {
                        eventType = 1;
                    }
                    modPart = modPart[..colonInMod];
                }

                if (!int.TryParse(keyPart, out keycode) || !int.TryParse(modPart, out modifier))
                {
                    return false;
                }
            }
        }
        else if (final == '~' && body.StartsWith("27;", StringComparison.Ordinal))
        {
            var rest = body[3..];
            var semi = rest.IndexOf(';');
            if (semi > 0 && semi + 1 < rest.Length &&
                int.TryParse(rest[..semi], out modifier) &&
                int.TryParse(rest[(semi + 1)..], out keycode))
            {
                // Parsed modifyOtherKeys
            }
            else
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (modifier != 2 || (keycode != 9 && keycode != 13))
        {
            return false;
        }

        if (eventType == 3)
        {
            translated = (keyboard.KittyKeyboardFlags & 2) != 0 ? $"\x1b[{keycode};2:3u" : string.Empty;
            return true;
        }

        if (keyboard.KittyKeyboardFlags != 0)
        {
            translated = $"\x1b[{keycode};2u";
            return true;
        }

        if (keyboard.ModifyOtherKeysLevel > 0)
        {
            translated = keycode == 9 ? BackTab : "\x1b[27;2;13~";
            return true;
        }

        if (keyboard.Win32InputEnabled && osBuild >= FirstBuildWithWin32Input)
        {
            translated = keycode == 9
                ? Win32ShiftTab
                : (UsesEscEnter(activeAgent) ? EscEnter : Win32ShiftEnter);
            return true;
        }

        var agentActive = UsesEscEnter(activeAgent) || keyboard.UsesEnhancedKeyboard;
        translated = keycode == 9 ? BackTab : ShiftEnter(agentActive, osBuild);
        return true;
    }

    public static bool TryTranslateVtKeySequence(
        ReadOnlySpan<char> seq,
        TerminalKeyboardState keyboard,
        AgentType? activeAgent,
        out string translated) =>
        TryTranslateVtKeySequence(seq, keyboard, activeAgent, Pylon.Core.Services.ConPtyApi.EffectiveBuild, out translated);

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
    /// Encodes one Win32 console key press according to the keyboard protocol negotiated by the pane:
    /// Kitty keyboard protocol (<c>CSI &gt; flags u</c>) → xterm <c>modifyOtherKeys</c> (<c>CSI &gt; 4;level m</c>)
    /// → ConPTY <c>win32-input-mode</c> (<c>CSI ?9001h</c>) → xterm/VT fallback.
    /// </summary>
    public static string EncodeKey(
        ushort vk,
        ushort scanCode,
        char ch,
        uint rawControlKeyState,
        bool ctrl,
        bool shift,
        bool alt,
        TerminalKeyboardState keyboard,
        AgentType? activeAgent,
        int osBuild)
    {
        if (keyboard.KittyKeyboardFlags != 0)
        {
            return EncodeKittyKey(vk, ch, ctrl, shift, alt, keyboard);
        }

        if (keyboard.ModifyOtherKeysLevel > 0)
        {
            return EncodeModifyOtherKeys(vk, ch, ctrl, shift, alt, keyboard);
        }

        if (keyboard.Win32InputEnabled && osBuild >= FirstBuildWithWin32Input)
        {
            return EncodeWin32InputKey(vk, scanCode, ch, rawControlKeyState, ctrl, shift, alt, activeAgent);
        }

        return EncodeLegacyVtKey(vk, ch, ctrl, shift, alt, UsesEscEnter(activeAgent), keyboard.AppCursorKeys, osBuild);
    }

    public static string EncodeKey(
        ushort vk,
        ushort scanCode,
        char ch,
        uint rawControlKeyState,
        bool ctrl,
        bool shift,
        bool alt,
        TerminalKeyboardState keyboard,
        AgentType? activeAgent) =>
        EncodeKey(vk, scanCode, ch, rawControlKeyState, ctrl, shift, alt, keyboard, activeAgent, Pylon.Core.Services.ConPtyApi.EffectiveBuild);

    private static int XtermModifier(bool ctrl, bool shift, bool alt) =>
        1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);

    private static string EncodeKittyKey(ushort vk, char ch, bool ctrl, bool shift, bool alt, TerminalKeyboardState keyboard)
    {
        var flags = keyboard.KittyKeyboardFlags;
        var reportAll = (flags & 8) != 0;
        var reportAlternate = (flags & 4) != 0;
        var disambiguate = (flags & 1) != 0;
        var mod = XtermModifier(ctrl, shift, alt);

        if (vk == VkReturn || (vk == 0 && ch == '\r'))
        {
            return mod > 1 || reportAll ? $"\x1b[13;{mod}u" : "\r";
        }

        if (vk == VkTab || (vk == 0 && ch == '\t'))
        {
            return mod > 1 || reportAll ? $"\x1b[9;{mod}u" : "\t";
        }

        if (vk == VkEscape)
        {
            if (mod > 1) return $"\x1b[27;{mod}u";
            return disambiguate || reportAll ? "\x1b[27u" : "\x1b";
        }

        if (vk == VkBack)
        {
            return mod > 1 || reportAll ? $"\x1b[127;{mod}u" : "\x7f";
        }

        if (vk == VkSpace || (vk == 0 && ch == ' '))
        {
            return mod > 1 || reportAll ? $"\x1b[32;{mod}u" : " ";
        }

        if (TryEncodeCsiSpecialKey(vk, mod, keyboard.AppCursorKeys, includeFunctionKeys: true, out var special))
        {
            return special;
        }

        // Ctrl/Alt combinations on printable keys use Kitty CSI-u with the unshifted lowercase codepoint.
        if ((ctrl || alt) && TryGetUnshiftedAsciiCode(vk, ch, out var baseCode, out var shiftedCode))
        {
            if (reportAlternate && shift && shiftedCode != baseCode)
            {
                return $"\x1b[{baseCode}:{shiftedCode};{mod}u";
            }

            return $"\x1b[{baseCode};{mod}u";
        }

        // Plain printable text (including Shift+letter, punctuation, and Hangul/IME syllables).
        return ch != '\0' ? ch.ToString() : string.Empty;
    }

    private static string EncodeModifyOtherKeys(ushort vk, char ch, bool ctrl, bool shift, bool alt, TerminalKeyboardState keyboard)
    {
        var mod = XtermModifier(ctrl, shift, alt);

        if (vk == VkReturn || (vk == 0 && ch == '\r'))
        {
            return mod > 1 ? $"\x1b[27;{mod};13~" : "\r";
        }

        if (vk == VkTab || (vk == 0 && ch == '\t'))
        {
            if (shift && !ctrl && !alt) return BackTab;
            return mod > 1 ? $"\x1b[27;{mod};9~" : "\t";
        }

        if (vk == VkBack)
        {
            return mod > 1 ? $"\x1b[27;{mod};127~" : "\x7f";
        }

        if (vk == VkEscape)
        {
            return mod > 1 ? $"\x1b[27;{mod};27~" : "\x1b";
        }

        if (TryEncodeCsiSpecialKey(vk, mod, keyboard.AppCursorKeys, includeFunctionKeys: true, out var special))
        {
            return special;
        }

        if (keyboard.ModifyOtherKeysLevel >= 2 && (ctrl || alt) && shift &&
            TryGetUnshiftedAsciiCode(vk, ch, out var baseCode, out var shiftedCode))
        {
            var code = shiftedCode != 0 ? shiftedCode : baseCode;
            return $"\x1b[27;{mod};{code}~";
        }

        return EncodeLegacyVtKey(vk, ch, ctrl, shift, alt, agentActive: true, keyboard.AppCursorKeys, FirstBuildWithWin32Input);
    }

    private static string EncodeWin32InputKey(
        ushort vk,
        ushort scanCode,
        char ch,
        uint rawControlKeyState,
        bool ctrl,
        bool shift,
        bool alt,
        AgentType? activeAgent)
    {
        var isEnter = vk == VkReturn || (vk == 0 && ch == '\r');
        if (isEnter)
        {
            if (shift && !ctrl && !alt)
            {
                // Legacy VT-only agents (Claude Code, Codex) without Kitty/modifyOtherKeys lose Shift on
                // win32 Shift+Enter because ConPTY strips Shift when delivering to ENABLE_VIRTUAL_TERMINAL_INPUT.
                // Native ReadConsoleInputW apps (PowerShell, grok/crossterm) need the real win32 Shift+Enter event.
                return UsesEscEnter(activeAgent) ? EscEnter : Win32ShiftEnter;
            }

            if (alt && !ctrl && !shift)
            {
                return EscEnter;
            }

            if (!ctrl && !shift && !alt)
            {
                return "\r";
            }

            var enterCs = BuildWin32ControlState(rawControlKeyState, ctrl, shift, alt, enhanced: false);
            return FormatWin32KeyPair(VkReturn, scanCode != 0 ? scanCode : ScanEnter, '\r', enterCs);
        }

        var isTab = vk == VkTab || (vk == 0 && ch == '\t');
        if (isTab)
        {
            if (!ctrl && !shift && !alt)
            {
                return "\t";
            }

            var tabCs = BuildWin32ControlState(rawControlKeyState, ctrl, shift, alt, enhanced: false);
            // uc=0 matches xterm.js win32-input-mode: ConPTY delivers VK_TAB+SHIFT to ReadConsoleInputW
            // and translates it to CSI Z (BackTab) for VT-input children.
            return FormatWin32KeyPair(VkTab, scanCode != 0 ? scanCode : ScanTab, '\0', tabCs);
        }

        // Plain printable characters (including Shift+letter, symbols, and Hangul/CJK IME commits):
        // send UTF-8 directly so ConPTY preserves IME text and synthesizes Shift on uppercase ASCII.
        if (!ctrl && !alt && ch != '\0' && !char.IsControl(ch) && !IsSpecialWin32Key(vk))
        {
            if (vk == VkSpace && shift)
            {
                var spaceCs = BuildWin32ControlState(rawControlKeyState, ctrl, shift, alt, enhanced: false);
                return FormatWin32KeyPair(VkSpace, scanCode != 0 ? scanCode : ScanSpace, ' ', spaceCs);
            }

            return ch.ToString();
        }

        if (IsSpecialWin32Key(vk))
        {
            var enhanced = IsEnhancedNavKey(vk);
            var cs = BuildWin32ControlState(rawControlKeyState, ctrl, shift, alt, enhanced);
            var sc = scanCode != 0 ? scanCode : DefaultScanCode(vk);
            var uc = vk switch
            {
                VkBack => '\b',
                VkEscape => '\x1b',
                _ => '\0'
            };
            return FormatWin32KeyPair(vk, sc, uc, cs);
        }

        // Ctrl / Alt modified keys (e.g. Ctrl+C, Ctrl+Shift+A, Alt+J, Ctrl+Space).
        if ((ctrl || alt) && vk != 0)
        {
            var cs = BuildWin32ControlState(rawControlKeyState, ctrl, shift, alt, enhanced: false);
            var uc = ch;
            if (uc == '\0' && ctrl && !alt && vk >= 0x41 && vk <= 0x5A)
            {
                uc = (char)(vk - 0x40);
            }

            return FormatWin32KeyPair(vk, scanCode, uc, cs);
        }

        return ch != '\0' ? ch.ToString() : string.Empty;
    }

    private static string EncodeLegacyVtKey(
        ushort vk,
        char ch,
        bool ctrl,
        bool shift,
        bool alt,
        bool agentActive,
        bool appCursorKeys,
        int osBuild)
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

        var mod = XtermModifier(ctrl, shift, alt);
        if (TryEncodeCsiSpecialKey(vk, mod, appCursorKeys, includeFunctionKeys: false, out var special))
        {
            return special;
        }

        return vk switch
        {
            VkReturn => "\r",
            VkBack => alt ? "\x1b\x7f" : "\x7f",
            VkEscape => "\x1b",
            _ when ctrl && vk >= 0x41 && vk <= 0x5A => (alt ? "\x1b" : string.Empty) + (char)(vk - 0x40),
            _ when alt && ch != '\0' => "\x1b" + ch,
            _ => ch != '\0' ? ch.ToString() : string.Empty
        };
    }

    private static bool TryEncodeCsiSpecialKey(ushort vk, int mod, bool appCursorKeys, bool includeFunctionKeys, out string seq)
    {
        seq = string.Empty;
        char letter = vk switch
        {
            VkUp => 'A',
            VkDown => 'B',
            VkRight => 'C',
            VkLeft => 'D',
            VkHome => 'H',
            VkEnd => 'F',
            _ => '\0'
        };
        if (letter != '\0')
        {
            if (mod > 1)
            {
                seq = $"\x1b[1;{mod}{letter}";
            }
            else
            {
                var isArrow = vk is VkUp or VkDown or VkRight or VkLeft;
                seq = appCursorKeys && isArrow ? $"\x1bO{letter}" : $"\x1b[{letter}";
            }
            return true;
        }

        int tildeCode = vk switch
        {
            VkInsert => 2,
            VkDelete => 3,
            VkPrior => 5,
            VkNext => 6,
            _ => 0
        };
        if (tildeCode != 0)
        {
            seq = mod > 1 ? $"\x1b[{tildeCode};{mod}~" : $"\x1b[{tildeCode}~";
            return true;
        }

        if (includeFunctionKeys && vk >= VkF1 && vk <= VkF12)
        {
            if (vk <= VkF1 + 3)
            {
                var fLetter = (char)('P' + (vk - VkF1));
                seq = mod > 1 ? $"\x1b[1;{mod}{fLetter}" : $"\x1bO{fLetter}";
                return true;
            }

            int fNum = (vk - VkF1) switch
            {
                4 => 15,
                5 => 17,
                6 => 18,
                7 => 19,
                8 => 20,
                9 => 21,
                10 => 23,
                11 => 24,
                _ => 0
            };
            if (fNum != 0)
            {
                seq = mod > 1 ? $"\x1b[{fNum};{mod}~" : $"\x1b[{fNum}~";
                return true;
            }
        }

        return false;
    }

    private static bool TryGetUnshiftedAsciiCode(ushort vk, char ch, out int baseCode, out int shiftedCode)
    {
        if (vk >= 0x41 && vk <= 0x5A)
        {
            baseCode = 'a' + (vk - 0x41);
            shiftedCode = 'A' + (vk - 0x41);
            return true;
        }

        if (vk >= 0x30 && vk <= 0x39)
        {
            baseCode = '0' + (vk - 0x30);
            shiftedCode = ch >= 0x21 && ch <= 0x7E ? ch : baseCode;
            return true;
        }

        if (ch >= 0x21 && ch <= 0x7E)
        {
            baseCode = char.ToLowerInvariant(ch);
            shiftedCode = ch;
            return true;
        }

        baseCode = 0;
        shiftedCode = 0;
        return false;
    }

    private static bool IsSpecialWin32Key(ushort vk) =>
        vk is VkBack or VkEscape or VkPrior or VkNext or VkEnd or VkHome
            or VkLeft or VkUp or VkRight or VkDown or VkInsert or VkDelete
        || (vk >= VkF1 && vk <= VkF12);

    private static bool IsEnhancedNavKey(ushort vk) =>
        vk is VkPrior or VkNext or VkEnd or VkHome or VkLeft or VkUp or VkRight or VkDown or VkInsert or VkDelete;

    private static ushort DefaultScanCode(ushort vk) => vk switch
    {
        VkEscape => ScanEsc,
        VkBack => ScanBack,
        VkTab => ScanTab,
        VkReturn => ScanEnter,
        VkSpace => ScanSpace,
        VkHome => ScanHome,
        VkUp => ScanUp,
        VkPrior => ScanPrior,
        VkLeft => ScanLeft,
        VkRight => ScanRight,
        VkEnd => ScanEnd,
        VkDown => ScanDown,
        VkNext => ScanNext,
        VkInsert => ScanInsert,
        VkDelete => ScanDelete,
        _ => 0
    };

    private static uint BuildWin32ControlState(uint rawControlKeyState, bool ctrl, bool shift, bool alt, bool enhanced)
    {
        var cs = rawControlKeyState & (RightAltPressed | LeftAltPressed | RightCtrlPressed | LeftCtrlPressed | ShiftPressed | EnhancedKey);
        if (shift) cs |= ShiftPressed;
        else cs &= ~ShiftPressed;

        if (ctrl && (cs & (LeftCtrlPressed | RightCtrlPressed)) == 0) cs |= LeftCtrlPressed;
        else if (!ctrl) cs &= ~(LeftCtrlPressed | RightCtrlPressed);

        if (alt && (cs & (LeftAltPressed | RightAltPressed)) == 0) cs |= LeftAltPressed;
        else if (!alt) cs &= ~(LeftAltPressed | RightAltPressed);

        if (enhanced) cs |= EnhancedKey;
        return cs;
    }

    private static string FormatWin32KeyPair(ushort vk, ushort scanCode, char unicodeChar, uint controlState) =>
        $"\x1b[{vk};{scanCode};{(int)unicodeChar};1;{controlState};1_\x1b[{vk};{scanCode};{(int)unicodeChar};0;{controlState};1_";

    /// <summary>
    /// What one console key press becomes on its way to a pane. The TUI and `pylon doctor --keys` both
    /// use it, so the diagnosis shows exactly what the TUI would send. Empty when the key sends nothing.
    /// </summary>
    /// <param name="vk">Windows virtual key code.</param>
    /// <param name="ch">The character the console gave for the key ('\0' when none).</param>
    public static string FromKey(ushort vk, char ch, bool ctrl, bool shift, bool alt, bool agentActive, int osBuild) =>
        EncodeLegacyVtKey(vk, ch, ctrl, shift, alt, agentActive, appCursorKeys: false, osBuild);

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
