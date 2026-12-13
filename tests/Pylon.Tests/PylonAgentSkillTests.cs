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

public sealed class PylonSkillInstallerTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "pylon-skill-" + Guid.NewGuid().ToString("N"));

    public PylonSkillInstallerTests() => Directory.CreateDirectory(_home);

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private PylonSkillInstallerService Svc() => new(_home, isExecutableOnPath: _ => false);

    private string Skill(params string[] root) =>
        Path.Combine([_home, .. root, "skills", PylonSkillContent.SkillName, "SKILL.md"]);

    [Fact]
    public void Install_WritesOnlyForAgentsThatAreInstalled()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".gemini", "antigravity"));

        var results = Svc().Install();

        Assert.True(File.Exists(Skill(".claude")));
        Assert.True(File.Exists(Skill(".gemini", "antigravity")));
        Assert.False(File.Exists(Skill(".codex")));
        Assert.Equal(PylonSkillOutcome.AgentMissing, results.Single(r => r.Agent == "codex").Outcome);
        Assert.Equal(PylonSkillOutcome.Installed, results.Single(r => r.Agent == "claude").Outcome);
        // The shared folder is never written: several agents read it and would list the skill twice.
        Assert.False(Directory.Exists(Path.Combine(_home, ".agents")));
        Assert.Contains("name: pylon-agents", File.ReadAllText(Skill(".claude")));
    }

    [Fact]
    public void Install_TreatsAnAgentOnPathAsInstalled_AndCreatesItsFolder()
    {
        var svc = new PylonSkillInstallerService(_home, isExecutableOnPath: n => n == "codex");

        var results = svc.Install();

        Assert.True(File.Exists(Skill(".codex")));
        Assert.Equal(PylonSkillOutcome.Installed, results.Single(r => r.Agent == "codex").Outcome);
    }

    [Fact]
    public void Install_IsIdempotent_AndNeverOverwritesAForeignSkill()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        var foreign = Skill(".codex");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "---\nname: pylon-agents\n---\nmine\n");

        var first = Svc().Install();
        var second = Svc().Install();

        Assert.Equal(PylonSkillOutcome.UpToDate, second.Single(r => r.Agent == "claude").Outcome);
        Assert.Equal(PylonSkillOutcome.Conflict, first.Single(r => r.Agent == "codex").Outcome);
        Assert.False(first.Single(r => r.Agent == "codex").Succeeded);
        Assert.Equal("---\nname: pylon-agents\n---\nmine\n", File.ReadAllText(foreign));
    }

    [Fact]
    public void RefreshInstalled_UpdatesStaleCopies_ButNeverCreatesNewOnes()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        Svc().Install();
        File.Delete(Skill(".codex")); // user removed it on purpose
        File.WriteAllText(Skill(".claude"), "old text " + PylonSkillContent.ManagedMarker + "\n");

        var refreshed = Svc().RefreshInstalled();

        Assert.Equal(PylonSkillContent.FileText, File.ReadAllText(Skill(".claude")).Replace("\r\n", "\n"));
        Assert.Equal(PylonSkillOutcome.Updated, Assert.Single(refreshed).Outcome);
        Assert.False(File.Exists(Skill(".codex")));
    }

    [Fact]
    public void Uninstall_RemovesOnlyPylonCopies_AndTidiesTheEmptyFolder()
    {
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        Svc().Install();
        File.WriteAllText(Skill(".codex"), "someone else's skill\n");

        var results = Svc().Uninstall();

        Assert.False(File.Exists(Skill(".claude")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Skill(".claude"))!));
        Assert.True(File.Exists(Skill(".codex")));
        Assert.Equal(PylonSkillOutcome.Conflict, results.Single(r => r.Agent == "codex").Outcome);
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
