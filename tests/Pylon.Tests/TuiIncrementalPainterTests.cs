using Pylon.Cli;

namespace Pylon.Tests;

public sealed class TuiIncrementalPainterTests
{
    private static TuiScreenFrame Frame(
        int width,
        int height,
        string ansi,
        int cursorRow = 1,
        int cursorCol = 1,
        bool cursorVisible = true) =>
        TuiScreenFrame.FromAnsi(width, height, ansi, cursorRow, cursorCol, cursorVisible);

    private static string RowText(TuiScreenFrame frame, int row)
    {
        var chars = new char[frame.Width];
        var n = 0;
        for (var c = 0; c < frame.Width; c++)
        {
            var cell = frame[row, c];
            if (cell.IsContinuation) continue;
            var glyph = string.IsNullOrEmpty(cell.Glyph) ? " " : cell.Glyph;
            foreach (var ch in glyph)
            {
                if (n < chars.Length) chars[n++] = ch;
            }
        }
        return new string(chars, 0, n).TrimEnd();
    }

    private static TuiScreenFrame Replay(TuiScreenFrame previous, string ansi)
    {
        var screen = TuiHostScreen.FromFrame(previous);
        screen.ApplyAnsi(ansi);
        return screen.Snapshot();
    }

    [Fact]
    public void IdenticalFrame_WritesNothing_SoImeCursorIsUntouched()
    {
        var painter = new TuiIncrementalPainter();
        var frame = Frame(12, 3, "\x1b[1;1Hhello\x1b[2;1Hworld", cursorRow: 2, cursorCol: 6);

        var first = painter.Paint(frame, "layout");
        Assert.NotNull(first);
        Assert.Contains("\x1b[?25l", first);

        var second = painter.Paint(frame.Clone(), "layout");
        Assert.Null(second);
    }

    [Fact]
    public void SingleLineChange_RewritesOnlyThatRow()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(16, 4,
            "\x1b[1;1Halpha-row\x1b[2;1Hbravo-row\x1b[3;1Hcharlie-old\x1b[4;1Hdelta-row",
            cursorRow: 2, cursorCol: 3);
        painter.Paint(before, "layout");

        var after = Frame(16, 4,
            "\x1b[1;1Halpha-row\x1b[2;1Hbravo-row\x1b[3;1HCHARLIE-NEW\x1b[4;1Hdelta-row",
            cursorRow: 2, cursorCol: 3);
        var paint = painter.Paint(after, "layout");

        Assert.NotNull(paint);
        Assert.DoesNotContain("\x1b[2J", paint);
        // Unchanged '-' splits the dirty span, so the new text is emitted in pieces.
        Assert.Contains("CHARLIE", paint);
        Assert.Contains("NEW", paint);
        Assert.DoesNotContain("alpha-row", paint);
        Assert.DoesNotContain("bravo-row", paint);
        Assert.DoesNotContain("delta-row", paint);
        Assert.Contains("\x1b[3;", paint);

        var replayed = Replay(before, paint);
        Assert.True(after.ContentEquals(replayed));
        Assert.Equal("CHARLIE-NEW", RowText(replayed, 2));
    }

    [Fact]
    public void WideKoreanGlyph_BoundaryChange_RewritesWholeGlyph()
    {
        var painter = new TuiIncrementalPainter();
        // Columns: A(0) 한(1-2) B(3)
        var before = Frame(8, 2, "\x1b[1;1HA한Bxxxx\x1b[2;1Hzzzzzzz", cursorRow: 1, cursorCol: 5);
        painter.Paint(before, "layout");

        Assert.True(before[0, 1].IsWideLead);
        Assert.True(before[0, 2].IsContinuation);
        Assert.Equal("한", before[0, 1].Glyph);

        // Change the cell immediately after the wide glyph. The dirty span must not start
        // on the continuation cell, and the replayed row must still contain 한.
        var afterNeighbor = Frame(8, 2, "\x1b[1;1HA한Cxxxx\x1b[2;1Hzzzzzzz", cursorRow: 1, cursorCol: 5);
        var neighborPaint = painter.Paint(afterNeighbor, "layout");
        Assert.NotNull(neighborPaint);
        var neighborReplay = Replay(before, neighborPaint);
        Assert.True(afterNeighbor.ContentEquals(neighborReplay));
        Assert.Equal("한", neighborReplay[0, 1].Glyph);
        Assert.True(neighborReplay[0, 2].IsContinuation);
        Assert.Equal("C", neighborReplay[0, 3].Glyph);

        // Replace the wide glyph with two narrow cells. Both columns of 한 must be cleared.
        var afterNarrow = Frame(8, 2, "\x1b[1;1HAxxCxxxx\x1b[2;1Hzzzzzzz", cursorRow: 1, cursorCol: 5);
        var narrowPaint = painter.Paint(afterNarrow, "layout");
        Assert.NotNull(narrowPaint);
        var narrowReplay = Replay(afterNeighbor, narrowPaint);
        Assert.True(afterNarrow.ContentEquals(narrowReplay));
        Assert.False(narrowReplay[0, 1].IsWideLead);
        Assert.False(narrowReplay[0, 2].IsContinuation);
        Assert.Equal("x", narrowReplay[0, 1].Glyph);
        Assert.Equal("x", narrowReplay[0, 2].Glyph);
    }

    [Fact]
    public void Resize_ClearsCache_AndForcesFullRepaint()
    {
        var painter = new TuiIncrementalPainter();
        var small = Frame(10, 3, "\x1b[1;1Hsmall-row", cursorRow: 1, cursorCol: 2);
        painter.Paint(small, "10x3");

        var wide = Frame(14, 4, "\x1b[1;1Hresized-row\x1b[4;1Hbottom", cursorRow: 1, cursorCol: 2);
        var paint = painter.Paint(wide, "14x4");

        Assert.NotNull(paint);
        Assert.Contains("\x1b[2J", paint);
        Assert.Contains("resized-row", paint);
        Assert.Contains("bottom", paint);
        Assert.Contains("\x1b[4;1H", paint);
    }

    [Fact]
    public void Invalidate_ForcesFullRepaint_EvenWhenCellsMatch()
    {
        var painter = new TuiIncrementalPainter();
        var frame = Frame(10, 2, "\x1b[1;1Hsame-text", cursorRow: 1, cursorCol: 4);
        painter.Paint(frame, "layout");
        Assert.Null(painter.Paint(frame.Clone(), "layout"));

        painter.Invalidate();
        var paint = painter.Paint(frame.Clone(), "layout");
        Assert.NotNull(paint);
        Assert.Contains("\x1b[2J", paint);
        Assert.Contains("same-text", paint);
    }

    [Fact]
    public void LayoutKeyChange_ForcesFullRepaint_ForSidebarToggle()
    {
        var painter = new TuiIncrementalPainter();
        var withSidebar = Frame(12, 3, "\x1b[1;1Hsidebar|pane", cursorRow: 2, cursorCol: 9);
        painter.Paint(withSidebar, "sidebar:on");

        var hidden = Frame(12, 3, "\x1b[1;1Hfull-width!!", cursorRow: 2, cursorCol: 4);
        var paint = painter.Paint(hidden, "sidebar:off");

        Assert.NotNull(paint);
        Assert.Contains("\x1b[2J", paint);
        Assert.Contains("full-width!!", paint);
    }

    [Fact]
    public void CursorOnlyMove_DoesNotHideCursor_AndRestoresNewPosition()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(10, 2, "\x1b[1;1Hcursor-row", cursorRow: 1, cursorCol: 2);
        painter.Paint(before, "layout");

        var after = Frame(10, 2, "\x1b[1;1Hcursor-row", cursorRow: 1, cursorCol: 5);
        var paint = painter.Paint(after, "layout");

        Assert.NotNull(paint);
        Assert.DoesNotContain("\x1b[?25l", paint);
        Assert.DoesNotContain("\x1b[2J", paint);
        Assert.Contains("\x1b[1;5H", paint);
        Assert.Contains("\x1b[?25h", paint);
        Assert.DoesNotContain("cursor-row", paint);
    }

    [Fact]
    public void ContentChange_RestoresCursorAfterDiffPaint()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(12, 3, "\x1b[1;1Hstatus\x1b[2;1Hprompt> ", cursorRow: 2, cursorCol: 9);
        painter.Paint(before, "layout");

        var after = Frame(12, 3, "\x1b[1;1HSTATUS\x1b[2;1Hprompt> ", cursorRow: 2, cursorCol: 9);
        var paint = painter.Paint(after, "layout");

        Assert.NotNull(paint);
        Assert.Contains("\x1b[?25l", paint);
        Assert.EndsWith("\x1b[2;9H\x1b[?25h", paint);

        var replayed = Replay(before, paint);
        Assert.True(after.ContentEquals(replayed));
        Assert.True(replayed.CursorVisible);
        Assert.Equal(2, replayed.CursorRow);
        Assert.Equal(9, replayed.CursorCol);
    }

    [Fact]
    public void ShrinkingContent_ClearsStaleCells()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(12, 2, "\x1b[1;1Hhello world\x1b[2;1Hkeep", cursorRow: 1, cursorCol: 1);
        painter.Paint(before, "layout");

        var after = Frame(12, 2, "\x1b[1;1Hhello\x1b[2;1Hkeep", cursorRow: 1, cursorCol: 1);
        var paint = painter.Paint(after, "layout");

        Assert.NotNull(paint);
        var replayed = Replay(before, paint);
        Assert.True(after.ContentEquals(replayed));
        Assert.Equal("hello", RowText(replayed, 0));
        Assert.Equal(' ', replayed[0, 5].Glyph[0]);
        Assert.Equal(' ', replayed[0, 10].Glyph[0]);
    }

    [Fact]
    public void OverlayOpenAndClose_RoundTripsWithoutLeftoverCells()
    {
        var painter = new TuiIncrementalPainter();
        var baseFrame = Frame(14, 5,
            "\x1b[1;1Hline-one......\x1b[2;1Hline-two......\x1b[3;1Hline-three....\x1b[4;1Hline-four.....\x1b[5;1Hline-five.....",
            cursorRow: 3, cursorCol: 2, cursorVisible: true);
        painter.Paint(baseFrame, "overlay:off");

        var overlay = Frame(14, 5,
            "\x1b[1;1Hline-one......\x1b[2;1Hli╭────╮......\x1b[3;1Hli│메뉴│....\x1b[4;1Hli╰────╯.....\x1b[5;1Hline-five.....",
            cursorRow: 0, cursorCol: 0, cursorVisible: false);
        var openPaint = painter.Paint(overlay, "overlay:on");
        Assert.NotNull(openPaint);
        Assert.Contains("\x1b[2J", openPaint); // layout key changed → full repaint
        var opened = Replay(baseFrame, openPaint);
        Assert.True(overlay.ContentEquals(opened));
        Assert.False(opened.CursorVisible);

        var closed = Frame(14, 5,
            "\x1b[1;1Hline-one......\x1b[2;1Hline-two......\x1b[3;1Hline-three....\x1b[4;1Hline-four.....\x1b[5;1Hline-five.....",
            cursorRow: 3, cursorCol: 2, cursorVisible: true);
        var closePaint = painter.Paint(closed, "overlay:off");
        Assert.NotNull(closePaint);
        var restored = Replay(overlay, closePaint);
        Assert.True(closed.ContentEquals(restored));
        Assert.Equal("line-two......", RowText(restored, 1));
        Assert.True(restored.CursorVisible);
    }

    [Fact]
    public void AnsiStyleReset_IsPreservedAcrossIncrementalPaint()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(10, 2,
            "\x1b[1;1H\x1b[48;2;16;16;19m\x1b[38;2;242;242;245mAB\x1b[0mCD\x1b[2;1Hplain",
            cursorRow: 1, cursorCol: 1);
        painter.Paint(before, "layout");

        Assert.Contains("48;2;16;16;19", before[0, 0].Sgr);
        Assert.Contains("38;2;242;242;245", before[0, 0].Sgr);
        Assert.Equal(string.Empty, before[0, 2].Sgr);

        var after = Frame(10, 2,
            "\x1b[1;1H\x1b[48;2;16;16;19m\x1b[38;2;242;242;245mAX\x1b[0mCD\x1b[2;1Hplain",
            cursorRow: 1, cursorCol: 1);
        var paint = painter.Paint(after, "layout");
        Assert.NotNull(paint);
        Assert.Contains("\x1b[0m", paint);

        var replayed = Replay(before, paint);
        Assert.True(after.ContentEquals(replayed));
        Assert.Equal("X", replayed[0, 1].Glyph);
        Assert.Equal(string.Empty, replayed[0, 2].Sgr);
    }

    [Fact]
    public void HiddenCursor_AfterContentPaint_LeavesCursorHidden()
    {
        var painter = new TuiIncrementalPainter();
        var before = Frame(8, 2, "\x1b[1;1Hmenu-off", cursorRow: 1, cursorCol: 2, cursorVisible: true);
        painter.Paint(before, "layout");

        var after = Frame(8, 2, "\x1b[1;1Hmenu-on.", cursorRow: 0, cursorCol: 0, cursorVisible: false);
        var paint = painter.Paint(after, "layout");

        Assert.NotNull(paint);
        Assert.EndsWith("\x1b[?25l", paint);
        Assert.DoesNotContain("\x1b[?25h", paint);
    }
}
