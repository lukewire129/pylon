using Grove.Core.Core.Domain;

namespace Grove.Tests;

public class AgentRunRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private static WorktreeModel Worktree(string path = @"C:\wt\a") => new(
        "wt-a", "p1", "work-1", "a", "feat/a", path, "", "", WorkStatus.Planned, 0, 0, true);

    private static AgentHookFacts Facts(string evt, string? agent = "claude", string? session = "s1") =>
        AgentHookFacts.From(evt, agent, session, transcriptPath: null, summary: null, T0);

    [Fact]
    public void Prompt_then_stop_runs_and_completes_the_turn_and_records_the_session()
    {
        var running = AgentRunRules.Apply(Worktree(), Facts("prompt_submit"));
        Assert.Equal(WorktreeRunStatus.Running, running.RunStatus);
        Assert.Equal(WorkStatus.InProgress, running.Status);
        Assert.Equal(AgentType.Claude, running.RunAgentType);
        Assert.Equal("s1", running.RunSessionId);

        var done = AgentRunRules.Apply(running, Facts("stop") with { At = T0.AddMinutes(3) });
        Assert.Equal(WorktreeRunStatus.Completed, done.RunStatus);
        Assert.True(done.RunNeedsReview);
        Assert.Equal(3, done.DurationMinutes);
    }

    [Fact]
    public void Session_start_keeps_the_last_conversation_as_the_resume_target()
    {
        var worked = AgentRunRules.Apply(Worktree(), Facts("stop", "codex", "old"));
        var restarted = AgentRunRules.Apply(worked, Facts("session_start", "claude", "brand-new"));

        Assert.Equal("old", restarted.RunSessionId);
        Assert.Equal(AgentType.Codex, restarted.RunAgentType); // agent and id stay a pair
    }

    [Fact]
    public void Unknown_events_change_nothing()
    {
        var wt = Worktree();
        Assert.Same(wt, AgentRunRules.Apply(wt, Facts("pre_tool_use")));
    }

    [Fact]
    public void Hook_from_a_subfolder_belongs_to_the_innermost_workspace()
    {
        var outer = Worktree(@"C:\wt") with { Id = "outer" };
        var inner = Worktree(@"C:\wt\inner") with { Id = "inner" };
        var sibling = Worktree(@"C:\wt\inner2") with { Id = "sibling" };

        var (hit, _) = AgentRunRules.ResolveTarget(null, null, @"C:\wt\inner\src", [outer, inner, sibling], []);

        Assert.Equal("inner", hit?.Id);
    }
}
