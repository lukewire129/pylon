using Grove.Core.Core.Terminal;

namespace Grove.Tests;

public class TerminalInteractionTests
{
    private static readonly string[] ClaudePermissionScreen =
    [
        "────────────────────────────────────────",
        " Bash command",
        "",
        "   git status --short",
        "   Show working tree status",
        "",
        " Do you want to proceed?",
        " ❯ 1. Yes",
        "   2. Yes, and don't ask again for git status commands in C:\\repo",
        "   3. No, and tell Claude what to do differently (esc)",
        ""
    ];

    [Fact]
    public void Detects_claude_permission_menu_with_question_and_selection()
    {
        var menu = TerminalChoiceMenu.Detect(ClaudePermissionScreen);

        Assert.NotNull(menu);
        Assert.Equal("Do you want to proceed?", menu.Question);
        Assert.Equal(["Yes", "Yes, and don't ask again for git status commands in C:\\repo", "No, and tell Claude what to do differently (esc)"],
            menu.Options.Select(o => o.Label));
        Assert.Equal(0, menu.SelectedIndex);
        Assert.Equal(9, menu.Options[2].Row);
    }

    [Fact]
    public void Choosing_moves_the_highlight_with_arrows_then_enter()
    {
        var menu = TerminalChoiceMenu.Detect(ClaudePermissionScreen)!;

        Assert.Equal("\r", menu.KeysToChoose(0));
        Assert.Equal("\x1b[B\x1b[B\r", menu.KeysToChoose(2));
    }

    [Fact]
    public void Detects_codex_approval_with_marker_on_a_later_option_and_descriptions()
    {
        string[] screen =
        [
            "  Would you like to run the following command?",
            "",
            "  $ dotnet build",
            "",
            "  1. Yes, proceed (y)",
            "› 2. Yes, and don't ask again for this command (p)",
            "  3. No, and tell Codex what to do differently (esc)",
            "",
            "  Press enter to confirm or esc to cancel"
        ];

        var menu = TerminalChoiceMenu.Detect(screen)!;

        Assert.Equal(3, menu.Options.Count);
        Assert.Equal(1, menu.SelectedIndex);
        Assert.Equal("\x1b[A\r", menu.KeysToChoose(0));
        Assert.Equal(6, menu.Options[2].LastRow); // footer is not part of option 3
    }

    [Fact]
    public void Description_lines_belong_to_their_option_for_clicks()
    {
        string[] screen =
        [
            " 어떤 방식으로 할까요?",
            " ❯ 1. WebView",
            "      HTML로 그린다",
            "   2. WPF",
            "      XAML로 그린다",
            ""
        ];

        var menu = TerminalChoiceMenu.Detect(screen)!;

        Assert.Equal(0, menu.OptionIndexAtRow(2));
        Assert.Equal(1, menu.OptionIndexAtRow(4));
        Assert.Null(menu.OptionIndexAtRow(0));
    }

    [Fact]
    public void Plain_numbered_text_without_a_selection_marker_is_not_a_menu()
    {
        string[] screen = ["변경 내용:", "1. 파서 추가", "2. 테스트 추가", ""];

        Assert.Null(TerminalChoiceMenu.Detect(screen));
    }

    [Fact]
    public void Click_on_menu_option_returns_choose_keys()
    {
        var screen = new VtScreenBuffer(80, 12);
        screen.Feed(string.Join("\r\n", ClaudePermissionScreen));

        Assert.Equal("\x1b[B\r", TerminalClick.KeysFor(screen, 8, 10));
    }

    [Fact]
    public void Click_on_prompt_line_moves_reverse_video_caret_counting_wide_chars_once()
    {
        var screen = new VtScreenBuffer(40, 5);
        // Hidden cursor; caret drawn as a reverse-video cell after "> 한글ab" (">", " ", 한=2 cells, 글=2 cells, a, b).
        screen.Feed("\x1b[?25l> 한글ab\x1b[7m \x1b[0m");

        // Click on "한" (col 2): caret at col 8 must move left over b, a, 글, 한 = 4 characters.
        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[D", 4)), TerminalClick.KeysFor(screen, 0, 2));
        // Click on the right half of "글" (col 5) is the same character as col 4.
        Assert.Equal(string.Concat(Enumerable.Repeat("\x1b[D", 3)), TerminalClick.KeysFor(screen, 0, 5));
        // Far right of the line clamps to the end of the text: no movement.
        Assert.Null(TerminalClick.KeysFor(screen, 0, 30));
        // Another row: nothing.
        Assert.Null(TerminalClick.KeysFor(screen, 2, 3));
    }
}
