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
    public void Describe_NamesControlCharacters()
    {
        Assert.Equal("ESC CR", TerminalKeys.Describe(TerminalKeys.EscEnter));
        Assert.Equal("ESC [A", TerminalKeys.Describe("\x1b[A"));
        Assert.Equal("^C", TerminalKeys.Describe("\x03"));
        Assert.Equal("(보내지 않음)", TerminalKeys.Describe(""));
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
}
