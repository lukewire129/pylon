using System.Text.Encodings.Web;
using System.Text.Json;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.AgentStart;

namespace Pylon.Tests;

public sealed class PluginItemsFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-items-json-" + Guid.NewGuid().ToString("N"));

    public PluginItemsFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Fact]
    public void MissingMalformedAndSmallFiles_DoNotLookLikeAnOversizeCard()
    {
        var missing = Path.Combine(_root, "missing.json");
        Assert.Equal(PluginItemsCardStatus.Missing, PluginItemsFile.LoadForCard(missing).Status);
        Assert.Null(PluginItems.TryFind("watch", missing, "a/b#1"));

        var junk = Path.Combine(_root, "junk.json");
        File.WriteAllText(junk, "{");
        Assert.Equal(PluginItemsCardStatus.Unreadable, PluginItemsFile.LoadForCard(junk).Status);
        Assert.Null(PluginItemsFile.TryReadBadgeCount(new FileInfo(junk)));

        var array = Path.Combine(_root, "array.json");
        File.WriteAllText(array, "[1]");
        Assert.Equal(PluginItemsCardStatus.Unreadable, PluginItemsFile.LoadForCard(array).Status);
        Assert.Null(PluginItemsFile.TryReadBadgeCount(new FileInfo(array)));

        var noBadge = Path.Combine(_root, "no-badge.json");
        File.WriteAllText(noBadge, """{"items":[]}""");
        var noBadgeLoad = PluginItemsFile.LoadForCard(noBadge);
        Assert.Equal(PluginItemsCardStatus.Ready, noBadgeLoad.Status);
        Assert.Equal(0, PluginItemsFile.TryReadBadgeCount(new FileInfo(noBadge)));

        var negative = Path.Combine(_root, "negative.json");
        File.WriteAllText(negative, """{"badgeCount":-4}""");
        Assert.Equal(0, PluginItemsFile.TryReadBadgeCount(new FileInfo(negative)));
    }

    [Fact]
    public void SmallFile_StillLoadsTheCardAndFindsTheItem()
    {
        var path = Path.Combine(_root, "small.json");
        File.WriteAllText(path, SampleItemJson(badgeCount: 6));

        var load = PluginItemsFile.LoadForCard(path);
        Assert.Equal(PluginItemsCardStatus.Ready, load.Status);
        Assert.Contains("\"badgeCount\":6", load.Json);
        Assert.Equal(6, PluginItemsFile.TryReadBadgeCount(new FileInfo(path)));

        var item = PluginItems.TryFind("watch", path, "a/b#1");
        Assert.NotNull(item);
        Assert.Equal(AgentStartKind.PullRequest, item!.Kind);
        Assert.Equal("본문", item.Body);
        Assert.Equal("github.com", item.HostName);
        Assert.Contains("bug", item.Labels);
        Assert.True(item.Draft);
        Assert.Null(PluginItems.TryFind("watch", path, "missing"));
        Assert.Null(PluginItems.TryFind("watch", path, "  "));
    }

    [Fact]
    public void FileAtTheCardLimit_IsRendered_AndOneByteOver_IsAnErrorWithoutLosingTheBadgeOrTheItem()
    {
        var atLimit = Path.Combine(_root, "at-limit.json");
        var over = Path.Combine(_root, "one-over.json");
        WritePadded(atLimit, SampleItemJson(badgeCount: 6), PluginItemsLimits.MaxFileBytes);
        WritePadded(over, SampleItemJson(badgeCount: 0), PluginItemsLimits.MaxFileBytes + 1);

        var ready = PluginItemsFile.LoadForCard(atLimit);
        Assert.Equal(PluginItemsCardStatus.Ready, ready.Status);
        Assert.Equal(6, PluginItemsFile.TryReadBadgeCount(new FileInfo(atLimit)));
        Assert.Equal("a/b#1", PluginItems.TryFind("watch", atLimit, "a/b#1")!.Id);

        var tooBig = PluginItemsFile.LoadForCard(over);
        Assert.Equal(PluginItemsCardStatus.Oversize, tooBig.Status);
        Assert.Equal(PluginItemsLimits.CardOversizeMessage(new FileInfo(over).Length), tooBig.ErrorMessage);
        Assert.Contains("5MB", tooBig.ErrorMessage);
        Assert.Contains("한도", tooBig.ErrorMessage);
        Assert.Null(tooBig.Json);
        // A real zero is still a zero. Only an unreadable file leaves the previous badge alone.
        Assert.Equal(0, PluginItemsFile.TryReadBadgeCount(new FileInfo(over)));
        Assert.Equal("본문", PluginItems.TryFind("watch", over, "a/b#1")!.Body);
    }

    [Fact]
    public void PastTheLookupCeiling_DoesNotReturnABadgeOrAnItem()
    {
        var path = Path.Combine(_root, "huge.json");
        File.WriteAllText(path, SampleItemJson(badgeCount: 4));
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.SetLength(PluginItemsLimits.MaxLookupBytes + 1);
        }

        Assert.Null(PluginItemsFile.TryReadBadgeCount(new FileInfo(path)));
        Assert.Null(PluginItems.TryFind("watch", path, "a/b#1"));
        var load = PluginItemsFile.LoadForCard(path);
        Assert.Equal(PluginItemsCardStatus.Oversize, load.Status);
        Assert.False(string.IsNullOrWhiteSpace(load.ErrorMessage));
    }

    [Fact]
    public void ThreeReposOfKoreanBodies_MatchTheReportedTenMegabyteFailure()
    {
        var path = Path.Combine(_root, "items.json");
        var length = ItemsJsonFixtures.WriteKoreanRepoWatch(path, badgeCount: 7);

        // Same shape the review measured at about 10.58MB: 3 repos, 100 PRs + 100 issues, 6000 Hangul, indented JSON.
        // The plugin test pins the Node writer; this file is what the core has to survive.
        Assert.True(length > PluginItemsLimits.MaxFileBytes, $"file was {length} bytes");
        Assert.InRange(length, 10L * 1024 * 1024, 13L * 1024 * 1024);

        var load = PluginItemsFile.LoadForCard(path);
        Assert.Equal(PluginItemsCardStatus.Oversize, load.Status);
        Assert.Equal(PluginItemsLimits.CardOversizeMessage(length), load.ErrorMessage);
        Assert.Null(load.Json);

        Assert.Equal(7, PluginItemsFile.TryReadBadgeCount(new FileInfo(path)));

        var newest = PluginItems.TryFind("watch", path, "org/repo-3#1100");
        Assert.NotNull(newest);
        Assert.Equal(AgentStartKind.Issue, newest!.Kind);
        Assert.Equal("org/repo-3", newest.Repo);
        Assert.Equal(1100, newest.Number);
        Assert.Equal("github", newest.HostKind);
        Assert.Equal("github.com", newest.HostName);
        Assert.Equal(6000, newest.Body.Length);
        Assert.StartsWith("가", newest.Body);

        var oldest = PluginItems.TryFind("watch", path, "org/repo-1#1");
        Assert.NotNull(oldest);
        Assert.Equal(AgentStartKind.PullRequest, oldest!.Kind);
        Assert.Contains("bug", oldest.Labels);
        Assert.Null(PluginItems.TryFind("watch", path, "org/repo-1#999999"));
    }

    private static string SampleItemJson(int badgeCount) =>
        "{"
        + $"\"badgeCount\":{badgeCount},"
        + "\"host\":\"github\",\"hostName\":\"github.com\",\"items\":[{"
        + "\"id\":\"a/b#1\",\"repo\":\"a/b\",\"kind\":\"pr\",\"number\":1,"
        + "\"title\":\"제목\",\"body\":\"본문\",\"author\":\"kim\",\"labels\":[\"bug\"],"
        + "\"url\":\"https://github.com/a/b/pull/1\","
        + "\"draft\":true,\"fromFork\":false,\"branch\":\"feature\",\"ci\":\"failure\",\"review\":\"changes\""
        + "}]}";

    private static void WritePadded(string path, string json, long targetBytes)
    {
        var bodyBytes = System.Text.Encoding.UTF8.GetByteCount(json);
        if (bodyBytes > targetBytes)
        {
            throw new InvalidOperationException($"sample JSON is {bodyBytes} bytes, larger than {targetBytes}");
        }

        File.WriteAllText(path, json + new string(' ', (int)(targetBytes - bodyBytes)));
        var length = new FileInfo(path).Length;
        if (length != targetBytes)
        {
            throw new InvalidOperationException($"padded file is {length} bytes, expected {targetBytes}");
        }
    }
}

internal static class ItemsJsonFixtures
{
    public static long WriteKoreanRepoWatch(string path, int badgeCount)
    {
        var body = new string('가', 6000);
        var repos = new List<RepoEntry>();
        var items = new List<ItemEntry>();
        for (var repoIndex = 1; repoIndex <= 3; repoIndex++)
        {
            var repo = $"org/repo-{repoIndex}";
            for (var number = 1; number <= 100; number++)
            {
                items.Add(Row(repo, "pr", number, $"풀리퀘스트 {number}", body));
            }

            for (var number = 1; number <= 100; number++)
            {
                items.Add(Row(repo, "issue", 1000 + number, $"이슈 {number}", body));
            }

            repos.Add(new RepoEntry { Repo = repo, Ok = true, Count = 200 });
        }

        var snapshot = new SnapshotFile
        {
            UpdatedAt = "2026-06-01T00:00:00Z",
            Status = "ok",
            BadgeCount = badgeCount,
            Host = "github",
            HostName = "github.com",
            IntervalSec = 300,
            Repos = repos,
            Items = items,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path))
        {
            // Concrete types: a List<object> of anonymous rows would serialize as {}.
            JsonSerializer.Serialize(stream, snapshot, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });
        }

        return new FileInfo(path).Length;
    }

    private static ItemEntry Row(string repo, string kind, int number, string title, string body) => new()
    {
        Id = $"{repo}#{number}",
        Repo = repo,
        Kind = kind,
        Number = number,
        Title = title,
        Body = body,
        Author = kind == "pr" ? "kim" : "lee",
        Labels = [kind == "pr" ? "bug" : "docs"],
        Url = $"https://github.com/{repo}/{(kind == "pr" ? "pull" : "issues")}/{number}",
        CreatedAt = "2026-01-01T00:00:00Z",
        UpdatedAt = "2026-06-01T00:00:00Z",
        Branch = kind == "pr" ? "feature" : "",
    };

    private sealed class SnapshotFile
    {
        public int Schema { get; init; } = 1;
        public string UpdatedAt { get; init; } = "";
        public string Status { get; init; } = "";
        public string Message { get; init; } = "";
        public int BadgeCount { get; init; }
        public string Host { get; init; } = "";
        public string HostName { get; init; } = "";
        public int IntervalSec { get; init; }
        public List<RepoEntry> Repos { get; init; } = [];
        public List<ItemEntry> Items { get; init; } = [];
    }

    private sealed class RepoEntry
    {
        public string Repo { get; init; } = "";
        public bool Ok { get; init; }
        public string? Error { get; init; }
        public bool Stale { get; init; }
        public int Count { get; init; }
    }

    private sealed class ItemEntry
    {
        public string Id { get; init; } = "";
        public string Repo { get; init; } = "";
        public string Kind { get; init; } = "";
        public int Number { get; init; }
        public string Title { get; init; } = "";
        public string Body { get; init; } = "";
        public string Author { get; init; } = "";
        public string[] Labels { get; init; } = [];
        public string Url { get; init; } = "";
        public string CreatedAt { get; init; } = "";
        public string UpdatedAt { get; init; } = "";
        public bool Draft { get; init; }
        public string Branch { get; init; } = "";
        public bool FromFork { get; init; }
        public string Ci { get; init; } = "none";
        public string Review { get; init; } = "none";
        public string? FirstSeenAt { get; init; }
    }
}
