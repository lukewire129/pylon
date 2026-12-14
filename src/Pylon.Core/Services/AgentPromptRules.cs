using Pylon.Core.Domain;

namespace Pylon.Core.Services;

/// <summary>
/// Lifecycle status and wait-state rules for <c>pylon agent prompt</c>.
/// </summary>
public static class AgentPromptRules
{
    public const string Idle = "idle";
    public const string Working = "working";
    public const string Blocked = "blocked";
    public const string Done = "done";
    public const string Unknown = "unknown";

    public const int DefaultActivityGateMs = 5_000;
    public const int DefaultQuietMs = 5_000;
    public const int DefaultTimeoutMs = 300_000;

    public static readonly IReadOnlyList<string> ValidStatuses = [Idle, Working, Blocked, Done, Unknown];
    public static readonly IReadOnlyList<string> DefaultUntilStatuses = [Idle, Done, Blocked];

    public static bool TryNormalizeStatus(string? raw, out string normalized)
    {
        normalized = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is Idle or Working or Blocked or Done or Unknown)
        {
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    public static string FromRunStatus(WorktreeRunStatus status) => status switch
    {
        WorktreeRunStatus.Running => Working,
        WorktreeRunStatus.Waiting => Blocked,
        WorktreeRunStatus.Completed => Done,
        WorktreeRunStatus.Failed => Done,
        _ => Idle
    };

    /// <summary>
    /// Parses a timeout value in milliseconds (bare integer or <c>ms</c> suffix) or seconds (<c>s</c> suffix).
    /// </summary>
    public static bool TryParseTimeoutMs(string? raw, out int timeoutMs)
    {
        timeoutMs = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim().ToLowerInvariant();
        if (text.EndsWith("ms", StringComparison.Ordinal))
        {
            return int.TryParse(text[..^2].Trim(), out timeoutMs) && timeoutMs > 0;
        }

        if (text.EndsWith('s'))
        {
            if (int.TryParse(text[..^1].Trim(), out var sec) && sec > 0 && sec <= int.MaxValue / 1000)
            {
                timeoutMs = sec * 1000;
                return true;
            }

            return false;
        }

        return int.TryParse(text, out timeoutMs) && timeoutMs > 0;
    }

    /// <summary>
    /// Resolves the effective lifecycle status for a single poll tick after a prompt is submitted.
    /// When the session has hook-backed status, it is trusted unless new output arrived while the hook
    /// still reports a pre-submission settled state. Without hooks, terminal quiet time classifies idle vs working.
    /// </summary>
    public static string ResolveEffectiveStatus(
        string? reportedStatus,
        long idleMs,
        long currentOutputSeq,
        long beforeOutputSeq,
        int quietMs)
    {
        if (TryNormalizeStatus(reportedStatus, out var known) && known != Unknown)
        {
            if (known is Working or Blocked)
            {
                return known;
            }

            // If new output is actively streaming before a hook transitions to Running, treat as working.
            if (currentOutputSeq > beforeOutputSeq && idleMs < quietMs)
            {
                return Working;
            }

            return known;
        }

        return idleMs >= quietMs ? Idle : Working;
    }

    public enum WaitTickKind
    {
        Continue,
        Matched,
        Stalled,
        Timeout
    }

    public sealed record WaitTickResult(WaitTickKind Kind, string? Status, bool ActivityObserved);

    /// <summary>
    /// Evaluates one poll tick of <c>pylon agent prompt --wait</c>.
    /// When the agent was not already working before submission, requires observing working/blocked or new
    /// terminal output within <paramref name="activityGateMs"/> before matching a settled target status.
    /// </summary>
    public static WaitTickResult EvaluateWaitTick(
        bool startedWorking,
        bool activityAlreadyObserved,
        string? reportedStatus,
        long idleMs,
        long currentOutputSeq,
        long beforeOutputSeq,
        IReadOnlyCollection<string> untilTargets,
        long elapsedMs,
        int timeoutMs,
        int activityGateMs = DefaultActivityGateMs,
        int quietMs = DefaultQuietMs)
    {
        if (elapsedMs >= timeoutMs)
        {
            return new WaitTickResult(WaitTickKind.Timeout, null, activityAlreadyObserved);
        }

        var normalizedReported = TryNormalizeStatus(reportedStatus, out var r) ? r : null;
        var activityObserved = activityAlreadyObserved
            || startedWorking
            || normalizedReported is Working or Blocked
            || currentOutputSeq > beforeOutputSeq;

        if (!activityObserved)
        {
            return elapsedMs >= activityGateMs
                ? new WaitTickResult(WaitTickKind.Stalled, normalizedReported ?? Unknown, false)
                : new WaitTickResult(WaitTickKind.Continue, normalizedReported, false);
        }

        var effective = ResolveEffectiveStatus(normalizedReported, idleMs, currentOutputSeq, beforeOutputSeq, quietMs);
        if (untilTargets.Contains(effective, StringComparer.OrdinalIgnoreCase))
        {
            return new WaitTickResult(WaitTickKind.Matched, effective, true);
        }

        return new WaitTickResult(WaitTickKind.Continue, effective, true);
    }
}
