using Pylon.Core.Domain;
using Xunit;

namespace Pylon.Tests;

public sealed class AgentStatusKeysTests
{
    private static ProjectModel Project(WorktreeRunStatus status = WorktreeRunStatus.Idle, bool needsReview = false) =>
        new("p1", "proj", @"C:\none\proj", "main", "", IsRealPath: false, RunStatus: status, RunNeedsReview: needsReview);

    private static WorktreeModel Worktree(string name, WorktreeRunStatus status, bool needsReview = false) =>
        new("wt-" + name, "p1", "", name, "b", @"C:\none\" + name, "", "", WorkStatus.Planned, 0, 0, IsRealPath: false,
            RunStatus: status, RunNeedsReview: needsReview);

    [Theory]
    [InlineData(WorktreeRunStatus.Idle, false, "idle")]
    [InlineData(WorktreeRunStatus.Running, false, "running")]
    [InlineData(WorktreeRunStatus.Waiting, false, "waiting")]
    [InlineData(WorktreeRunStatus.Completed, true, "review")]
    [InlineData(WorktreeRunStatus.Completed, false, "idle")]
    [InlineData(WorktreeRunStatus.Failed, false, "failed")]
    [InlineData(WorktreeRunStatus.Failed, true, "failed")]
    public void Key_FollowsRunStatus(WorktreeRunStatus status, bool needsReview, string expected)
    {
        Assert.Equal(expected, AgentStatusKeys.For(status, needsReview));
        Assert.Equal(expected, Project(status, needsReview).StatusColorKey);
        Assert.Equal(expected, Worktree("a", status, needsReview).StatusColorKey);
    }

    [Fact]
    public void ReviewedCompletedRun_ShowsNoDot()
    {
        Assert.False(Worktree("a", WorktreeRunStatus.Completed).ShowAgentStatusIndicator);
        Assert.True(Worktree("a", WorktreeRunStatus.Completed, needsReview: true).ShowAgentStatusIndicator);
    }

    [Fact]
    public void ProjectRow_ShowsTheMostUrgentOfItsWorktrees()
    {
        var group = new SidebarProjectGroup(
            Project(WorktreeRunStatus.Running),
            [Worktree("a", WorktreeRunStatus.Completed, needsReview: true), Worktree("b", WorktreeRunStatus.Waiting)],
            ShowWorktrees: true);

        Assert.Equal("waiting", group.StatusColorKey);
        Assert.True(group.ShowAgentStatusIndicator);
        Assert.StartsWith("b · ", group.AgentStatusTooltip);
    }

    [Fact]
    public void ProjectRow_WithNothingGoingOn_ShowsNoDot()
    {
        var group = new SidebarProjectGroup(Project(), [Worktree("a", WorktreeRunStatus.Idle)], ShowWorktrees: true);

        Assert.Equal("idle", group.StatusColorKey);
        Assert.False(group.ShowAgentStatusIndicator);
    }

    [Fact]
    public void MostUrgent_Order_IsWaitingFailedRunningReviewIdle()
    {
        Assert.Equal("waiting", AgentStatusKeys.MostUrgent(["running", "failed", "waiting", "review"]));
        Assert.Equal("failed", AgentStatusKeys.MostUrgent(["running", "failed", "review"]));
        Assert.Equal("running", AgentStatusKeys.MostUrgent(["idle", "review", "running"]));
        Assert.Equal("review", AgentStatusKeys.MostUrgent(["idle", "review"]));
        Assert.Equal("idle", AgentStatusKeys.MostUrgent([]));
    }
}
