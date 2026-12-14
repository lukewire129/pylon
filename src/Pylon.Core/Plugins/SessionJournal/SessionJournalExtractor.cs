namespace Pylon.Core.Plugins.SessionJournal;

/// <summary>
/// Builds yesterday's briefing from hook tracking records.
/// "Yesterday" is the calendar day before <c>now</c> in the given time zone, not the UTC date.
/// A session counts when a hook fell on that day, or when it was still running or waiting
/// at the start of that day. The briefing state is done, unfinished, or waiting.
/// </summary>
public static class SessionJournalExtractor
{
    public readonly record struct YesterdayWindow(DateOnly Day, DateTimeOffset Start, DateTimeOffset End, string TimeZoneId);

    public static YesterdayWindow WindowFor(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var yesterday = today.AddDays(-1);
        return new YesterdayWindow(yesterday, AtLocalMidnight(yesterday, zone), AtLocalMidnight(today, zone), zone.Id);
    }

    public static SessionJournalSummary Extract(
        IEnumerable<HookTrackingRecord> records,
        DateTimeOffset now,
        TimeZoneInfo zone,
        IReadOnlyList<SessionJournalQuota>? quotas = null)
    {
        var window = WindowFor(now, zone);
        var sessions = new List<SessionJournalSession>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in records.GroupBy(r => r.SessionKey, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(group.Key))
            {
                continue;
            }

            if (TrySummarize(group.Key, group, window, out var session) && usedIds.Add(session.Id))
            {
                sessions.Add(session);
            }
        }

        var ordered = sessions
            .OrderBy(s => Rank(s.State))
            .ThenByDescending(s => s.LastActivityAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
        var truncated = ordered.Count > SessionJournalSchema.MaxSessions;
        if (truncated)
        {
            ordered = ordered.Take(SessionJournalSchema.MaxSessions).ToList();
        }

        var counts = new SessionJournalCounts(
            ordered.Count(s => s.State == SessionJournalSchema.Done),
            ordered.Count(s => s.State == SessionJournalSchema.Unfinished),
            ordered.Count(s => s.State == SessionJournalSchema.Waiting));

        return new SessionJournalSummary(
            SessionJournalSchema.Version,
            now,
            window.Day.ToString("yyyy-MM-dd"),
            window.TimeZoneId,
            truncated,
            counts,
            ordered,
            quotas ?? []);
    }

    private static bool TrySummarize(
        string sessionKey,
        IEnumerable<HookTrackingRecord> group,
        YesterdayWindow window,
        out SessionJournalSession session)
    {
        session = null!;
        var ordered = group
            .Select((record, index) => (record, index))
            .OrderBy(x => x.record.At)
            .ThenBy(x => x.index)
            .Select(x => x.record)
            .ToList();
        if (ordered.Count == 0)
        {
            return false;
        }

        HookTrackingRecord? prior = null;
        var duringYesterday = new List<HookTrackingRecord>();
        foreach (var record in ordered)
        {
            if (record.At < window.Start)
            {
                prior = record;
            }
            else if (record.At < window.End)
            {
                duringYesterday.Add(record);
            }
        }

        var stillOpen = prior is not null && prior.Status is SessionJournalSchema.StatusRunning or SessionJournalSchema.StatusWaiting;
        if (duringYesterday.Count == 0 && !stillOpen)
        {
            return false;
        }

        // Quitting a session that was already finished, with no new turn, is not yesterday's work.
        if (!stillOpen && duringYesterday.All(r => r.Status == SessionJournalSchema.StatusIdle)
            && duringYesterday.All(r => r.Event != "session_start"))
        {
            return false;
        }

        var relevant = new List<HookTrackingRecord>(duringYesterday.Count + 1);
        if (stillOpen)
        {
            relevant.Add(prior!);
        }

        relevant.AddRange(duringYesterday);

        string? state = null;
        var status = SessionJournalSchema.StatusIdle;
        DateTimeOffset? completedAt = null;
        foreach (var record in relevant)
        {
            switch (record.Status)
            {
                case SessionJournalSchema.StatusCompleted:
                    state = SessionJournalSchema.Done;
                    status = record.Status;
                    completedAt = record.At;
                    break;
                case SessionJournalSchema.StatusWaiting:
                    state = SessionJournalSchema.Waiting;
                    status = record.Status;
                    completedAt = null;
                    break;
                case SessionJournalSchema.StatusRunning:
                case SessionJournalSchema.StatusFailed:
                    state = SessionJournalSchema.Unfinished;
                    status = record.Status;
                    completedAt = null;
                    break;
                default:
                    // session_start / session_end. Quitting does not erase a turn that already finished or a question still open.
                    if (state is null)
                    {
                        state = SessionJournalSchema.Unfinished;
                        status = SessionJournalSchema.StatusIdle;
                    }

                    break;
            }
        }

        if (state is null)
        {
            return false;
        }

        var latest = relevant[^1];
        var summary = "";
        foreach (var record in relevant)
        {
            if (!string.IsNullOrWhiteSpace(record.Summary))
            {
                summary = record.Summary;
            }
        }

        // First hook of this session, including one that started before yesterday.
        var startedAt = ordered[0].At;

        if (string.IsNullOrWhiteSpace(latest.WorktreeId) && string.IsNullOrWhiteSpace(latest.ProjectId))
        {
            return false;
        }

        var id = HookTracking.SanitizeId(sessionKey);
        if (id.Length == 0)
        {
            return false;
        }

        session = new SessionJournalSession(
            id,
            latest.SessionId,
            latest.WorktreeId,
            latest.ProjectId,
            string.IsNullOrWhiteSpace(latest.PlaceName) ? "(이름 없음)" : latest.PlaceName,
            latest.ProjectName ?? "",
            latest.Agent ?? "",
            state,
            status,
            summary,
            startedAt,
            latest.At,
            completedAt);
        return true;
    }

    private static int Rank(string state) => state switch
    {
        SessionJournalSchema.Waiting => 0,
        SessionJournalSchema.Unfinished => 1,
        _ => 2
    };

    private static DateTimeOffset AtLocalMidnight(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
