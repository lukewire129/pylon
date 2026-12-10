using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Tests;

public sealed class GitHistoryParserTests
{
    private const char F = GitHistoryParser.FieldSeparator;
    private const char R = GitHistoryParser.RecordSeparator;

    [Fact]
    public void ParseLog_ReadsFieldsAndRefs()
    {
        var output =
            $"aaa111{F}aaa1{F}커밋, 제목 | 기호{F}lukewire{F}2026-12-10T15:30:00+09:00{F}HEAD -> main, tag: v1.0, origin/main{R}\n" +
            $"bbb222{F}bbb2{F}first{F}someone{F}2026-12-01T09:00:00+09:00{F}{R}\n";

        var commits = GitHistoryParser.ParseLog(output);

        Assert.Equal(2, commits.Count);
        Assert.Equal("aaa111", commits[0].Hash);
        Assert.Equal("aaa1", commits[0].ShortHash);
        Assert.Equal("커밋, 제목 | 기호", commits[0].Subject);
        Assert.Equal(["HEAD", "main", "v1.0", "origin/main"], commits[0].Refs);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 15, 30, 0, TimeSpan.FromHours(9)), commits[0].Date);
        Assert.Empty(commits[1].Refs);
    }

    [Fact]
    public void ParseLog_EmptyOutput_NoCommits()
    {
        Assert.Empty(GitHistoryParser.ParseLog(""));
        Assert.Empty(GitHistoryParser.ParseLog("\n"));
    }

    [Fact]
    public void ParseNameStatus_ReadsChangesAndRenames()
    {
        var files = GitHistoryParser.ParseNameStatus("M\tsrc/a.cs\r\nA\tdocs/new.md\nD\told.txt\nR087\tsrc/b.cs\tsrc/c.cs\n");

        Assert.Equal(4, files.Count);
        Assert.Equal(new GitCommitFile("M", "src/a.cs", null), files[0]);
        Assert.Equal(new GitCommitFile("A", "docs/new.md", null), files[1]);
        Assert.Equal(new GitCommitFile("D", "old.txt", null), files[2]);
        Assert.Equal(new GitCommitFile("R", "src/c.cs", "src/b.cs"), files[3]);
    }

    [Theory]
    [InlineData(0.5, "방금")]
    [InlineData(5, "5분 전")]
    [InlineData(150, "2시간 전")]
    [InlineData(60 * 24 * 3, "3일 전")]
    [InlineData(60 * 24 * 65, "2개월 전")]
    [InlineData(60 * 24 * 800, "2년 전")]
    public void FormatAge_IsShortKorean(double minutes, string expected)
    {
        Assert.Equal(expected, CommitHistoryItem.FormatAge(TimeSpan.FromMinutes(minutes)));
    }
}

public sealed class GitHistoryServiceTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "grove-history-" + Guid.NewGuid().ToString("N")[..8]);

    public GitHistoryServiceTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "tester");
        Git("config", "user.email", "tester@example.invalid");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), Lines("one"));
        Git("add", ".");
        Git("commit", "-q", "-m", "첫 커밋");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), Lines("two"));
        Git("mv", "a.txt", "b.txt");
        File.WriteAllText(Path.Combine(_repo, "c.txt"), "new\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "두 번째");
    }

    [Fact]
    public async Task History_Files_AndDiff_ComeFromTheRepo()
    {
        var git = new GitService();

        var history = await git.GetCommitHistoryAsync(_repo);
        Assert.Equal(["두 번째", "첫 커밋"], history.Select(c => c.Subject));
        Assert.Contains("main", history[0].Refs);

        var files = await git.GetCommitFilesAsync(_repo, history[0].Hash);
        Assert.Contains(new GitCommitFile("A", "c.txt", null), files);
        var renamed = Assert.Single(files, f => f.Path == "b.txt");
        Assert.Equal(new GitCommitFile("R", "b.txt", "a.txt"), renamed);

        var diff = await git.GetCommitFileDiffAsync(_repo, history[0].Hash, renamed);
        Assert.Equal(Lines("one"), diff.OldContent.Replace("\r\n", "\n"));
        Assert.Equal(Lines("two"), diff.NewContent.Replace("\r\n", "\n"));

        // The root commit lists its files too, with nothing before them.
        var rootFiles = await git.GetCommitFilesAsync(_repo, history[1].Hash);
        var added = Assert.Single(rootFiles);
        var rootDiff = await git.GetCommitFileDiffAsync(_repo, history[1].Hash, added);
        Assert.Equal(string.Empty, rootDiff.OldContent);
    }

    [Fact]
    public async Task History_card_lists_commits_selects_the_newest_and_opens_a_files_diff()
    {
        (GitFileChange Change, DiffDocument Diff)? opened = null;
        var card = new GitHistoryTabViewModel(_repo, "repo", new GitService(), new DiffService(), (c, d) => opened = (c, d));

        await card.RefreshAsync();
        Assert.Equal(2, card.Commits.Count);
        Assert.Same(card.Commits[0], card.SelectedCommit);
        await WaitUntil(() => card.SelectedFiles.Count == 2);

        card.SelectedCommit = card.Commits[1];
        await WaitUntil(() => card.SelectedFiles.Count == 1);
        await card.OpenFileCommand.ExecuteAsync(card.SelectedFiles[0]);
        Assert.NotNull(opened);
        Assert.Equal("a.txt", opened.Value.Change.RelativePath);
        Assert.StartsWith(card.Commits[1].Commit.ShortHash, opened.Value.Diff.StatusLabel);
    }

    [Fact]
    public async Task Diffs_from_a_history_card_open_beside_it_in_the_same_card()
    {
        var opened = 0;
        var card = new GitHistoryTabViewModel(_repo, "repo", new GitService(), new DiffService(), (_, _) => opened++);
        var host = new DocumentWorkspaceTabViewModel("history-card:x", "repo", null, card);
        Assert.Same(host, card.HostPane);

        await card.RefreshAsync();
        await WaitUntil(() => card.SelectedFiles.Count == 2);
        await card.OpenFileCommand.ExecuteAsync(card.SelectedFiles[0]);
        var pane = Assert.IsType<DocumentWorkspaceTabViewModel>(host.SplitPaneDocument);
        var first = Assert.IsType<GitDiffTabViewModel>(pane.Document);

        // Another file reuses that pane instead of stacking more splits or opening a card elsewhere.
        await card.OpenFileCommand.ExecuteAsync(card.SelectedFiles[1]);
        Assert.Same(pane, host.SplitPaneDocument);
        Assert.Null(pane.SplitPaneDocument);
        Assert.NotSame(first, pane.Document);
        Assert.Equal(0, opened);
        Assert.Same(card, host.Document);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    // Mostly-unchanged content so git sees a.txt → b.txt as a rename, not a delete plus an add.
    private static string Lines(string last) => string.Concat(Enumerable.Range(1, 10).Select(i => $"line {i}\n")) + last + "\n";

    private void Git(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_repo, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
