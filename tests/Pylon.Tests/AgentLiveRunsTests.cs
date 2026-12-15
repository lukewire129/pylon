using Pylon.Core.Domain;
using Xunit;

namespace Pylon.Tests;

/// <summary>Several terminals running agents in one folder: the area shows the most urgent of them.</summary>
public sealed class AgentLiveRunsTests
{
    private static WorktreeModel Worktree() =>
        new("wt1", "p1", "", "feat", "b", @"C:\none\feat", "", "", WorkStatus.Planned, 0, 0, IsRealPath: false);

    private static ProjectModel Project() =>
        new("p1", "proj", @"C:\none\proj", "main", "", IsRealPath: false);

    private static AgentHookFacts Hook(string evt, string? terminal, string? session = null) =>
        AgentHookFacts.From(evt, "claude", session ?? terminal, null, null, DateTimeOffset.Now, terminal);

    private static WorktreeModel Apply(WorktreeModel wt, params AgentHookFacts[] hooks) =>
        hooks.Aggregate(wt, AgentRunRules.Apply);

    [Fact]
    public void OneAgentFinishing_DoesNotHideAnotherStillWorking()
    {
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("stop", "t1"));

        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
        Assert.Equal("running", wt.StatusColorKey);
        Assert.False(wt.RunNeedsReview);

        // The last one finishes: now the run is done and asks for a look.
        wt = Apply(wt, Hook("stop", "t2"));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);
        Assert.Equal("", wt.RunLive);
    }

    [Fact]
    public void OneAgentWaiting_WinsOverOthersWorking()
    {
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("notification", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);

        // The waiting one is answered and works again: back to running, the other was never lost.
        wt = Apply(wt, Hook("prompt_submit", "t1"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        wt = Apply(wt, Hook("stop", "t1"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
    }

    [Fact]
    public void ProjectRoot_FollowsTheSameRule()
    {
        var project = new[] { Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("stop", "t2") }
            .Aggregate(Project(), AgentRunRules.Apply);

        Assert.Equal(WorktreeRunStatus.Running, project.RunStatus);
        Assert.Equal("running", project.StatusColorKey);
    }

    [Fact]
    public void ClosingOneTerminal_KeepsTheOtherAgentsStatus()
    {
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("notification", "t2"), Hook("session_end", "t2"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        wt = Apply(wt, Hook("session_end", "t1"));
        Assert.Equal(WorktreeRunStatus.Idle, wt.RunStatus);
        Assert.Equal("", wt.RunLive);
    }

    [Fact]
    public void ASecondAgentStarting_DoesNotResetTheFirst()
    {
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("session_start", "t2"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
    }

    [Fact]
    public void SingleAgent_BehavesAsBefore()
    {
        var wt = Apply(Worktree(), Hook("session_start", "t1"));
        Assert.Equal(WorktreeRunStatus.Idle, wt.RunStatus);

        wt = Apply(wt, Hook("prompt_submit", "t1"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        wt = Apply(wt, Hook("notification", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);

        wt = Apply(wt, Hook("stop", "t1"));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);

        // A resume while the turn is still marked running keeps it running.
        wt = Apply(Worktree() with { RunStatus = WorktreeRunStatus.Running }, Hook("session_start", "t1"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);
    }

    [Fact]
    public void IdleNotice_AfterATurnNobodyLookedAt_KeepsAskingForALook()
    {
        var done = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("stop", "t1"));
        Assert.Equal(WorktreeRunStatus.Completed, done.RunStatus);
        Assert.True(done.RunNeedsReview);

        // About a minute later Claude says it is idle. Nothing changes: the finished run still asks for a look.
        var idle = Apply(done, Hook("idle_prompt", "t1"));
        Assert.Equal(done, idle);
        Assert.Equal("review", idle.StatusColorKey);

        // A run that failed and was not looked at is kept the same way.
        var failed = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("failed", "t1"));
        Assert.True(failed.RunNeedsReview);
        Assert.Equal(failed, Apply(failed, Hook("idle_prompt", "t1")));

        // Once somebody looked, the same notice means the agent waits for the next prompt.
        var looked = Apply(done with { RunNeedsReview = false }, Hook("idle_prompt", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, looked.RunStatus);
        Assert.Equal("waiting", looked.StatusColorKey);
        Assert.Equal(WorkStatus.PendingApproval, looked.Status);

        // The project root follows the same rule.
        var project = new[] { Hook("prompt_submit", "t1"), Hook("stop", "t1") }.Aggregate(Project(), AgentRunRules.Apply);
        Assert.True(project.RunNeedsReview);
        Assert.Equal(project, AgentRunRules.Apply(project, Hook("idle_prompt", "t1")));
        Assert.Equal(
            WorktreeRunStatus.Waiting,
            AgentRunRules.Apply(project with { RunNeedsReview = false }, Hook("idle_prompt", "t1")).RunStatus);
    }

    [Fact]
    public void IdleNotice_FromEitherOfTwoFinishedAgents_KeepsTheAreaAskingForALook()
    {
        var done = Apply(Worktree(),
            Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("stop", "t1"), Hook("stop", "t2"));
        Assert.True(done.RunNeedsReview);

        Assert.Equal(done, Apply(done, Hook("idle_prompt", "t1"), Hook("idle_prompt", "t2")));
    }

    [Fact]
    public void IdleNotice_WhileAnotherAgentStillWorks_WaitsAsANotificationDoes()
    {
        // The area is not asking for a look yet (another agent is working), so there is no mark to keep.
        var wt = Apply(Worktree(),
            Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("stop", "t1"), Hook("idle_prompt", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);

        // A turn whose stop never arrived is still marked running: the notice is the first word that it ended.
        wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("idle_prompt", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);
    }

    [Fact]
    public void PermissionRequest_Waits_AndThePlainNotificationBehavesAsBefore()
    {
        // Claude's permission prompt arrives as "blocked".
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("blocked", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);
        Assert.Equal("waiting", wt.StatusColorKey);

        wt = Apply(wt, Hook("stop", "t1"));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.True(wt.RunNeedsReview);

        // A Claude Code version that does not say which notice fired still sends "notification",
        // and that is handled as it always was: the finished run turns into a wait.
        wt = Apply(wt, Hook("notification", "t1"));
        Assert.Equal(WorktreeRunStatus.Waiting, wt.RunStatus);
        Assert.False(wt.RunNeedsReview);
    }

    [Fact]
    public void OlderHookScript_WithoutTerminalKey_TellsAgentsApartBySessionId()
    {
        var wt = Apply(Worktree(),
            Hook("prompt_submit", terminal: null, session: "s1"),
            Hook("prompt_submit", terminal: null, session: "s2"),
            Hook("stop", terminal: null, session: "s1"));
        Assert.Equal(WorktreeRunStatus.Running, wt.RunStatus);

        // Pylon reports a closed terminal by its key, which such entries do not carry: nothing may stay
        // "working" forever, so the list is dropped and a surviving agent is listed again at its next event.
        wt = Apply(wt, Hook("session_end", "t9", session: null));
        Assert.Equal(WorktreeRunStatus.Idle, wt.RunStatus);
        Assert.Equal("", wt.RunLive);
    }

    [Fact]
    public void EventWithoutAnyName_IsTheOnlyAgentsEvent()
    {
        // e.g. a stop that carries no session id after a prompt_submit that did.
        var wt = Apply(Worktree(), Hook("prompt_submit", terminal: null, session: "s1"), Hook("stop", null));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.Equal("", wt.RunLive);

        // ...and the other way round.
        wt = Apply(Worktree(), Hook("prompt_submit", null), Hook("stop", "t1"));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.Equal("", wt.RunLive);
    }

    [Fact]
    public void EventWithoutAnyName_AmongSeveralAgents_SpeaksForTheWholeArea()
    {
        var wt = Apply(Worktree(), Hook("prompt_submit", "t1"), Hook("prompt_submit", "t2"), Hook("stop", null));
        Assert.Equal(WorktreeRunStatus.Completed, wt.RunStatus);
        Assert.Equal("", wt.RunLive);
    }

    [Fact]
    public void TheTerminalKeyTheHookScriptSends_ReachesTheApp()
    {
        // What pylon-hook.ps1 writes to the app's pipe (camelCase), read the way the pipe server reads it.
        const string line = """{"token":"t","event":"prompt_submit","agentType":"claude","cwd":"C:\\repo","sessionId":"s1","terminalKey":"wt:abc#2"}""";
        var envelope = System.Text.Json.JsonSerializer.Deserialize<Pylon.Core.Workers.PipeHookEnvelope>(
            line, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.Equal("wt:abc#2", envelope.TerminalKey);
        Assert.Equal("wt:abc#2", envelope.ToRequest().TerminalKey);
    }

    [Fact]
    public void LiveList_SurvivesBeingWrittenAndReadBack()
    {
        var runs = new Dictionary<string, WorktreeRunStatus>
        {
            ["proj:a;b=c"] = WorktreeRunStatus.Waiting,
            ["t1"] = WorktreeRunStatus.Running,
            ["done"] = WorktreeRunStatus.Completed
        };

        var back = AgentLiveRuns.Parse(AgentLiveRuns.Format(runs));
        Assert.Equal(2, back.Count);
        Assert.Equal(WorktreeRunStatus.Running, back["t1"]);
        Assert.Contains(WorktreeRunStatus.Waiting, back.Values);
        Assert.Empty(AgentLiveRuns.Parse(null));
        Assert.Empty(AgentLiveRuns.Parse("garbage;;=;x=z"));
    }
}
