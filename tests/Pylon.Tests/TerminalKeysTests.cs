using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Terminal;
using Xunit;

namespace Pylon.Tests;

public sealed class TerminalKeysTests
{
    [Fact]
    public void ShiftEnter_IsNeverPlainEnter()
    {
        foreach (var agentActive in new[] { true, false })
        {
            foreach (var build in new[] { 19045, 22000, 26100 })
            {
                Assert.NotEqual("\r", TerminalKeys.ShiftEnter(agentActive, build));
            }
        }
    }

    [Fact]
    public void ShiftEnter_InAgent_IsEscEnter()
    {
        Assert.Equal("\x1b\r", TerminalKeys.ShiftEnter(agentActive: true, osBuild: 26100));
    }

    // agy submits on the win32 Shift+Enter key event; it adds a line only on ESC+CR, like the other agents.
    [Fact]
    public void ShiftEnter_InAgy_IsEscEnter()
    {
        Assert.True(TerminalKeys.UsesEscEnter(AgentType.Agy));
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.ShiftEnter(TerminalKeys.UsesEscEnter(AgentType.Agy), osBuild: 26100));
        Assert.False(TerminalKeys.UsesEscEnter(null));
    }

    [Fact]
    public void ShiftEnter_InShell_IsKeyEventOnWindows11_AndEscEnterBefore()
    {
        Assert.Equal(TerminalKeys.Win32ShiftEnter, TerminalKeys.ShiftEnter(agentActive: false, osBuild: 22000));
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.ShiftEnter(agentActive: false, osBuild: 19045));
    }

    // Through a real ConPTY + PowerShell: the first line must not run until the plain Enter.
    [Fact]
    public async Task ShiftEnter_InRealShell_AddsALine_InsteadOfRunning()
    {
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build < 22000)
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "pylon-shift-enter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var output = new System.Text.StringBuilder();
            using var session = new Pylon.Core.Services.PowerShellSession(new Pylon.Core.Services.PowerShellSessionOptions(
                tempDir, new Dictionary<string, string>(), InitialCols: 100, InitialRows: 28));
            session.OutputReceived += (_, chunk) => { lock (output) { output.Append(chunk); } };
            session.Start();

            string Snapshot() { lock (output) { return output.ToString(); } }
            async Task<bool> WaitForAsync(string text, int ms)
            {
                for (var waited = 0; waited < ms; waited += 100)
                {
                    if (Snapshot().Contains(text, StringComparison.Ordinal)) return true;
                    await Task.Delay(100);
                }
                return Snapshot().Contains(text, StringComparison.Ordinal);
            }

            await Task.Delay(2500); // prompt + PSReadLine ready
            await session.SendInputAsync("'SE_' + (40+2)");
            await session.SendInputAsync(TerminalKeys.Win32ShiftEnter);
            Assert.False(await WaitForAsync("SE_42", 2000), "Shift+Enter ran the line:\n" + Snapshot());

            await session.SendInputAsync("'TW_' + (40+3)\r");
            Assert.True(await WaitForAsync("TW_43", 10000), "second line did not run:\n" + Snapshot());
            Assert.True(await WaitForAsync("SE_42", 3000), "first line was lost:\n" + Snapshot());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FromKey_MapsEnterVariants()
    {
        const ushort enter = 0x0D;
        Assert.Equal("\r", TerminalKeys.FromKey(enter, '\r', ctrl: false, shift: false, alt: false, agentActive: true, osBuild: 26100));
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(enter, '\r', false, shift: true, false, agentActive: true, osBuild: 26100));
        Assert.Equal(TerminalKeys.Win32ShiftEnter, TerminalKeys.FromKey(enter, '\r', false, shift: true, false, agentActive: false, osBuild: 26100));
        // Alt+Enter (also what ConPTY delivers when a host terminal maps Shift+Enter to ESC+CR) must stay ESC+CR.
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(enter, '\r', ctrl: false, shift: false, alt: true, agentActive: true, osBuild: 26100));
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(enter, '\r', ctrl: false, shift: false, alt: true, agentActive: false, osBuild: 26100));
        // IME-synthesized Shift+Enter where vk is 0 but ch is '\r' still maps to ShiftEnter.
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(0, '\r', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));
        // Ctrl+Shift+Enter and Alt+Shift+Enter are not "new line": they stay a plain Enter as before.
        Assert.Equal("\r", TerminalKeys.FromKey(enter, '\r', ctrl: true, shift: true, alt: false, agentActive: true, osBuild: 26100));
    }

    [Fact]
    public void FromKey_MapsArrowsCtrlLettersAndText()
    {
        Assert.Equal("\x1b[A", TerminalKeys.FromKey(0x26, '\0', false, false, false, false, 26100));
        Assert.Equal("\x03", TerminalKeys.FromKey(0x43, '\x03', ctrl: true, false, false, false, 26100));
        Assert.Equal("한", TerminalKeys.FromKey(0, '한', false, false, false, false, 26100));
        Assert.Equal("A", TerminalKeys.FromKey(0x41, 'A', false, shift: true, false, false, 26100));
        Assert.Equal("", TerminalKeys.FromKey(0x70, '\0', false, false, false, false, 26100)); // F1: nothing sent
    }

    [Fact]
    public void FromKey_MapsTabAndShiftTab()
    {
        const ushort tab = 0x09;
        // Plain Tab stays HT, whether the console gave '\t' or no character.
        Assert.Equal("\t", TerminalKeys.FromKey(tab, '\t', ctrl: false, shift: false, alt: false, agentActive: true, osBuild: 26100));
        Assert.Equal("\t", TerminalKeys.FromKey(tab, '\0', ctrl: false, shift: false, alt: false, agentActive: false, osBuild: 26100));
        // Shift+Tab is backtab for both the shell and an agent TUI; agentActive does not change it.
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.FromKey(tab, '\0', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.FromKey(tab, '\t', ctrl: false, shift: true, alt: false, agentActive: false, osBuild: 26100));
        Assert.Equal("\x1b[Z", TerminalKeys.BackTab);
        // Hosts that only deliver the character still count as Tab when Shift is set and vk is missing.
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.FromKey(0, '\t', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));
        Assert.Equal("\t", TerminalKeys.FromKey(0, '\t', ctrl: false, shift: false, alt: false, agentActive: true, osBuild: 26100));
    }

    [Theory]
    [InlineData(true, false, false)]   // Ctrl+Tab
    [InlineData(false, false, true)]   // Alt+Tab
    [InlineData(true, true, false)]    // Ctrl+Shift+Tab
    [InlineData(false, true, true)]    // Alt+Shift+Tab
    [InlineData(true, true, true)]     // Ctrl+Alt+Shift+Tab
    public void FromKey_TabWithCtrlOrAlt_StaysPlainTab(bool ctrl, bool shift, bool alt)
    {
        Assert.Equal("\t", TerminalKeys.FromKey(0x09, '\0', ctrl, shift, alt, agentActive: true, osBuild: 26100));
        Assert.Equal("\t", TerminalKeys.FromKey(0x09, '\t', ctrl, shift, alt, agentActive: false, osBuild: 19045));
    }

    [Fact]
    public void Describe_NamesControlCharacters()
    {
        Assert.Equal("ESC CR", TerminalKeys.Describe(TerminalKeys.EscEnter));
        Assert.Equal("ESC [A", TerminalKeys.Describe("\x1b[A"));
        Assert.Equal("ESC [Z", TerminalKeys.Describe(TerminalKeys.BackTab));
        Assert.Equal("TAB", TerminalKeys.Describe("\t"));
        Assert.Equal("^C", TerminalKeys.Describe("\x03"));
        Assert.Equal("(보내지 않음)", TerminalKeys.Describe(""));
    }

    // CSI Z written to ConPTY must reach a VT-input child as backtab, not as plain Tab.
    // win32-input-mode Shift+Tab is the GUI path; both should land as ESC [ Z for agent TUIs.
    [Fact]
    public async Task BackTab_ThroughConPty_ReachesVtChildAsCsiZ()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "pylon-backtab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dumpScript = Path.Combine(tempDir, "dump-vt-input.ps1");
            File.WriteAllText(dumpScript, """
                $src = @'
                using System;
                using System.Runtime.InteropServices;
                public static class VtDump {
                  [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int n);
                  [DllImport("kernel32.dll")] public static extern bool GetConsoleMode(IntPtr h, out uint m);
                  [DllImport("kernel32.dll")] public static extern bool SetConsoleMode(IntPtr h, uint m);
                  [DllImport("kernel32.dll", SetLastError=true)] public static extern bool ReadFile(IntPtr h, byte[] b, int n, out int r, IntPtr o);
                }
                '@
                Add-Type -TypeDefinition $src
                $h = [VtDump]::GetStdHandle(-10)
                [uint32]$mode = 0
                [void][VtDump]::GetConsoleMode($h, [ref]$mode)
                # Raw VT input, matching agent TUIs that read stdin as a byte stream.
                [void][VtDump]::SetConsoleMode($h, 0x0200)
                [Console]::Out.WriteLine('VTREADY')
                [Console]::Out.Flush()
                $buf = New-Object byte[] 32
                while ($true) {
                  $read = 0
                  [void][VtDump]::ReadFile($h, $buf, $buf.Length, [ref]$read, [IntPtr]::Zero)
                  if ($read -gt 0) {
                    $hex = -join ($buf[0..($read-1)] | ForEach-Object { $_.ToString('X2') })
                    [Console]::Out.WriteLine('GOT ' + $hex)
                    [Console]::Out.Flush()
                  }
                }
                """);

            var output = new System.Text.StringBuilder();
            using var session = new Pylon.Core.Services.PowerShellSession(new Pylon.Core.Services.PowerShellSessionOptions(
                tempDir,
                new Dictionary<string, string>(),
                StartupCommand: $"& '{dumpScript.Replace("'", "''")}'",
                InitialCols: 100,
                InitialRows: 28));
            session.OutputReceived += (_, chunk) => { lock (output) { output.Append(chunk); } };
            session.Start();

            string Snapshot() { lock (output) { return output.ToString(); } }
            async Task<bool> WaitForAsync(string text, int ms)
            {
                for (var waited = 0; waited < ms; waited += 100)
                {
                    if (Snapshot().Contains(text, StringComparison.Ordinal)) return true;
                    await Task.Delay(100);
                }
                return Snapshot().Contains(text, StringComparison.Ordinal);
            }

            Assert.True(await WaitForAsync("VTREADY", 15000), "VT dump child did not start:\n" + Snapshot());

            await session.SendInputAsync("\t");
            Assert.True(await WaitForAsync("GOT 09", 5000), "plain Tab did not arrive as HT:\n" + Snapshot());

            await session.SendInputAsync(TerminalKeys.BackTab);
            Assert.True(await WaitForAsync("GOT 1B5B5A", 5000), "CSI Z did not arrive as backtab:\n" + Snapshot());

            // GUI xterm.js win32-input-mode: VK_TAB press/release with SHIFT_PRESSED.
            await session.SendInputAsync("\x1b[9;15;0;1;16;1_\x1b[9;15;0;0;0;1_");
            var backTabCount = 0;
            for (var waited = 0; waited < 5000; waited += 100)
            {
                backTabCount = Snapshot().Split("GOT 1B5B5A").Length - 1;
                if (backTabCount >= 2) break;
                await Task.Delay(100);
            }
            Assert.True(backTabCount >= 2, "win32 Shift+Tab did not arrive as backtab:\n" + Snapshot());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShiftEnter_InShell_DoesNotCountAsRunningTheTypedLine()
    {
        var tracker = new AgentPresenceTracker();
        tracker.OnInput("claude");
        tracker.OnInput(TerminalKeys.ShiftEnter(agentActive: false, osBuild: 26100));

        Assert.Null(tracker.ActiveAgent);
    }

    [Fact]
    public void PresenceTracker_DetectsAgyTypedInWin32InputMode_WithKeyUpsAndBackspace()
    {
        var tracker = new AgentPresenceTracker();
        // Simulates xterm.js win32-input-mode typing: 'a', 'g', 'x', Backspace, 'y', Enter (with key-ups and Shift)
        tracker.OnInput("\x1b[65;30;97;1;0;1_\x1b[65;30;97;0;0;1_");
        tracker.OnInput("\x1b[71;34;103;1;0;1_\x1b[71;34;103;0;0;1_");
        tracker.OnInput("\x1b[88;45;120;1;0;1_\x1b[88;45;120;0;0;1_");
        tracker.OnInput("\x1b[8;14;8;1;0;1_\x1b[8;14;8;0;0;1_");
        tracker.OnInput("\x1b[16;42;0;1;16;1_\x1b[89;21;89;1;16;1_\x1b[89;21;89;0;16;1_\x1b[16;42;0;0;0;1_");
        Assert.Null(tracker.ActiveAgent);

        tracker.OnInput("\x1b[13;28;13;1;0;1_\x1b[13;28;13;0;0;1_");
        Assert.Equal(AgentType.Agy, tracker.ActiveAgent);
    }

    [Fact]
    public void PresenceTracker_DetectsAgyFromStartupBanner_AndResetsOnShellTitle()
    {
        var now = DateTimeOffset.Parse("2026-12-18T06:00:00Z");
        var tracker = new AgentPresenceTracker(AgentPresenceTracker.DefaultPromptResetGracePeriod, () => now);

        // Started via Up-Arrow history or Tab completion (no typed command), and agy emits no OSC title.
        tracker.OnOutput("\x1b[?2004h\x1b[>4;2m\x1b[>5u\r\n      Antigravity CLI 1.6.0\r\n");
        Assert.Equal(AgentType.Agy, tracker.ActiveAgent);

        // Exiting agy restores the shell's OSC title (even before the prompt chunk arrives).
        now = now.AddSeconds(2);
        tracker.OnOutput("\x1b]0;C:\\Program Files\\WindowsApps\\Microsoft.PowerShell\\pwsh.exe\x1b\\");
        Assert.Null(tracker.ActiveAgent);

        // Replaying an already-exited agy session ending at a shell prompt must not reactivate agy.
        tracker.OnOutput("Antigravity CLI 1.6.0\r\nPS C:\\repo> ");
        Assert.Null(tracker.ActiveAgent);
    }

    [Fact]
    public async Task TerminalTabViewModel_UsesEscEnter_ForWin32TypedAgy_AndEnhancedKeyboardTuis()
    {
        var factory = new FakePowerShellSessionFactory();
        var tab = new Pylon.Core.ViewModels.Features.Workspace.TerminalTabViewModel(
            "term:agy-test",
            "Terminal",
            Path.GetTempPath(),
            factory,
            new ImmediateUiDispatcher(),
            new Dictionary<string, string>());
        var session = Assert.Single(factory.CreatedSessions);

        Assert.False(tab.UsesEscEnterForShiftEnter);

        // 1. Typing "agy" + Enter via win32-input-mode (GUI xterm.js path) sets ActiveAgentType and UsesEscEnterForShiftEnter.
        await tab.SendRawInputAsync("\x1b[65;30;97;1;0;1_\x1b[65;30;97;0;0;1_");
        await tab.SendRawInputAsync("\x1b[71;34;103;1;0;1_\x1b[71;34;103;0;0;1_");
        await tab.SendRawInputAsync("\x1b[89;21;121;1;0;1_\x1b[89;21;121;0;0;1_");
        await tab.SendRawInputAsync("\x1b[13;28;13;1;0;1_\x1b[13;28;13;0;0;1_");

        Assert.Equal(AgentType.Agy, tab.ActiveAgentType);
        Assert.True(tab.UsesEscEnterForShiftEnter);

        // 2. Even if ActiveAgentType is cleared, an active Kitty/modifyOtherKeys TUI keeps UsesEscEnterForShiftEnter true until exit.
        tab.UpdateDetectedAgent(null);
        Assert.False(tab.UsesEscEnterForShiftEnter);

        session.EmitOutput("\x1b[>4;2m\x1b[>5u");
        Assert.True(tab.UsesEnhancedKeyboard);
        Assert.True(tab.UsesEscEnterForShiftEnter);

        session.EmitOutput("\x1b[>4m\x1b[<1u");
        Assert.False(tab.UsesEnhancedKeyboard);
        Assert.False(tab.UsesEscEnterForShiftEnter);
    }

    [Fact]
    public void ResolveVirtualKey_RecoversSpecialKeysFromScanCode_UnderKoreanImeProcessKey()
    {
        const ushort vkProcessKey = 0xE5;
        const ushort scanTab = 0x0F;
        const ushort scanEnter = 0x1C;
        const ushort scanEsc = 0x01;
        const ushort scanUp = 0x48;

        // Korean IME masking Shift+Tab as VK_PROCESSKEY with scan code 0x0F still becomes BackTab.
        var tabVk = TerminalKeys.ResolveVirtualKey(vkProcessKey, scanTab, '\0');
        Assert.Equal(0x09, tabVk);
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.FromKey(tabVk, '\0', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));

        // Shift+Enter, Esc, and arrows under VK_PROCESSKEY are also recovered.
        var enterVk = TerminalKeys.ResolveVirtualKey(vkProcessKey, scanEnter, '\0');
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(enterVk, '\0', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));
        Assert.Equal("\x1b", TerminalKeys.FromKey(TerminalKeys.ResolveVirtualKey(vkProcessKey, scanEsc, '\0'), '\0', false, false, false, true, 26100));
        Assert.Equal("\x1b[A", TerminalKeys.FromKey(TerminalKeys.ResolveVirtualKey(vkProcessKey, scanUp, '\0'), '\0', false, false, false, true, 26100));

        // Committed Hangul characters must NOT be clobbered by scan code resolution.
        var hangulVk = TerminalKeys.ResolveVirtualKey(vkProcessKey, scanTab, '한');
        Assert.Equal(vkProcessKey, hangulVk);
        Assert.Equal("한", TerminalKeys.FromKey(hangulVk, '한', false, false, false, true, 26100));
    }

    [Fact]
    public void TryTranslateVtKeySequence_TranslatesBackTabAndShiftEnterFromKittyAndModifyOtherKeys()
    {
        // Plain VT BackTab
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[Z", agentActive: true, osBuild: 26100, out var backTab));
        Assert.Equal(TerminalKeys.BackTab, backTab);

        // Kitty keyboard Shift+Tab (press, repeat, and release swallowed)
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[9;2u", agentActive: true, osBuild: 26100, out var kittyTab));
        Assert.Equal(TerminalKeys.BackTab, kittyTab);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[9;2:1u", agentActive: true, osBuild: 26100, out var kittyTabPress));
        Assert.Equal(TerminalKeys.BackTab, kittyTabPress);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[9;2:3u", agentActive: true, osBuild: 26100, out var kittyTabRelease));
        Assert.Equal(string.Empty, kittyTabRelease);

        // xterm modifyOtherKeys Shift+Tab
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[27;2;9~", agentActive: true, osBuild: 26100, out var mokTab));
        Assert.Equal(TerminalKeys.BackTab, mokTab);

        // Kitty and modifyOtherKeys Shift+Enter
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[13;2u", agentActive: true, osBuild: 26100, out var kittyEnterAgent));
        Assert.Equal(TerminalKeys.EscEnter, kittyEnterAgent);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[27;2;13~", agentActive: false, osBuild: 26100, out var mokEnterShell));
        Assert.Equal(TerminalKeys.Win32ShiftEnter, mokEnterShell);

        // Unrelated sequence is not claimed
        Assert.False(TerminalKeys.TryTranslateVtKeySequence("\x1b[A", agentActive: true, osBuild: 26100, out _));
    }

    [Fact]
    public void EncodeKey_KittyProtocol_EncodesShiftTabShiftEnterAndModifiedNavKeys()
    {
        var kittyAgy = new TerminalKeyboardState(Win32InputEnabled: true, KittyKeyboardFlags: 5, ModifyOtherKeysLevel: 2, AppCursorKeys: false);

        Assert.Equal("\x1b[9;2u", TerminalKeys.EncodeKey(0x09, 0x0F, '\0', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[13;2u", TerminalKeys.EncodeKey(0x0D, 0x1C, '\r', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[1;2A", TerminalKeys.EncodeKey(0x26, 0x48, '\0', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[1;2H", TerminalKeys.EncodeKey(0x24, 0x47, '\0', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[3;2~", TerminalKeys.EncodeKey(0x2E, 0x53, '\0', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[127;2u", TerminalKeys.EncodeKey(0x08, 0x0E, '\b', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[27u", TerminalKeys.EncodeKey(0x1B, 0x01, '\x1b', 0, ctrl: false, shift: false, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[99;5u", TerminalKeys.EncodeKey(0x43, 0x2E, '\x03', 0x08, ctrl: true, shift: false, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("\x1b[97:65;6u", TerminalKeys.EncodeKey(0x41, 0x1E, '\x01', 0x18, ctrl: true, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        // Plain shifted text and Hangul stay text under flags=5 (disambiguate + alternate keys).
        Assert.Equal("A", TerminalKeys.EncodeKey(0x41, 0x1E, 'A', 0x10, ctrl: false, shift: true, alt: false, kittyAgy, AgentType.Agy, 26100));
        Assert.Equal("한", TerminalKeys.EncodeKey(0, 0, '한', 0, ctrl: false, shift: false, alt: false, kittyAgy, AgentType.Agy, 26100));
    }

    [Fact]
    public void EncodeKey_ModifyOtherKeys_EncodesShiftEnterAndModifiedKeys()
    {
        var mok = new TerminalKeyboardState(Win32InputEnabled: true, KittyKeyboardFlags: 0, ModifyOtherKeysLevel: 2, AppCursorKeys: false);

        Assert.Equal("\x1b[27;2;13~", TerminalKeys.EncodeKey(0x0D, 0x1C, '\r', 0x10, ctrl: false, shift: true, alt: false, mok, AgentType.Agy, 26100));
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.EncodeKey(0x09, 0x0F, '\0', 0x10, ctrl: false, shift: true, alt: false, mok, AgentType.Agy, 26100));
        Assert.Equal("\x1b[1;2D", TerminalKeys.EncodeKey(0x25, 0x4B, '\0', 0x10, ctrl: false, shift: true, alt: false, mok, AgentType.Agy, 26100));
    }

    [Fact]
    public void EncodeKey_Win32InputMode_PreservesShiftForGrokAndShell_AndUsesEscEnterForLegacyClaude()
    {
        var win32Only = new TerminalKeyboardState(Win32InputEnabled: true, KittyKeyboardFlags: 0, ModifyOtherKeysLevel: 0, AppCursorKeys: false);

        // Grok (crossterm / ReadConsoleInputW): gets real win32 Shift+Enter, Shift+Tab, and Shift+Up.
        Assert.Equal(TerminalKeys.Win32ShiftEnter, TerminalKeys.EncodeKey(0x0D, 0x1C, '\r', 0x10, ctrl: false, shift: true, alt: false, win32Only, AgentType.Grok, 26100));
        Assert.Equal(TerminalKeys.Win32ShiftTab, TerminalKeys.EncodeKey(0x09, 0x0F, '\0', 0x10, ctrl: false, shift: true, alt: false, win32Only, AgentType.Grok, 26100));
        Assert.Equal("\x1b[38;72;0;1;272;1_\x1b[38;72;0;0;272;1_", TerminalKeys.EncodeKey(0x26, 0x48, '\0', 0x110, ctrl: false, shift: true, alt: false, win32Only, AgentType.Grok, 26100));

        // Legacy VT Claude (without Kitty): Shift+Enter falls back to ESC+CR, while Shift+Tab uses Win32ShiftTab (ConPTY -> CSI Z).
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.EncodeKey(0x0D, 0x1C, '\r', 0x10, ctrl: false, shift: true, alt: false, win32Only, AgentType.Claude, 26100));
        Assert.Equal(TerminalKeys.Win32ShiftTab, TerminalKeys.EncodeKey(0x09, 0x0F, '\0', 0x10, ctrl: false, shift: true, alt: false, win32Only, AgentType.Claude, 26100));

        // Plain uppercase and Korean IME characters pass through directly as text.
        Assert.Equal("A", TerminalKeys.EncodeKey(0x41, 0x1E, 'A', 0x10, ctrl: false, shift: true, alt: false, win32Only, AgentType.Grok, 26100));
        Assert.Equal("한", TerminalKeys.EncodeKey(0, 0, '한', 0, ctrl: false, shift: false, alt: false, win32Only, AgentType.Grok, 26100));
    }

    [Fact]
    public void EncodeKey_LegacyVtFallback_PreservesShiftOnNavigationKeys()
    {
        var plainVt = new TerminalKeyboardState(Win32InputEnabled: false, KittyKeyboardFlags: 0, ModifyOtherKeysLevel: 0, AppCursorKeys: false);

        Assert.Equal("\x1b[1;2A", TerminalKeys.EncodeKey(0x26, 0x48, '\0', 0x10, ctrl: false, shift: true, alt: false, plainVt, null, 26100));
        Assert.Equal("\x1b[1;2H", TerminalKeys.EncodeKey(0x24, 0x47, '\0', 0x10, ctrl: false, shift: true, alt: false, plainVt, null, 26100));
        Assert.Equal("\x1b[3;2~", TerminalKeys.EncodeKey(0x2E, 0x53, '\0', 0x10, ctrl: false, shift: true, alt: false, plainVt, null, 26100));
        Assert.Equal("\x1b[1;2A", TerminalKeys.FromKey(0x26, '\0', ctrl: false, shift: true, alt: false, agentActive: true, osBuild: 26100));
    }

    [Fact]
    public void TryTranslateVtKeySequence_ProtocolAware_PreservesKittyAndWin32Modes()
    {
        var kitty = new TerminalKeyboardState(Win32InputEnabled: true, KittyKeyboardFlags: 5, ModifyOtherKeysLevel: 2, AppCursorKeys: false);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[9;2u", kitty, AgentType.Agy, 26100, out var kittyTab));
        Assert.Equal("\x1b[9;2u", kittyTab);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[Z", kitty, AgentType.Agy, 26100, out var backTabToKitty));
        Assert.Equal("\x1b[9;2u", backTabToKitty);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[13;2u", kitty, AgentType.Agy, 26100, out var kittyEnter));
        Assert.Equal("\x1b[13;2u", kittyEnter);

        var win32 = new TerminalKeyboardState(Win32InputEnabled: true, KittyKeyboardFlags: 0, ModifyOtherKeysLevel: 0, AppCursorKeys: false);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[Z", win32, AgentType.Grok, 26100, out var win32Tab));
        Assert.Equal(TerminalKeys.Win32ShiftTab, win32Tab);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[13;2u", win32, AgentType.Grok, 26100, out var grokEnter));
        Assert.Equal(TerminalKeys.Win32ShiftEnter, grokEnter);
        Assert.True(TerminalKeys.TryTranslateVtKeySequence("\x1b[13;2u", win32, AgentType.Claude, 26100, out var claudeEnter));
        Assert.Equal(TerminalKeys.EscEnter, claudeEnter);
    }

    [Fact]
    public void PresenceTracker_DetectsGrokFromCommandAndTitle_AndUsesWin32ShiftEnter()
    {
        var tracker = new AgentPresenceTracker();
        tracker.OnInput("grok\r");
        Assert.Equal(AgentType.Grok, tracker.ActiveAgent);
        Assert.False(TerminalKeys.UsesEscEnter(AgentType.Grok));

        Assert.Equal(AgentType.Grok, TerminalTranscriptBuffer.TryDetectAgentFromTitle("Grok Build CLI"));
    }
}
