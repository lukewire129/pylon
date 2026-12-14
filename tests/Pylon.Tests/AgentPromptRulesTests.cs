using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class AgentPromptRulesTests
{
    [Theory]
    [InlineData("idle", true, "idle")]
    [InlineData("WORKING", true, "working")]
    [InlineData(" blocked ", true, "blocked")]
    [InlineData("done", true, "done")]
    [InlineData("unknown", true, "unknown")]
    [InlineData("running", false, "")]
    [InlineData("", false, "")]
    [InlineData(null, false, "")]
    public void TryNormalizeStatus_ValidatesExpectedValues(string? raw, bool ok, string expected)
    {
        Assert.Equal(ok, AgentPromptRules.TryNormalizeStatus(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(WorktreeRunStatus.Idle, "idle")]
    [InlineData(WorktreeRunStatus.Running, "working")]
    [InlineData(WorktreeRunStatus.Waiting, "blocked")]
    [InlineData(WorktreeRunStatus.Completed, "done")]
    [InlineData(WorktreeRunStatus.Failed, "done")]
    public void FromRunStatus_MapsLifecycleStates(WorktreeRunStatus status, string expected) =>
        Assert.Equal(expected, AgentPromptRules.FromRunStatus(status));

    [Theory]
    [InlineData("5000", true, 5000)]
    [InlineData("5000ms", true, 5000)]
    [InlineData("120s", true, 120_000)]
    [InlineData("0", false, 0)]
    [InlineData("-10", false, 0)]
    [InlineData("abc", false, 0)]
    [InlineData(null, false, 0)]
    public void TryParseTimeoutMs_AcceptsMillisecondsAndSeconds(string? raw, bool ok, int expected)
    {
        Assert.Equal(ok, AgentPromptRules.TryParseTimeoutMs(raw, out var parsed));
        if (ok)
        {
            Assert.Equal(expected, parsed);
        }
    }

    [Fact]
    public void EvaluateWaitTick_StallsWhenNonWorkingAgentShowsNoActivityFor5Seconds()
    {
        var waiting = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "idle",
            idleMs: 10_000,
            currentOutputSeq: 10,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 4_000,
            timeoutMs: 30_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Continue, waiting.Kind);
        Assert.False(waiting.ActivityObserved);

        var stalled = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "idle",
            idleMs: 15_000,
            currentOutputSeq: 10,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 5_000,
            timeoutMs: 30_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Stalled, stalled.Kind);
    }

    [Fact]
    public void EvaluateWaitTick_ObservesWorkingThenMatchesDone()
    {
        var working = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "working",
            idleMs: 100,
            currentOutputSeq: 10,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 500,
            timeoutMs: 30_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Continue, working.Kind);
        Assert.True(working.ActivityObserved);

        var done = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: working.ActivityObserved,
            reportedStatus: "done",
            idleMs: 500,
            currentOutputSeq: 12,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 8_000,
            timeoutMs: 30_000);
        // Output arrived recently (< quietMs), so wait until terminal settles before matching done.
        Assert.Equal(AgentPromptRules.WaitTickKind.Continue, done.Kind);

        var settled = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: working.ActivityObserved,
            reportedStatus: "done",
            idleMs: 5_500,
            currentOutputSeq: 12,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 13_000,
            timeoutMs: 30_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Matched, settled.Kind);
        Assert.Equal("done", settled.Status);
    }

    [Fact]
    public void EvaluateWaitTick_MatchesBlockedImmediatelyEvenWithRecentOutput()
    {
        var blocked = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "blocked",
            idleMs: 50,
            currentOutputSeq: 11,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 400,
            timeoutMs: 30_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Matched, blocked.Kind);
        Assert.Equal("blocked", blocked.Status);
        Assert.True(blocked.ActivityObserved);
    }

    [Fact]
    public void EvaluateWaitTick_WithoutHooks_UsesOutputSeqAndQuietWindow()
    {
        var streaming = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "unknown",
            idleMs: 200,
            currentOutputSeq: 11,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 1_000,
            timeoutMs: 30_000,
            quietMs: 5_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Continue, streaming.Kind);
        Assert.True(streaming.ActivityObserved);

        var quiet = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: streaming.ActivityObserved,
            reportedStatus: "unknown",
            idleMs: 5_200,
            currentOutputSeq: 11,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 6_500,
            timeoutMs: 30_000,
            quietMs: 5_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Matched, quiet.Kind);
        Assert.Equal("idle", quiet.Status);
    }

    [Fact]
    public void EvaluateWaitTick_HonorsTimeoutBeforeActivityGate()
    {
        var timedOut = AgentPromptRules.EvaluateWaitTick(
            startedWorking: false,
            activityAlreadyObserved: false,
            reportedStatus: "idle",
            idleMs: 1_000,
            currentOutputSeq: 10,
            beforeOutputSeq: 10,
            AgentPromptRules.DefaultUntilStatuses,
            elapsedMs: 2_000,
            timeoutMs: 2_000);
        Assert.Equal(AgentPromptRules.WaitTickKind.Timeout, timedOut.Kind);
    }
}
