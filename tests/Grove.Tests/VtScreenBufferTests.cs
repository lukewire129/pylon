using System.Text;
using System.Text.RegularExpressions;
using Grove.Core.Core.Terminal;

namespace Grove.Tests;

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
}
