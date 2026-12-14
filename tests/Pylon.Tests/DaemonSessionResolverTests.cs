using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class DaemonSessionResolverTests
{
    private static DaemonSessionInfo S(string key, string cwd, string? agent = null) =>
        new(key, cwd, true, "PowerShell 7", 1, DateTimeOffset.UtcNow, agent);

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
}
