using System.Globalization;
using System.Text.RegularExpressions;

namespace Pylon.Core.Automation;

public enum AutomationScheduleKind
{
    /// <summary>Only when the user runs it.</summary>
    Manual,
    /// <summary>Every so many minutes or hours.</summary>
    Interval,
    /// <summary>At a time of day, on the listed days of the week.</summary>
    TimeOfDay
}

/// <summary>
/// When a bot automation runs, as written in its file: <c>manual</c>, <c>every 30m</c>, <c>every 2h</c>,
/// <c>daily 09:00</c>, <c>weekdays 09:00</c>, <c>weekends 10:00</c> or <c>mon,wed,fri 18:30</c>.
/// </summary>
public sealed partial class AutomationSchedule
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);

    private static readonly DayOfWeek[] AllDays = Enum.GetValues<DayOfWeek>();
    private static readonly DayOfWeek[] Weekdays =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
    private static readonly DayOfWeek[] Weekends = [DayOfWeek.Saturday, DayOfWeek.Sunday];
    private static readonly Dictionary<string, DayOfWeek> DayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sun"] = DayOfWeek.Sunday, ["mon"] = DayOfWeek.Monday, ["tue"] = DayOfWeek.Tuesday, ["wed"] = DayOfWeek.Wednesday,
        ["thu"] = DayOfWeek.Thursday, ["fri"] = DayOfWeek.Friday, ["sat"] = DayOfWeek.Saturday
    };
    private static readonly string[] KoreanDays = ["일", "월", "화", "수", "목", "금", "토"];

    public AutomationScheduleKind Kind { get; }
    public TimeSpan Interval { get; }
    public TimeOnly At { get; }
    public IReadOnlyList<DayOfWeek> Days { get; }

    private AutomationSchedule(AutomationScheduleKind kind, TimeSpan interval, TimeOnly at, IReadOnlyList<DayOfWeek> days)
    {
        Kind = kind;
        Interval = interval;
        At = at;
        Days = days;
    }

    public static AutomationSchedule Manual { get; } = new(AutomationScheduleKind.Manual, TimeSpan.Zero, default, []);

    [GeneratedRegex(@"^every\s+(\d{1,4})\s*(m|min|h)$", RegexOptions.IgnoreCase)]
    private static partial Regex IntervalRegex();

    [GeneratedRegex(@"^([a-z,\s]+?)\s+(\d{1,2}):(\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeOfDayRegex();

    public static bool TryParse(string? text, out AutomationSchedule schedule, out string error)
    {
        schedule = Manual;
        error = string.Empty;
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0 || value.Equals("manual", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IntervalRegex().Match(value) is { Success: true } every)
        {
            var amount = int.Parse(every.Groups[1].Value, CultureInfo.InvariantCulture);
            var interval = every.Groups[2].Value.StartsWith('h') || every.Groups[2].Value.StartsWith('H')
                ? TimeSpan.FromHours(amount)
                : TimeSpan.FromMinutes(amount);
            if (interval < MinInterval)
            {
                error = $"간격은 {MinInterval.TotalMinutes:0}분 이상이어야 합니다.";
                return false;
            }

            schedule = new AutomationSchedule(AutomationScheduleKind.Interval, interval, default, []);
            return true;
        }

        if (TimeOfDayRegex().Match(value) is { Success: true } timed)
        {
            var hour = int.Parse(timed.Groups[2].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(timed.Groups[3].Value, CultureInfo.InvariantCulture);
            if (hour > 23 || minute > 59)
            {
                error = "시각은 00:00부터 23:59 사이여야 합니다.";
                return false;
            }

            var days = ParseDays(timed.Groups[1].Value);
            if (days is null)
            {
                error = "요일은 daily, weekdays, weekends 또는 mon,tue,wed,thu,fri,sat,sun 으로 적습니다.";
                return false;
            }

            schedule = new AutomationSchedule(AutomationScheduleKind.TimeOfDay, TimeSpan.Zero, new TimeOnly(hour, minute), days);
            return true;
        }

        error = "일정은 manual, every 30m, every 2h, daily 09:00, weekdays 09:00, mon,wed,fri 18:30 중 하나의 꼴로 적습니다.";
        return false;
    }

    private static IReadOnlyList<DayOfWeek>? ParseDays(string text)
    {
        var word = text.Trim().ToLowerInvariant();
        switch (word)
        {
            case "daily": return AllDays;
            case "weekdays": return Weekdays;
            case "weekends": return Weekends;
        }

        var days = new SortedSet<DayOfWeek>();
        foreach (var part in word.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!DayNames.TryGetValue(part, out var day))
            {
                return null;
            }

            days.Add(day);
        }

        return days.Count == 0 ? null : days.ToList();
    }

    /// <summary>
    /// The first time it is due after <paramref name="after"/> (its last run, or when it was switched on).
    /// A time that already passed while Pylon was closed is still "due": it runs once when Pylon is back,
    /// then the next one is counted from that run. Null for a manual schedule.
    /// </summary>
    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        switch (Kind)
        {
            case AutomationScheduleKind.Interval:
                return after + Interval;

            case AutomationScheduleKind.TimeOfDay:
                var local = after.ToLocalTime();
                for (var offset = 0; offset <= 7; offset++)
                {
                    var day = local.Date.AddDays(offset);
                    if (!Days.Contains(day.DayOfWeek))
                    {
                        continue;
                    }

                    var at = day + At.ToTimeSpan();
                    var candidate = new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at));
                    if (candidate > after)
                    {
                        return candidate;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// The latest scheduled occurrence strictly before <paramref name="before"/>. Null for a manual schedule.
    /// </summary>
    public DateTimeOffset? PreviousBefore(DateTimeOffset before)
    {
        switch (Kind)
        {
            case AutomationScheduleKind.Interval:
                return before - Interval;

            case AutomationScheduleKind.TimeOfDay:
                var local = before.ToLocalTime();
                for (var offset = 0; offset <= 7; offset++)
                {
                    var day = local.Date.AddDays(-offset);
                    if (!Days.Contains(day.DayOfWeek))
                    {
                        continue;
                    }

                    var at = day + At.ToTimeSpan();
                    var candidate = new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at));
                    if (candidate < before)
                    {
                        return candidate;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>The schedule as it is written in the file (what <see cref="TryParse"/> reads back), e.g. "weekdays 09:00".</summary>
    public string ToText()
    {
        switch (Kind)
        {
            case AutomationScheduleKind.Interval:
                return Interval.TotalMinutes % 60 == 0 ? $"every {Interval.TotalHours:0}h" : $"every {Interval.TotalMinutes:0}m";

            case AutomationScheduleKind.TimeOfDay:
                var time = At.ToString("HH:mm", CultureInfo.InvariantCulture);
                if (Days.Count == 7) return $"daily {time}";
                if (Days.SequenceEqual(Weekdays)) return $"weekdays {time}";
                if (Days.Count == 2 && Days.Contains(DayOfWeek.Saturday) && Days.Contains(DayOfWeek.Sunday)) return $"weekends {time}";
                return $"{string.Join(",", Days.Select(d => DayNames.First(n => n.Value == d).Key))} {time}";

            default:
                return "manual";
        }
    }

    /// <summary>The schedule in words for the user, e.g. "매일 09:00", "30분마다".</summary>
    public string Describe()
    {
        switch (Kind)
        {
            case AutomationScheduleKind.Interval:
                return Interval.TotalMinutes % 60 == 0 ? $"{Interval.TotalHours:0}시간마다" : $"{Interval.TotalMinutes:0}분마다";

            case AutomationScheduleKind.TimeOfDay:
                var time = At.ToString("HH:mm", CultureInfo.InvariantCulture);
                if (Days.Count == 7) return $"매일 {time}";
                if (Days.SequenceEqual(Weekdays)) return $"평일 {time}";
                if (Days.Count == 2 && Days.Contains(DayOfWeek.Saturday) && Days.Contains(DayOfWeek.Sunday)) return $"주말 {time}";
                return $"{string.Join("·", Days.Select(d => KoreanDays[(int)d]))} {time}";

            default:
                return "직접 실행할 때만";
        }
    }
}
