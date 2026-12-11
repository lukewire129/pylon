using Grove.Core.Core.Services;

namespace Grove.Tests;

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

public sealed class GroveSkillInstallerTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "grove-skill-" + Guid.NewGuid().ToString("N"));

    public GroveSkillInstallerTests() => Directory.CreateDirectory(_home);

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private GroveSkillInstallerService Svc() => new(_home, isExecutableOnPath: _ => false);

    private string Skill(params string[] root) =>
        Path.Combine([_home, .. root, "skills", GroveSkillContent.SkillName, "SKILL.md"]);

    [Fact]
    public void Install_WritesOnlyForAgentsThatAreInstalled()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".gemini", "antigravity"));

        var results = Svc().Install();

        Assert.True(File.Exists(Skill(".claude")));
        Assert.True(File.Exists(Skill(".gemini", "antigravity")));
        Assert.False(File.Exists(Skill(".codex")));
        Assert.Equal(GroveSkillOutcome.AgentMissing, results.Single(r => r.Agent == "codex").Outcome);
        Assert.Equal(GroveSkillOutcome.Installed, results.Single(r => r.Agent == "claude").Outcome);
        // The shared folder is never written: several agents read it and would list the skill twice.
        Assert.False(Directory.Exists(Path.Combine(_home, ".agents")));
        Assert.Contains("name: grove-agents", File.ReadAllText(Skill(".claude")));
    }

    [Fact]
    public void Install_TreatsAnAgentOnPathAsInstalled_AndCreatesItsFolder()
    {
        var svc = new GroveSkillInstallerService(_home, isExecutableOnPath: n => n == "codex");

        var results = svc.Install();

        Assert.True(File.Exists(Skill(".codex")));
        Assert.Equal(GroveSkillOutcome.Installed, results.Single(r => r.Agent == "codex").Outcome);
    }

    [Fact]
    public void Install_IsIdempotent_AndNeverOverwritesAForeignSkill()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        var foreign = Skill(".codex");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "---\nname: grove-agents\n---\nmine\n");

        var first = Svc().Install();
        var second = Svc().Install();

        Assert.Equal(GroveSkillOutcome.UpToDate, second.Single(r => r.Agent == "claude").Outcome);
        Assert.Equal(GroveSkillOutcome.Conflict, first.Single(r => r.Agent == "codex").Outcome);
        Assert.False(first.Single(r => r.Agent == "codex").Succeeded);
        Assert.Equal("---\nname: grove-agents\n---\nmine\n", File.ReadAllText(foreign));
    }

    [Fact]
    public void RefreshInstalled_UpdatesStaleCopies_ButNeverCreatesNewOnes()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        Svc().Install();
        File.Delete(Skill(".codex")); // user removed it on purpose
        File.WriteAllText(Skill(".claude"), "old text " + GroveSkillContent.ManagedMarker + "\n");

        var refreshed = Svc().RefreshInstalled();

        Assert.Equal(GroveSkillContent.FileText, File.ReadAllText(Skill(".claude")).Replace("\r\n", "\n"));
        Assert.Equal(GroveSkillOutcome.Updated, Assert.Single(refreshed).Outcome);
        Assert.False(File.Exists(Skill(".codex")));
    }

    [Fact]
    public void Uninstall_RemovesOnlyGroveCopies_AndTidiesTheEmptyFolder()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        Svc().Install();
        File.WriteAllText(Skill(".codex"), "someone else's skill\n");

        var results = Svc().Uninstall();

        Assert.False(File.Exists(Skill(".claude")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Skill(".claude"))!));
        Assert.True(File.Exists(Skill(".codex")));
        Assert.Equal(GroveSkillOutcome.Conflict, results.Single(r => r.Agent == "codex").Outcome);
    }

    [Fact]
    public void Status_ReportsPresentInstalledAndCurrent()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Svc().Install();
        File.AppendAllText(Skill(".claude"), "\nextra");

        var claude = Svc().GetStatus().Single(s => s.Agent == "claude");
        var codex = Svc().GetStatus().Single(s => s.Agent == "codex");

        Assert.True(claude.AgentPresent);
        Assert.True(claude.IsInstalled);
        Assert.False(claude.IsCurrent);
        Assert.False(codex.AgentPresent);
        Assert.False(codex.IsInstalled);
    }
}
