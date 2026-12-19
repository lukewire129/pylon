using Pylon.Cli;
using Pylon.Core.Terminal;

namespace Pylon.Tests;

public sealed class TerminalPasteTests
{
    [Fact]
    public void Encode_WrapsMultilinePaste_WhenBracketedPasteIsOn()
    {
        var encoded = TerminalPaste.Encode("hello\nworld\r\n", bracketedPaste: true);

        Assert.Equal("\x1b[200~hello\rworld\r\x1b[201~", encoded);
        Assert.StartsWith(TerminalPaste.BeginMarker, encoded);
        Assert.EndsWith(TerminalPaste.EndMarker, encoded);
    }

    [Fact]
    public void Encode_DoesNotWrap_WhenBracketedPasteIsOff_ButStillNormalisesNewlines()
    {
        var encoded = TerminalPaste.Encode("hello\nworld", bracketedPaste: false);

        Assert.Equal("hello\rworld", encoded);
        Assert.DoesNotContain("\x1b[200~", encoded);
        Assert.DoesNotContain("\x1b[201~", encoded);
    }

    [Fact]
    public void Encode_StripsNestedPasteMarkers_SoClipboardCannotBreakOut()
    {
        var encoded = TerminalPaste.Encode("a\x1b[201~\nb", bracketedPaste: true);

        Assert.Equal("\x1b[200~a\rb\x1b[201~", encoded);
    }

    [Fact]
    public void NormalEnter_StaysASingleCarriageReturn_AndIsNotAPasteBurst()
    {
        Assert.Equal("\r", TerminalKeys.FromKey(0x0D, '\r', ctrl: false, shift: false, alt: false, agentActive: true));
        Assert.False(TuiPasteBurst.IsMultilineBurst("\r"));
        Assert.False(TuiPasteBurst.IsMultilineBurst("a"));
        Assert.False(TuiPasteBurst.IsMultilineBurst("한글"));
    }

    [Fact]
    public void ShiftEnter_AndShiftTab_AreUnchangedByPasteHelpers()
    {
        Assert.Equal(TerminalKeys.EscEnter, TerminalKeys.FromKey(0x0D, '\r', ctrl: false, shift: true, alt: false, agentActive: true));
        Assert.Equal(TerminalKeys.BackTab, TerminalKeys.FromKey(0x09, '\0', ctrl: false, shift: true, alt: false, agentActive: false));
    }

    [Fact]
    public void MultilineBurst_RequiresTwoCharsAndANewline()
    {
        Assert.True(TuiPasteBurst.IsMultilineBurst("hello\rworld"));
        Assert.True(TuiPasteBurst.IsMultilineBurst("a\nb"));
        Assert.False(TuiPasteBurst.IsMultilineBurst("hello world"));
    }

    [Fact]
    public void ClipboardPasteShortcut_IsCtrlV_WithoutAlt()
    {
        Assert.True(TuiPasteBurst.IsClipboardPasteShortcut(0x56, ctrl: true, alt: false));
        Assert.False(TuiPasteBurst.IsClipboardPasteShortcut(0x56, ctrl: false, alt: false));
        Assert.False(TuiPasteBurst.IsClipboardPasteShortcut(0x56, ctrl: true, alt: true));
        Assert.False(TuiPasteBurst.IsClipboardPasteShortcut(0x42, ctrl: true, alt: false));
    }
}
