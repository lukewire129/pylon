namespace Pylon.Core.Domain;

/// <summary>What one agent hook event says (from the hook script, or from Pylon itself for session_end).</summary>
public sealed record AgentHookFacts(
    string Event,
    AgentType? Agent,
    string? SessionId,
    string? TranscriptPath,
    string? Summary,
    DateTimeOffset At,
    // The Pylon terminal the agent runs in (PYLON_TERMINAL_KEY). Null from hook scripts installed before it was sent.
    string? TerminalKey = null)
{
    public static AgentHookFacts From(string? rawEvent, string? rawAgent, string? sessionId, string? transcriptPath, string? summary, DateTimeOffset at, string? terminalKey = null) =>
        new(AgentRunRules.NormalizeEvent(rawEvent), AgentRunRules.ParseAgent(rawAgent), sessionId, transcriptPath, summary, at, terminalKey);
}

/// <summary>
/// The one rule for how an agent hook event changes a worktree's / project's run record. The running app
/// (WorkspaceStateService) and the terminal daemon (writes state.json while the app is closed) both apply it,
/// so a run looks the same whichever of them received the event.
/// </summary>
public static class AgentRunRules
{
    public const string SessionStartEvent = "session_start";

    /// <summary>The user ended the agent (quit it, or closed its terminal). Sent by Pylon, not by the agents.</summary>
    public const string SessionEndEvent = "session_end";

    /// <summary>
    /// The agent stopped to ask for permission. The hook script sends this for Claude Code's Notification hook
    /// when its <c>notification_type</c> is <c>permission_prompt</c>.
    /// </summary>
    public const string BlockedEvent = "blocked";

    /// <summary>
    /// Claude Code's notice that it has sat idle since its turn ended (<c>notification_type</c>
    /// <c>idle_prompt</c>, about a minute after the last answer). The hook script sends it under this name.
    /// </summary>
    public const string IdlePromptEvent = "idle_prompt";

    /// <summary>
    /// Tool execution finished or resumed (Claude Code / Grok Build <c>PostToolUse</c> / <c>PostToolUseFailure</c>
    /// hooks). Only transitions <see cref="WorktreeRunStatus.Waiting"/> back to <see cref="WorktreeRunStatus.Running"/>
    /// so normal tool calls are no-ops and late async hooks never reopen a finished run.
    /// </summary>
    public const string ToolResumeEvent = "tool_resume";

    /// <summary>
    /// A running or waiting turn was cancelled without completing (Grok <c>StopCancelled</c> or Antigravity
    /// <c>USER_CANCELED</c>). Clears <see cref="WorktreeRunStatus.Running"/> and <see cref="WorktreeRunStatus.Waiting"/>
    /// back to <see cref="WorktreeRunStatus.Idle"/> without marking the run completed or needing review.
    /// </summary>
    public const string CancelledEvent = "cancelled";

    public static string NormalizeEvent(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsLifecycleEvent(string evt) => evt is
        "prompt_submit" or "user_prompt_submit" or "running" or
        ToolResumeEvent or
        CancelledEvent or
        "notification" or "waiting" or BlockedEvent or
        IdlePromptEvent or
        "stop" or "turn_complete" or "completed" or
        "failed" or "error" or
        SessionStartEvent or
        SessionEndEvent or "exit";

    public static AgentType? ParseAgent(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "claude" or "claude-code" => AgentType.Claude,
        "codex" or "openai-codex" => AgentType.Codex,
        "agy" or "antigravity" or "antigravity-cli" => AgentType.Agy,
        "grok" or "grok-build" or "grokbuild" => AgentType.Grok,
        "copilot" => AgentType.Copilot,
        _ => null
    };

    /// <summary>
    /// The run status after <paramref name="evt"/>, or null when the event doesn't change the run.
    /// <paramref name="needsReview"/> is whether the run finished and nobody has looked at it yet.
    /// </summary>
    public static WorktreeRunStatus? NextStatus(string evt, WorktreeRunStatus current, bool needsReview = false) => evt switch
    {
        "prompt_submit" or "user_prompt_submit" or "running" => WorktreeRunStatus.Running,
        // After a permission/elicitation wait, tool completion/failure proves the agent is working again.
        // In every other state this is a no-op so normal tool calls write nothing and late async hooks
        // cannot turn a finished run back into Running.
        ToolResumeEvent => current == WorktreeRunStatus.Waiting ? WorktreeRunStatus.Running : null,
        "notification" or "waiting" or BlockedEvent => WorktreeRunStatus.Waiting,
        // Claude sends idle_prompt ~60s after sitting idle at the prompt. That is not a blocking
        // permission/input wait, so never move a finished or idle run to Waiting. Only clear a stuck
        // Running whose stop hook never arrived.
        IdlePromptEvent => current == WorktreeRunStatus.Running ? WorktreeRunStatus.Idle : null,
        // Cancelled turn (Ctrl+C, declined permission prompt, max_turns): clear active Running/Waiting
        // back to Idle without turning a completed run into Idle or marking review needed.
        CancelledEvent => current is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting ? WorktreeRunStatus.Idle : null,
        "stop" or "turn_complete" or "completed" => WorktreeRunStatus.Completed,
        "failed" or "error" => WorktreeRunStatus.Failed,
        // A new session doesn't end a turn still marked running (resume while working).
        SessionStartEvent => current == WorktreeRunStatus.Running ? WorktreeRunStatus.Running : WorktreeRunStatus.Idle,
        // The agent quit: only "not running" now; agent, session id and transcript stay for a later resume.
        SessionEndEvent or "exit" => WorktreeRunStatus.Idle,
        _ => null
    };

    public static WorktreeModel Apply(WorktreeModel worktree, AgentHookFacts facts)
    {
        // Several terminals can run agents here: the worktree shows whichever needs the user soonest.
        if (AgentLiveRuns.Next(facts, worktree.RunStatus, worktree.RunLive, worktree.RunNeedsReview) is not var (status, live))
        {
            return worktree;
        }

        var isStart = facts.Event == SessionStartEvent;
        var started = status == WorktreeRunStatus.Running
            ? (facts.Event == ToolResumeEvent && worktree.RunStartedAt.HasValue ? worktree.RunStartedAt : facts.At)
            : worktree.RunStartedAt;
        DateTimeOffset? completed = status switch
        {
            WorktreeRunStatus.Completed or WorktreeRunStatus.Failed => facts.At,
            WorktreeRunStatus.Running => null,
            _ => worktree.RunCompletedAt
        };
        var duration = started.HasValue && completed.HasValue && completed.Value >= started.Value
            ? Math.Max(1, (int)Math.Ceiling((completed.Value - started.Value).TotalMinutes))
            : worktree.DurationMinutes;

        return worktree with
        {
            RunStatus = status,
            RunLive = live,
            RunNeedsReview = AgentReviewRules.Next(worktree.RunNeedsReview, worktree.RunStatus, status),
            // Agent type and session id move together, so a resume never pairs one agent with another's id.
            // A just-started agent has no conversation yet: the last real one stays the resume target.
            RunAgentType = isStart ? worktree.RunAgentType : facts.Agent ?? worktree.RunAgentType ?? AgentType.Claude,
            RunSessionId = Keep(isStart, facts.SessionId) ?? worktree.RunSessionId,
            RunTranscriptPath = Keep(isStart, facts.TranscriptPath) ?? worktree.RunTranscriptPath,
            RunSummary = string.IsNullOrWhiteSpace(facts.Summary) ? worktree.RunSummary : facts.Summary.Trim(),
            RunStartedAt = started,
            RunCompletedAt = completed,
            RunExitCode = status == WorktreeRunStatus.Running ? null : worktree.RunExitCode,
            DurationMinutes = duration,
            RunEnded = NextEnded(facts.Event, worktree.RunEnded),
            Status = status switch
            {
                WorktreeRunStatus.Running => WorkStatus.InProgress,
                WorktreeRunStatus.Waiting => WorkStatus.PendingApproval,
                _ => worktree.Status
            }
        };
    }

    public static ProjectModel Apply(ProjectModel project, AgentHookFacts facts)
    {
        if (AgentLiveRuns.Next(facts, project.RunStatus, project.RunLive, project.RunNeedsReview) is not var (status, live))
        {
            return project;
        }

        var isStart = facts.Event == SessionStartEvent;
        var sessionId = Keep(isStart, facts.SessionId);
        return project with
        {
            RunStatus = status,
            RunLive = live,
            RunNeedsReview = AgentReviewRules.Next(project.RunNeedsReview, project.RunStatus, status),
            RunAgentType = isStart ? project.RunAgentType : facts.Agent ?? project.RunAgentType ?? AgentType.Claude,
            RunSessionId = sessionId ?? project.RunSessionId,
            // Hook events come only from Pylon-launched agents (the hook script filters the rest).
            RunSessionFromPylon = sessionId is not null || project.RunSessionFromPylon,
            RunTranscriptPath = Keep(isStart, facts.TranscriptPath) ?? project.RunTranscriptPath,
            RunEnded = NextEnded(facts.Event, project.RunEnded)
        };
    }

    /// <summary>
    /// The worktree, else the project, a hook event is about: by id first, otherwise the innermost one whose
    /// folder holds <paramref name="cwd"/> (the agent may run in a subfolder).
    /// </summary>
    public static (WorktreeModel? Worktree, ProjectModel? Project) ResolveTarget(
        string? worktreeId,
        string? projectId,
        string? cwd,
        IEnumerable<WorktreeModel> worktrees,
        IEnumerable<ProjectModel> projects)
    {
        var worktree = worktrees.FirstOrDefault(w => !string.IsNullOrWhiteSpace(worktreeId) && string.Equals(w.Id, worktreeId.Trim(), StringComparison.OrdinalIgnoreCase)) ??
                       worktrees.Where(w => WorkspacePath.IsSameOrUnder(cwd, w.Path)).MaxBy(w => WorkspacePath.Normalize(w.Path).Length);
        if (worktree is not null)
        {
            return (worktree, null);
        }

        var project = projects.FirstOrDefault(p => !string.IsNullOrWhiteSpace(projectId) && string.Equals(p.Id, projectId.Trim(), StringComparison.OrdinalIgnoreCase)) ??
                      projects.Where(p => WorkspacePath.IsSameOrUnder(cwd, p.RootPath)).MaxBy(p => WorkspacePath.Normalize(p.RootPath).Length);
        return (null, project);
    }

    /// <summary>
    /// "Ended by the user" sticks until the agent works again; a late stop/notification from the ended run
    /// must not clear it.
    /// </summary>
    private static bool NextEnded(string evt, bool current) => evt switch
    {
        SessionEndEvent or "exit" => true,
        SessionStartEvent or "prompt_submit" or "user_prompt_submit" or "running" => false,
        _ => current
    };

    private static string? Keep(bool isStart, string? value) =>
        isStart || string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
