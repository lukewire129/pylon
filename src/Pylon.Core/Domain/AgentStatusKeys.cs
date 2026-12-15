namespace Pylon.Core.Domain;

/// <summary>
/// The one rule for what an agent status dot shows. The desktop sidebar (project, worktree and agent rows)
/// and the TUI all colour by these keys, so a colour means the same thing wherever it appears:
/// running = green, waiting = amber, review = blue, failed = red, idle = grey / no dot.
/// </summary>
public static class AgentStatusKeys
{
    public const string Running = "running";
    public const string Waiting = "waiting";
    public const string Review = "review";
    public const string Failed = "failed";
    public const string Idle = "idle";

    /// <param name="needsReview">The run ended and nobody has opened it since.</param>
    public static string For(WorktreeRunStatus status, bool needsReview) => status switch
    {
        WorktreeRunStatus.Failed => Failed,
        WorktreeRunStatus.Waiting => Waiting,
        WorktreeRunStatus.Running => Running,
        WorktreeRunStatus.Completed when needsReview => Review,
        _ => Idle
    };

    /// <summary>The key a parent row shows for its children: the one that needs the user soonest.</summary>
    public static string MostUrgent(IEnumerable<string> keys)
    {
        var best = Idle;
        foreach (var key in keys)
        {
            if (Urgency(key) > Urgency(best))
            {
                best = key;
            }
        }

        return best;
    }

    private static int Urgency(string key) => key switch
    {
        Waiting => 4,
        Failed => 3,
        Running => 2,
        Review => 1,
        _ => 0
    };
}
