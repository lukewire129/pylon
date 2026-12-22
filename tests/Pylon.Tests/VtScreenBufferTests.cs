using System.Text;
using System.Text.RegularExpressions;
using Pylon.Core.Terminal;

namespace Pylon.Tests;

public sealed class VtScreenBufferTests
{
    private static string Row(VtScreenBuffer b, int row)
    {
        var sb = new StringBuilder();
        b.RenderRow(sb, row, b.Cols);
        return Regex.Replace(sb.ToString(), @"\x1b\[[0-9;?]*m", string.Empty).TrimEnd();
    }

    [Fact]
    public void FullWidthLine_DefersWrap_SoNextGlyphStartsNextRow()
    {
        // Claude Code draws a separator exactly as wide as the terminal, then the prompt without a newline.
        var b = new VtScreenBuffer(10, 4);
        b.Feed(new string('─', 10) + "\x1b[m❯ hi");

        Assert.Equal(new string('─', 10), Row(b, 0));
        Assert.Equal("❯ hi", Row(b, 1));
        Assert.Equal((1, 4), (b.CursorRow, b.CursorCol));
    }

    [Fact]
    public void FullWidthLine_FollowedByCrLf_DoesNotInsertBlankRow()
    {
        var b = new VtScreenBuffer(5, 4);
        b.Feed("abcde\r\nfg");

        Assert.Equal("abcde", Row(b, 0));
        Assert.Equal("fg", Row(b, 1));
    }

    [Fact]
    public void AlternateScreen_RestoresShellScreenAndCursor_AndTracksMouseMode()
    {
        var b = new VtScreenBuffer(20, 5);
        b.Feed("PS C:\\> claude\r\n");
        b.Feed("\x1b[?1049h\x1b[2J\x1b[?1000h\x1b[?1006h\x1b[Hagent ui");

        Assert.True(b.IsAlternateScreen);
        Assert.True(b.MouseTrackingEnabled);
        Assert.True(b.MouseSgrEncoding);
        Assert.Equal("agent ui", Row(b, 0));

        b.Feed("\x1b[?1006l\x1b[?1000l\x1b[?1049l");

        Assert.False(b.IsAlternateScreen);
        Assert.False(b.MouseTrackingEnabled);
        Assert.Equal("PS C:\\> claude", Row(b, 0));
        Assert.Equal((1, 0), (b.CursorRow, b.CursorCol));
    }

    [Fact]
    public void Scrollback_ViewportScrollsAndStaysPutWhileOutputArrives()
    {
        var b = new VtScreenBuffer(20, 3);
        for (var i = 1; i <= 10; i++) b.Feed($"line {i}\r\n");

        Assert.True(b.ScrollViewport(3));
        Assert.Equal("line 6", Row(b, 0));

        b.Feed("more\r\n");
        Assert.Equal("line 6", Row(b, 0));

        b.ResetViewport();
        Assert.Equal(0, b.ScrollOffset);
        Assert.Equal("more", Row(b, 1));
    }

    [Fact]
    public void CharsetAndDcsSequences_AreNotPrinted()
    {
        var b = new VtScreenBuffer(20, 3);
        b.Feed("\x1b(Bok\x1bP+q544e\x1b\\!");

        Assert.Equal("ok!", Row(b, 0));
    }

    [Fact]
    public void WideGlyphs_OccupyTwoColumns_IncludingSurrogatePairs()
    {
        var b = new VtScreenBuffer(10, 2);
        b.Feed("한글😀a");

        Assert.Equal(7, b.CursorCol);
        Assert.Equal("한글😀a", Row(b, 0));
    }

    private static string RawRow(VtScreenBuffer b, int row)
    {
        var sb = new StringBuilder();
        b.RenderRow(sb, row, b.Cols);
        return sb.ToString();
    }

    [Fact]
    public void Sgr_AccumulatesAcrossDeltas_SoNextRowKeepsColor()
    {
        // Claude: orange fg, bold on, bold off -> text on the next row must still be orange.
        var b = new VtScreenBuffer(10, 3);
        b.Feed("\x1b[38;2;215;119;87mA\x1b[1mB\x1b[22m\r\nC");

        Assert.StartsWith("\x1b[0;38;2;215;119;87mA\x1b[0;1;38;2;215;119;87mB", RawRow(b, 0));
        Assert.StartsWith("\x1b[0;38;2;215;119;87mC", RawRow(b, 1));
    }

    [Fact]
    public void Sgr_ResetsAndColonForms()
    {
        var b = new VtScreenBuffer(10, 2);
        b.Feed("\x1b[48:2::1:2:3;4mX\x1b[24;49mY\x1b[mZ");

        var row = RawRow(b, 0);
        Assert.Contains("\x1b[0;4;48;2;1;2;3mX", row);
        Assert.Contains("\x1b[0mY", row); // underline and bg cleared -> plain
        Assert.Contains("YZ", row);
    }

    private static VtScreenBuffer RoundTrip(VtScreenBuffer source)
    {
        var copy = new VtScreenBuffer(source.Cols, source.Rows);
        copy.Feed(source.Serialize());
        return copy;
    }

    private static string AllRows(VtScreenBuffer b) =>
        string.Join("\n", Enumerable.Range(0, b.Rows).Select(r => Row(b, r)));

    private static string RenderedRows(VtScreenBuffer b)
    {
        var sb = new StringBuilder();
        for (var r = 0; r < b.Rows; r++)
        {
            b.RenderRow(sb, r, b.Cols);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    [Fact]
    public void Serialize_ReproducesScreenColorsCursorAndScrollback()
    {
        var b = new VtScreenBuffer(20, 4);
        for (var i = 1; i <= 8; i++)
        {
            b.Feed($"line {i}\r\n");
        }

        b.Feed("\x1b[1;38;2;255;100;0m한글\x1b[22m 색\x1b[0m end");
        b.Feed("\x1b[2;3H\x1b[44mX\x1b[0m");
        b.Feed("\x1b[4;5H");

        var copy = RoundTrip(b);

        Assert.Equal(RenderedRows(b), RenderedRows(copy));
        Assert.Equal((b.CursorRow, b.CursorCol), (copy.CursorRow, copy.CursorCol));
        Assert.Equal(b.GetPlainText(), copy.GetPlainText());
        Assert.Contains("line 1", copy.GetPlainText());
    }

    [Fact]
    public void Serialize_KeepsTheMainScreenUnderTheAlternateScreen()
    {
        var b = new VtScreenBuffer(20, 4);
        b.Feed("PS C:\\> claude\r\n");
        b.Feed("\x1b[?1049h\x1b[H\x1b[2J\x1b[7m TUI \x1b[0m\x1b[3;2Hbody\x1b[?25l");

        var copy = RoundTrip(b);

        Assert.True(copy.IsAlternateScreen);
        Assert.False(copy.CursorVisible);
        Assert.Equal(AllRows(b), AllRows(copy));
        Assert.True(copy.IsInverseCell(0, 1));

        // When the program exits, the shell screen and its cursor come back as they were.
        b.Feed("\x1b[?1049l\x1b[?25h");
        copy.Feed("\x1b[?1049l\x1b[?25h");
        Assert.Equal(AllRows(b), AllRows(copy));
        Assert.Equal((b.CursorRow, b.CursorCol), (copy.CursorRow, copy.CursorCol));
    }

    [Fact]
    public void Serialize_RestoresInputModesTitleAndScrollRegion()
    {
        var b = new VtScreenBuffer(20, 6);
        b.Feed("\x1b]0;agent title\x07\x1b[?9001h\x1b[?2004h\x1b[?1004h\x1b[?1h\x1b[?1002h\x1b[?1006h\x1b[5 q\x1b[2;5r");

        var snapshot = b.Serialize();
        var copy = RoundTrip(b);

        Assert.Equal("agent title", copy.Title);
        Assert.Contains("\x1b[?9001h", snapshot);
        Assert.Contains("\x1b[?2004h", snapshot);
        Assert.Contains("\x1b[?1004h", snapshot);
        Assert.Contains("\x1b[?1h", snapshot);
        Assert.Contains("\x1b[5 q", snapshot);
        Assert.Contains("\x1b[2;5r", snapshot);
        Assert.True(copy.MouseTrackingEnabled);
        Assert.True(copy.MouseSgrEncoding);
        Assert.Equal(snapshot, copy.Serialize());
    }

    [Fact]
    public void Serialize_KeepsTheSgrAProgramIsStillWritingWith_AndEndsAtTheCursor()
    {
        var b = new VtScreenBuffer(20, 3);
        b.Feed("ab\x1b[31m");

        var copy = RoundTrip(b);
        copy.Feed("c");
        b.Feed("c");

        Assert.Equal(RenderedRows(b), RenderedRows(copy));
    }

    [Fact]
    public void Serialize_WideGlyphInTheLastColumns_StaysOnItsRow()
    {
        var b = new VtScreenBuffer(10, 3);
        b.Feed("12345678한\r\nnext");

        var copy = RoundTrip(b);

        Assert.Equal(AllRows(b), AllRows(copy));
        Assert.Equal((b.CursorRow, b.CursorCol), (copy.CursorRow, copy.CursorCol));
    }

    [Fact]
    public void Serialize_LeavesSoftWrapsToTheReceiver_ButKeepsHardBreaks()
    {
        var b = new VtScreenBuffer(10, 5);
        b.Feed("0123456789abcde\r\n");          // one long line, wrapped by the terminal
        b.Feed(new string('-', 10) + "\r\n\r\nx"); // a full-width line, a hard break, an empty row

        var snapshot = b.Serialize();
        var copy = RoundTrip(b);

        Assert.Contains("0123456789abcde", snapshot);
        Assert.Equal(AllRows(b), AllRows(copy));
        Assert.Equal((b.CursorRow, b.CursorCol), (copy.CursorRow, copy.CursorCol));
    }

    [Fact]
    public void Serialize_KeepsOnlyTheHistoryItWasToldTo()
    {
        var b = new VtScreenBuffer(10, 3, maxScrollback: 2);
        b.Feed("a\r\nb\r\nc\r\nd\r\ne\r\nf");

        var copy = RoundTrip(b);

        Assert.Equal("b\nc\nd\ne\nf", copy.GetPlainText());
    }

    [Fact]
    public void Reset_ForgetsScreenModesAndTitle()
    {
        var b = new VtScreenBuffer(20, 3);
        b.Feed("\x1b]2;t\x07\x1b[?9001h\x1b[>4;2m\x1b[>5uhello\x1b[?1049h");
        Assert.True(b.UsesEnhancedKeyboard);
        b.Reset();

        Assert.Null(b.Title);
        Assert.False(b.IsAlternateScreen);
        Assert.False(b.UsesEnhancedKeyboard);
        Assert.Equal(string.Empty, b.GetPlainText());
        Assert.DoesNotContain("9001", b.Serialize());
    }

    [Fact]
    public void EnhancedKeyboardModes_TrackKittyAndModifyOtherKeys_AndRoundTripInInputModes()
    {
        var b = new VtScreenBuffer(40, 5);
        Assert.False(b.UsesEnhancedKeyboard);

        // agy startup enables modifyOtherKeys=2 and pushes Kitty keyboard flags=5.
        b.Feed("\x1b[>4;2m\x1b[>5u");
        Assert.True(b.UsesEnhancedKeyboard);
        var modes = b.InputModes();
        Assert.Contains("\x1b[>4;2m", modes);
        Assert.Contains("\x1b[>5u", modes);

        var copy = new VtScreenBuffer(40, 5);
        copy.Feed(modes);
        Assert.True(copy.UsesEnhancedKeyboard);

        // Popping Kitty alone still leaves modifyOtherKeys active until it is reset too.
        b.Feed("\x1b[<1u");
        Assert.True(b.UsesEnhancedKeyboard);

        b.Feed("\x1b[>4m");
        Assert.False(b.UsesEnhancedKeyboard);
        Assert.DoesNotContain(">4;", b.InputModes());
        Assert.DoesNotContain(">5u", b.InputModes());
    }

    [Fact]
    public void BracketedPasteMode_TracksDecset2004_AndRoundTripsInInputModes()
    {
        var b = new VtScreenBuffer(40, 5);
        Assert.False(b.UsesBracketedPaste);

        b.Feed("\x1b[?2004h");
        Assert.True(b.UsesBracketedPaste);
        Assert.Contains("\x1b[?2004h", b.InputModes());

        var copy = new VtScreenBuffer(40, 5);
        copy.Feed(b.InputModes());
        Assert.True(copy.UsesBracketedPaste);

        b.Feed("\x1b[?2004l");
        Assert.False(b.UsesBracketedPaste);
        Assert.DoesNotContain("2004", b.InputModes());
    }

    [Fact]
    public void Reset_ClearsBracketedPasteMode()
    {
        var b = new VtScreenBuffer(20, 5);
        b.Feed("\x1b[?2004h");
        Assert.True(b.UsesBracketedPaste);

        b.Reset();
        Assert.False(b.UsesBracketedPaste);
    }

    [Fact]
    public void KeyboardState_ExposesActiveModes_AndAnswersKittyAndDaQueries()
    {
        var b = new VtScreenBuffer(40, 5);
        var replies = new List<string>();

        // ConPTY enables win32-input-mode; agy probes Kitty keyboard + DA1 (even split across chunks).
        b.Feed("\x1b[?9001h\x1b[?", replies.Add);
        b.Feed("u\x1b[c\x1b[>c", replies.Add);

        Assert.True(b.Win32InputEnabled);
        Assert.Equal(0, b.KittyKeyboardFlags);
        Assert.Equal(0, b.ModifyOtherKeysLevel);
        Assert.False(b.AppCursorKeys);
        Assert.Equal(["\x1b[?0u", "\x1b[?62;22c", "\x1b[>0;10;1c"], replies);

        // After agy pushes Kitty flags=5, modifyOtherKeys=2, and app cursor keys, subsequent CSI ? u reports 5.
        replies.Clear();
        b.Feed("\x1b[>4;2m\x1b[>5u\x1b[?1h\x1b[?u", replies.Add);

        var state = b.KeyboardState;
        Assert.True(state.Win32InputEnabled);
        Assert.Equal(5, state.KittyKeyboardFlags);
        Assert.Equal(2, state.ModifyOtherKeysLevel);
        Assert.True(state.AppCursorKeys);
        Assert.True(state.UsesEnhancedKeyboard);
        Assert.Equal(["\x1b[?5u"], replies);

        // Serialized snapshot restores all modes without emitting any queries.
        var replayReplies = new List<string>();
        var copy = new VtScreenBuffer(40, 5);
        copy.Feed(b.Serialize(), replayReplies.Add);
        Assert.Empty(replayReplies);
        Assert.Equal(state, copy.KeyboardState);
    }
}
