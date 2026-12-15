namespace Pylon.Core.Domain;

/// <summary>
/// The agents working or waiting in one area (a project root or a worktree), one entry per terminal.
/// Several terminals can run agents in the same folder; the area shows whichever needs the user soonest,
/// so one agent finishing does not hide another that is still working.
/// Kept as text ("key=r;key=w") in <see cref="WorktreeModel.RunLive"/> / <see cref="ProjectModel.RunLive"/>:
/// a plain string keeps the records comparable by value and reads the same from state.json in every client.
/// </summary>
public static class AgentLiveRuns
{
    public static Dictionary<string, WorktreeRunStatus> Parse(string? text)
    {
        var runs = new Dictionary<string, WorktreeRunStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (text ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.LastIndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            var status = part[(eq + 1)..] switch
            {
                "r" => WorktreeRunStatus.Running,
                "w" => WorktreeRunStatus.Waiting,
                _ => WorktreeRunStatus.Idle
            };
            if (status != WorktreeRunStatus.Idle)
            {
                runs[part[..eq]] = status;
            }
        }

        return runs;
    }

    public static string Format(IReadOnlyDictionary<string, WorktreeRunStatus> runs) =>
        string.Join(';', runs
            .Where(r => r.Value is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting)
            .OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .Select(r => $"{CleanKey(r.Key)}={(r.Value == WorktreeRunStatus.Running ? "r" : "w")}"));

    /// <summary>
    /// The terminal an event came from: its Pylon terminal key, else the agent's own session id (hook scripts
    /// installed before terminal keys were sent), else one shared slot.
    /// </summary>
    public static string KeyOf(AgentHookFacts facts) =>
        CleanKey(!string.IsNullOrWhiteSpace(facts.TerminalKey) ? facts.TerminalKey : facts.SessionId ?? string.Empty);

    private static string CleanKey(string key) => key.Trim().Replace(';', '_').Replace('=', '_');

    /// <summary>
    /// The area's status and live list after <paramref name="facts"/>, or null when the event changes nothing.
    /// <paramref name="needsReview"/> is the area's "finished, not looked at yet" mark.
    /// </summary>
    public static (WorktreeRunStatus Status, string Live)? Next(
        AgentHookFacts facts, WorktreeRunStatus areaStatus, string? live, bool needsReview = false)
    {
        var runs = Parse(live);
        var key = KeyOf(facts);
        var isEnd = facts.Event is AgentRunRules.SessionEndEvent or "exit";

        // An agent ended and we cannot tell which entry it was (its terminal is not listed: an older hook script
        // named entries differently). Drop them all rather than leave one "working" forever; an agent that is
        // still there is listed again at its next event.
        if (isEnd && runs.Count > 0 && !runs.ContainsKey(key))
        {
            return (WorktreeRunStatus.Idle, string.Empty);
        }

        // Some events name no terminal and no session, so they cannot be matched to an entry by key.
        if (!runs.ContainsKey(key))
        {
            if (key.Length == 0 && runs.Count == 1)
            {
                key = runs.Keys.First(); // the only agent here: it is that one
            }
            else if (key.Length == 0 && runs.Count > 1)
            {
                runs.Clear(); // could be any of them: the event speaks for the whole area, as it did before
                runs[key] = areaStatus;
            }
            else if (runs.Remove(string.Empty, out var unnamed))
            {
                runs[key] = unnamed; // an earlier event of this agent came without a name
            }
        }

        // With nothing listed the area status is this agent's own (state written before terminals were told apart).
        var own = runs.TryGetValue(key, out var listed)
            ? listed
            : runs.Count == 0 ? areaStatus : WorktreeRunStatus.Idle;
        // The review mark is the area's. It only matters when "own" is a finished status, and that is the
        // area's status with nothing listed: every agent here has ended its turn.
        if (AgentRunRules.NextStatus(facts.Event, own, needsReview) is not { } next)
        {
            return null;
        }

        if (next is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting)
        {
            runs[key] = next;
        }
        else
        {
            runs.Remove(key);
        }

        var status = runs.ContainsValue(WorktreeRunStatus.Waiting) ? WorktreeRunStatus.Waiting
            : runs.ContainsValue(WorktreeRunStatus.Running) ? WorktreeRunStatus.Running
            : next;
        return (status, Format(runs));
    }
}
