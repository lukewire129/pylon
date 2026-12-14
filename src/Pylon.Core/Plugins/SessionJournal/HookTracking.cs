using Pylon.Core.Domain;

namespace Pylon.Core.Plugins.SessionJournal;

/// <summary>
/// One agent hook after Pylon applied it. This is the journal's source data.
/// It lives in the core's own folder, never in the plugin data folder, and it does not carry
/// transcript paths or credentials.
/// </summary>
public sealed record HookTrackingRecord(
    string SessionKey,
    string? SessionId,
    string? WorktreeId,
    string? ProjectId,
    string PlaceName,
    string ProjectName,
    string Agent,
    string Event,
    string Status,
    string Summary,
    DateTimeOffset At);

public static class HookTracking
{
    public static HookTrackingRecord? FromWorktree(WorktreeModel worktree, string? projectName, AgentHookFacts facts)
    {
        var sessionId = First(facts.SessionId, worktree.RunSessionId);
        return Create(
            sessionId,
            worktree.Id,
            worktree.ProjectId,
            worktree.Name,
            projectName,
            facts.Agent ?? worktree.RunAgentType,
            facts.Event,
            worktree.RunStatus,
            First(facts.Summary, worktree.RunSummary),
            facts.At);
    }

    public static HookTrackingRecord? FromProject(ProjectModel project, AgentHookFacts facts)
    {
        var sessionId = First(facts.SessionId, project.RunSessionId);
        return Create(
            sessionId,
            worktreeId: null,
            project.Id,
            project.Name,
            project.Name,
            facts.Agent ?? project.RunAgentType,
            facts.Event,
            project.RunStatus,
            facts.Summary,
            facts.At);
    }

    public static string SessionKey(string? sessionId, string? worktreeId, string? projectId)
    {
        var raw = !string.IsNullOrWhiteSpace(sessionId) ? "s:" + sessionId.Trim()
            : !string.IsNullOrWhiteSpace(worktreeId) ? "w:" + worktreeId.Trim()
            : !string.IsNullOrWhiteSpace(projectId) ? "p:" + projectId.Trim()
            : "";
        return SanitizeId(raw);
    }

    /// <summary>Card ids are looked up as text. Slashes would look like a path and are rejected by the schema.</summary>
    public static string SanitizeId(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return "";
        }

        var chars = new char[key.Length];
        for (var i = 0; i < key.Length; i++)
        {
            var ch = key[i];
            chars[i] = ch is '/' or '\\' || char.IsControl(ch) ? '_' : ch;
        }

        var text = new string(chars).Replace("..", "_", StringComparison.Ordinal);
        return text.Length <= 180 ? text : text[..180];
    }

    public static string StatusName(WorktreeRunStatus status) => status switch
    {
        WorktreeRunStatus.Completed => SessionJournalSchema.StatusCompleted,
        WorktreeRunStatus.Failed => SessionJournalSchema.StatusFailed,
        WorktreeRunStatus.Running => SessionJournalSchema.StatusRunning,
        WorktreeRunStatus.Waiting => SessionJournalSchema.StatusWaiting,
        _ => SessionJournalSchema.StatusIdle
    };

    private static HookTrackingRecord? Create(
        string? sessionId,
        string? worktreeId,
        string? projectId,
        string placeName,
        string? projectName,
        AgentType? agent,
        string? evt,
        WorktreeRunStatus status,
        string? summary,
        DateTimeOffset at)
    {
        var key = SessionKey(sessionId, worktreeId, projectId);
        if (key.Length == 0 || at == default)
        {
            return null;
        }

        var place = string.IsNullOrWhiteSpace(placeName) ? "(이름 없음)" : Clip(placeName.Trim(), 120);
        return new HookTrackingRecord(
            key,
            NullIfBlank(sessionId),
            NullIfBlank(worktreeId),
            NullIfBlank(projectId),
            place,
            Clip((projectName ?? "").Trim(), 120),
            agent is { } known ? AgentTypeMetadata.ToBadgeText(known) : "",
            (evt ?? "").Trim(),
            StatusName(status),
            ClipSummary(summary),
            at);
    }

    public static string ClipSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return "";
        }

        var trimmed = summary.Trim().Replace("\0", "", StringComparison.Ordinal);
        if (trimmed.Length <= SessionJournalSchema.MaxSummaryChars)
        {
            return trimmed;
        }

        return trimmed[..SessionJournalSchema.MaxSummaryChars].TrimEnd() + "…";
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private static string? First(string? preferred, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            return preferred.Trim();
        }

        return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
