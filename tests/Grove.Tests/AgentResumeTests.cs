using Grove.Core.Core.Chat;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Scratch;
using Grove.Core.Core.Services;

namespace Grove.Tests;

/// <summary>"Resume unless the user ended the agent" — the rule the app and the TUI share.</summary>
public class AgentResumeTests
{
    private static readonly IWorktreeContextService Contexts =
        new WorktreeContextService(Path.Combine(Path.GetTempPath(), "grove-tests-resume-" + Guid.NewGuid().ToString("N")));

    private static WorktreeModel Worktree() => new(
        "wt-a", "p1", "work-1", "a", "feat/a", @"C:\wt\a", "", "", WorkStatus.Planned, 0, 0, true);

    private static AgentHookFacts Facts(string evt, string? session = null) =>
        AgentHookFacts.From(evt, "codex", session, null, null, DateTimeOffset.Now);

    [Fact]
    public void Agent_cut_off_without_the_user_ending_it_is_resumed()
    {
        var wt = AgentRunRules.Apply(Worktree(), Facts("stop", "s1"));

        Assert.Equal(new AgentResume.Launch("codex resume s1", "s1"), AgentResume.For(wt, Contexts));
    }

    [Fact]
    public void Agent_the_user_ended_opens_a_plain_terminal_until_it_works_again()
    {
        var ended = AgentRunRules.Apply(AgentRunRules.Apply(Worktree(), Facts("stop", "s1")), Facts(AgentRunRules.SessionEndEvent));
        Assert.True(ended.RunEnded);
        Assert.Equal(AgentResume.Launch.PlainTerminal, AgentResume.For(ended, Contexts));

        // A late stop from the ended run doesn't undo it; a new prompt does.
        Assert.True(AgentRunRules.Apply(ended, Facts("stop")).RunEnded);
        Assert.False(AgentRunRules.Apply(ended, Facts("prompt_submit", "s2")).RunEnded);
    }

    [Fact]
    public void Nothing_to_resume_or_unknown_agent_opens_a_plain_terminal()
    {
        Assert.Equal(AgentResume.Launch.PlainTerminal, AgentResume.For(Worktree(), Contexts));
        Assert.Equal(AgentResume.Launch.PlainTerminal, AgentResume.For(Worktree() with { RunSessionId = "s1" }, Contexts));
    }

    [Fact]
    public void Scratch_folder_resumes_its_newest_conversation_even_after_the_agent_was_ended()
    {
        var root = Path.Combine(Path.GetTempPath(), "grove-tests-scratch-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = ScratchFolder.Create(Path.Combine(root, "scratch"));
            var profile = Path.Combine(root, "profile");
            var dir = ClaudeSessionCatalog.ProjectDirectoryFor(folder, profile);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "old.jsonl"), UserLine("옛 대화"));
            File.SetLastWriteTimeUtc(Path.Combine(dir, "old.jsonl"), DateTime.UtcNow.AddHours(-2));
            File.WriteAllText(Path.Combine(dir, "new.jsonl"), UserLine("새 대화"));

            var project = new ProjectModel("p1", "낙서", folder, "main", "", IsRealPath: true, RunEnded: true);

            Assert.Equal(
                new AgentResume.Launch(AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, "new"), "new"),
                AgentResume.For(project, Contexts, profile));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    [Fact]
    public void Scratch_folder_without_a_conversation_starts_the_agent_fresh()
    {
        var root = Path.Combine(Path.GetTempPath(), "grove-tests-scratch-fresh-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = ScratchFolder.Create(Path.Combine(root, "scratch"));
            var project = new ProjectModel("p1", "낙서", folder, "main", "", IsRealPath: true);

            var launch = AgentResume.For(project, Contexts, Path.Combine(root, "profile"));

            Assert.Null(launch.SessionId);
            Assert.False(string.IsNullOrWhiteSpace(launch.Command));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private static string UserLine(string text) =>
        $$$"""{"type":"user","message":{"role":"user","content":"{{{text}}}"}}""" + "\n";
}
