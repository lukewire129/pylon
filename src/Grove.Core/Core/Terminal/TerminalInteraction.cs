using System.Text;
using System.Text.RegularExpressions;

namespace Grove.Core.Core.Terminal;

public sealed record TerminalChoiceOption(int Number, string Label, int Row, int LastRow);

/// <summary>
/// A numbered choice menu an agent TUI is showing, e.g. Claude Code's permission prompt
/// ("❯ 1. Yes / 2. Yes, and don't ask again / 3. No") or Codex's approval ("› 1. Yes, proceed").
/// Found from the screen text, so it works for any agent that draws its menus this way.
/// </summary>
public sealed record TerminalChoiceMenu(string? Question, IReadOnlyList<TerminalChoiceOption> Options, int SelectedIndex)
{
    private const string ArrowUp = "\x1b[A";
    private const string ArrowDown = "\x1b[B";

    // Option line: optional selection marker, "N." or "N)", label. Box borders are stripped first.
    private static readonly Regex OptionRegex = new(
        @"^\s*(?<sel>[❯›>▶➤]\s*)?(?<n>\d{1,2})[.)]\s+(?<label>\S.*)$",
        RegexOptions.Compiled);

    private static readonly char[] BoxChars = ['│', '┃', '║', '|', '╭', '╮', '╰', '╯'];
    private const int MaxGapLines = 3;

    /// <summary>Keys that move the highlight to <paramref name="index"/> and confirm it.</summary>
    public string KeysToChoose(int index)
    {
        var delta = index - SelectedIndex;
        var sb = new StringBuilder();
        for (var i = 0; i < Math.Abs(delta); i++)
        {
            sb.Append(delta > 0 ? ArrowDown : ArrowUp);
        }

        sb.Append('\r');
        return sb.ToString();
    }

    public int? OptionIndexAtRow(int row)
    {
        for (var i = 0; i < Options.Count; i++)
        {
            if (row >= Options[i].Row && row <= Options[i].LastRow)
            {
                return i;
            }
        }

        return null;
    }

    public static TerminalChoiceMenu? Detect(VtScreenBuffer screen)
    {
        var lines = new string[screen.Rows];
        for (var r = 0; r < screen.Rows; r++)
        {
            lines[r] = screen.GetRowText(r);
        }

        return Detect(lines);
    }

    public static TerminalChoiceMenu? Detect(IReadOnlyList<string> screenLines)
    {
        var lines = screenLines.Select(StripBox).ToArray();

        // The live menu is the one with a selection marker nearest the bottom.
        var selectedRow = -1;
        for (var r = lines.Length - 1; r >= 0; r--)
        {
            var m = OptionRegex.Match(lines[r]);
            if (m.Success && m.Groups["sel"].Success)
            {
                selectedRow = r;
                break;
            }
        }

        if (selectedRow < 0)
        {
            return null;
        }

        var options = new List<TerminalChoiceOption>();
        var selectedNumber = int.Parse(OptionRegex.Match(lines[selectedRow]).Groups["n"].Value);

        // Walk up to option 1, then down collecting options in order.
        var firstRow = selectedRow;
        var expect = selectedNumber - 1;
        var gap = 0;
        for (var r = selectedRow - 1; r >= 0 && expect >= 1 && gap <= MaxGapLines; r--)
        {
            var m = OptionRegex.Match(lines[r]);
            if (m.Success && int.Parse(m.Groups["n"].Value) == expect)
            {
                firstRow = r;
                expect--;
                gap = 0;
            }
            else
            {
                gap++;
            }
        }

        if (expect != 0)
        {
            return null; // numbering doesn't start at 1: not a menu
        }

        var next = 1;
        gap = 0;
        for (var r = firstRow; r < lines.Length && gap <= MaxGapLines; r++)
        {
            var m = OptionRegex.Match(lines[r]);
            if (m.Success && int.Parse(m.Groups["n"].Value) == next)
            {
                options.Add(new TerminalChoiceOption(next, m.Groups["label"].Value.Trim(), r, r));
                next++;
                gap = 0;
            }
            else if (options.Count > 0 && !string.IsNullOrWhiteSpace(lines[r]))
            {
                // Indented description under an option belongs to it (click target, not a new option).
                var last = options[^1];
                options[^1] = last with { LastRow = r };
                gap++;
            }
            else
            {
                gap++;
            }
        }

        // Trailing description rows past the last option were only counted while looking for more options.
        if (options.Count > 0)
        {
            var last = options[^1];
            var trimmedLast = last.LastRow;
            while (trimmedLast > last.Row && LooksLikeFooter(lines[trimmedLast]))
            {
                trimmedLast--;
            }

            options[^1] = last with { LastRow = trimmedLast };
        }

        if (options.Count < 2)
        {
            return null;
        }

        return new TerminalChoiceMenu(FindQuestion(lines, firstRow), options, selectedNumber - 1);
    }

    private static bool LooksLikeFooter(string line) =>
        string.IsNullOrWhiteSpace(line) || !line.StartsWith("   ", StringComparison.Ordinal);

    private static string? FindQuestion(string[] lines, int firstOptionRow)
    {
        for (var r = firstOptionRow - 1; r >= 0 && r >= firstOptionRow - 4; r--)
        {
            var text = lines[r].Trim().Trim('─', '━', '═', ' ');
            if (text.Length > 0)
            {
                return text;
            }
        }

        return null;
    }

    private static string StripBox(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length > 0 && Array.IndexOf(BoxChars, trimmed[0]) >= 0)
        {
            line = line[(line.IndexOf(trimmed[0]) + 1)..];
        }

        var end = line.TrimEnd();
        if (end.Length > 0 && Array.IndexOf(BoxChars, end[^1]) >= 0)
        {
            line = end[..^1];
        }

        return line.TrimEnd();
    }
}

/// <summary>
/// Turns a plain mouse click on an agent screen into keys, for TUIs that don't read the mouse themselves:
/// clicking a menu option chooses it, clicking inside the prompt line moves the caret there.
/// </summary>
public static class TerminalClick
{
    private const string ArrowLeft = "\x1b[D";
    private const string ArrowRight = "\x1b[C";

    /// <returns>Keys to send, or null when the click means nothing to the app.</returns>
    public static string? KeysFor(VtScreenBuffer screen, int row, int col)
    {
        if (TerminalChoiceMenu.Detect(screen) is { } menu && menu.OptionIndexAtRow(row) is { } index)
        {
            return menu.KeysToChoose(index);
        }

        return FindCaretCol(screen, row) is { } caretCol ? CaretMoveKeys(screen, row, caretCol, col) : null;
    }

    /// <summary>
    /// The caret on <paramref name="row"/>: the real cursor when shown, otherwise the single reverse-video
    /// cell Claude Code draws in place of a hidden cursor.
    /// </summary>
    private static int? FindCaretCol(VtScreenBuffer screen, int row)
    {
        if (screen.CursorVisible)
        {
            return screen.CursorRow == row ? screen.CursorCol : null;
        }

        int? found = null;
        for (var c = 0; c < screen.Cols; c++)
        {
            if (!screen.IsInverseCell(row, c) || screen.IsWideContinuation(row, c))
            {
                continue;
            }

            if (found is not null)
            {
                return null; // a highlighted run, not a caret
            }

            found = c;
        }

        return found;
    }

    private static string? CaretMoveKeys(VtScreenBuffer screen, int row, int caretCol, int targetCol)
    {
        // Past the end of the text means "end of text" (caret may sit one past the last character).
        var lastText = -1;
        for (var c = screen.Cols - 1; c >= 0; c--)
        {
            if (!screen.IsBlankOrContinuation(row, c))
            {
                lastText = c;
                break;
            }
        }

        var target = Math.Min(targetCol, Math.Max(caretCol, lastText + 1));
        if (screen.IsWideContinuation(row, target))
        {
            target--;
        }

        if (target == caretCol)
        {
            return null;
        }

        // One arrow per character, so a wide (Korean) character counts once.
        var from = Math.Min(caretCol, target);
        var to = Math.Max(caretCol, target);
        var count = 0;
        for (var c = from; c < to; c++)
        {
            if (!screen.IsWideContinuation(row, c))
            {
                count++;
            }
        }

        return string.Concat(Enumerable.Repeat(target > caretCol ? ArrowRight : ArrowLeft, count));
    }
}
