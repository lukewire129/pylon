using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class DaemonSessionResolverTests
{
    private static DaemonSessionInfo S(string key, string cwd, string? agent = null, string? displayName = null) =>
        new(key, cwd, true, "PowerShell 7", 1, DateTimeOffset.UtcNow, agent, DisplayName: displayName);

    private static readonly IReadOnlyList<DaemonSessionInfo> Sessions =
    [
        S("term:aaa111", @"C:\w\AgentIde\feature-a", "Claude"),
        S("term:bbb222", @"C:\w\AgentIde\feature-b", "Codex"),
        S("term:ccc333", @"C:\w\AgentIde\feature-b", null),
        S("ps:ddd444", @"C:\w\Other\feature-a", null),
    ];

    [Fact]
    public void ExactKey_Wins_EvenWhenOtherStagesWouldMatchMore()
    {
        var r = DaemonSessionResolver.Resolve(Sessions, "term:bbb222");
        Assert.Equal("term:bbb222", r.Session?.SessionKey);
    }

    [Fact]
    public void UniqueKeyPrefix_Resolves()
    {
        Assert.Equal("term:aaa111", DaemonSessionResolver.Resolve(Sessions, "term:aaa").Session?.SessionKey);
    }

    [Fact]
    public void FolderName_SharedByTwoTerminals_IsAmbiguousAndListsBoth()
    {
        var r = DaemonSessionResolver.Resolve(Sessions, "feature-b");
        Assert.Null(r.Session);
        Assert.True(r.IsAmbiguous);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void ExactWorkingDirectory_IgnoresSlashStyleAndTrailingSeparator()
    {
        var r = DaemonSessionResolver.Resolve(Sessions, "C:/w/AgentIde/feature-a/");
        Assert.Equal("term:aaa111", r.Session?.SessionKey);
    }

    [Fact]
    public void AgentName_AsLastResort_AndNoMatch()
    {
        Assert.Equal("term:bbb222", DaemonSessionResolver.Resolve(Sessions, "codex").Session?.SessionKey);
        var none = DaemonSessionResolver.Resolve(Sessions, "nothing-like-this");
        Assert.Null(none.Session);
        Assert.False(none.IsAmbiguous);
        Assert.Null(DaemonSessionResolver.Resolve(Sessions, "  ").Session);
    }

    [Fact]
    public void DisplayName_ResolvesPinnedScratchPadByExactOrPartialName_AndStillAcceptsFolderPath()
    {
        var scratchSessions = new[]
        {
            S("term:s1", @"C:\Users\me\.pylon\scratch\20261221100000111", "Claude", displayName: "기획봇"),
            S("term:s2", @"C:\Users\me\.pylon\scratch\20261221100000222", "Claude", displayName: "봇"),
            S("term:s3", @"C:\Users\me\.pylon\scratch\20261221100000333", "Codex", displayName: "개발비서"),
        };

        // Exact display name wins over substring matches ("봇" vs "기획봇").
        Assert.Equal("term:s2", DaemonSessionResolver.Resolve(scratchSessions, "봇").Session?.SessionKey);
        Assert.Equal("term:s1", DaemonSessionResolver.Resolve(scratchSessions, "기획봇").Session?.SessionKey);
        // Unique substring of display name also resolves.
        Assert.Equal("term:s3", DaemonSessionResolver.Resolve(scratchSessions, "개발").Session?.SessionKey);
        // Folder path and timestamp folder name still work.
        Assert.Equal("term:s1", DaemonSessionResolver.Resolve(scratchSessions, @"C:\Users\me\.pylon\scratch\20261221100000111").Session?.SessionKey);
        Assert.Equal("term:s1", DaemonSessionResolver.Resolve(scratchSessions, "20261221100000111").Session?.SessionKey);
    }

    [Fact]
    public void DisplayName_SharedByTwoTerminals_IsAmbiguous()
    {
        var duplicateNameSessions = new[]
        {
            S("term:d1", @"C:\Users\me\.pylon\scratch\20261221100000111", "Claude", displayName: "기획봇"),
            S("term:d2", @"C:\Users\me\.pylon\scratch\20261221100000111", "Codex", displayName: "기획봇"),
        };

        var r = DaemonSessionResolver.Resolve(duplicateNameSessions, "기획봇");
        Assert.Null(r.Session);
        Assert.True(r.IsAmbiguous);
        Assert.Equal(2, r.Candidates.Count);
    }
}
