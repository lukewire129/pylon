using Pylon.Core.Domain;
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
}
