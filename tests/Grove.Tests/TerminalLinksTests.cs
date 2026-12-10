using Grove.Core.Core.Terminal;
using Xunit;

namespace Grove.Tests;

public sealed class TerminalLinksTests
{
    private static string? At(string text, string needle, int offset = 0) =>
        TerminalLinks.FindAt(text, text.IndexOf(needle, StringComparison.Ordinal) + offset);

    [Fact]
    public void Url_IsFound_AndTrailingPunctuationTrimmed()
    {
        Assert.Equal("https://example.com/a?b=1", At("see https://example.com/a?b=1).", "example", 2));
        Assert.Equal("http://x.io/p", At("open \"http://x.io/p\", now", "x.io"));
    }

    [Fact]
    public void WindowsPath_IsFound()
    {
        Assert.Equal(@"C:\x\y.cs", At(@"edit C:\x\y.cs now", "y.cs"));
        Assert.Equal(@"C:\x\y.cs:12:3", At(@"at C:\x\y.cs:12:3.", "x"));
    }

    [Fact]
    public void RelativePaths_AreFound()
    {
        Assert.Equal("src/a/b.cs:12", At("error in src/a/b.cs:12: bad", "a/b"));
        Assert.Equal("./x.md", At("read ./x.md,", "x.md"));
        Assert.Equal(@"src\a\b.cs", At(@"in src\a\b.cs ok", "b.cs"));
    }

    [Fact]
    public void ProseAndSpaces_AreNotLinks()
    {
        Assert.Null(At("use and/or here", "and/or"));
        Assert.Null(At("see https://x.io/p now", "see"));
        Assert.Null(TerminalLinks.FindAt("abc", 10));
    }

    [Fact]
    public void UrlPath_IsNotAlsoReportedAsFilePath()
    {
        Assert.Equal("https://x.io/a/b.html", At("https://x.io/a/b.html", "b.html"));
    }

    [Fact]
    public void ScreenOverload_MapsWideCharCellsToTextIndex()
    {
        var screen = new VtScreenBuffer(40, 3);
        screen.Feed("한글 src/a.cs");
        // cells: 한(0,1) 글(2,3) space(4) s(5)...
        Assert.Null(TerminalLinks.FindAt(screen, 0, 3));
        Assert.Equal("src/a.cs", TerminalLinks.FindAt(screen, 0, 5));
        Assert.Equal("src/a.cs", TerminalLinks.FindAt(screen, 0, 12));
        Assert.Null(TerminalLinks.FindAt(screen, 0, 13));
    }

    [Fact]
    public void ToOpenTarget_StripsLineSuffix_AndResolvesAgainstWorkingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "grove-links-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "a.cs");
            File.WriteAllText(file, "x");
            Assert.Equal(file, TerminalLinks.ToOpenTarget("a.cs:12:3", dir));
            Assert.Equal(file, TerminalLinks.ToOpenTarget("./a.cs", dir));
            Assert.Equal(file, TerminalLinks.ToOpenTarget(file + ":5", null));
            Assert.Null(TerminalLinks.ToOpenTarget("a.cs", null));
            Assert.Null(TerminalLinks.ToOpenTarget("missing.cs", dir));
            Assert.Equal("https://x.io", TerminalLinks.ToOpenTarget("https://x.io", null));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
