namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// Week bounds, burn pace, and quota-window projection. Pure functions: no files, no network.
/// A missing input stays missing. This does not invent a price or a limit the core does not already have.
/// </summary>
public static class UsageLedgerWeek
{
    public const int Days = 7;

    // The two marks are for the few places that stand out. Many places pass either test on its own
    // every week: usage is heavy-tailed, and an agent re-reads its cache on every turn. So each
    // mark also needs a real share of the week.
    public const int MinPlacesForSpike = 5;
    public const int SpikeMultiple = 3;
    public const long SpikeMinCount = 100_000;
    public const long CacheHeavyMinCount = 1_000_000;
    public const int CacheHeavyPercent = 98;
    public const int StandoutSharePercent = 20;
    public static readonly TimeSpan FiveHourWindow = TimeSpan.FromHours(5);
    public static readonly TimeSpan SevenDayWindow = TimeSpan.FromDays(7);

    /// <summary>Local Monday 00:00 of the week that contains <paramref name="now"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var daysFromMonday = ((int)local.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var monday = DateTime.SpecifyKind(local.Date.AddDays(-daysFromMonday), DateTimeKind.Unspecified);
        return new DateTimeOffset(monday, zone.GetUtcOffset(monday));
    }

    public static string[] WeekDates(DateTimeOffset now, TimeZoneInfo zone)
    {
        var monday = TimeZoneInfo.ConvertTime(WeekStart(now, zone), zone).Date;
        var dates = new string[Days];
        for (var i = 0; i < Days; i++)
        {
            dates[i] = monday.AddDays(i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        return dates;
    }

    /// <summary>0 is Monday. Null when <paramref name="at"/> is outside the week of <paramref name="now"/>.</summary>
    public static int? DayIndex(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var monday = TimeZoneInfo.ConvertTime(WeekStart(now, zone), zone).Date;
        var delta = (TimeZoneInfo.ConvertTime(at, zone).Date - monday).Days;
        return delta is >= 0 and < Days ? delta : null;
    }

    public static bool IsBeforeWeek(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var monday = TimeZoneInfo.ConvertTime(WeekStart(now, zone), zone).Date;
        return TimeZoneInfo.ConvertTime(at, zone).Date < monday;
    }

    /// <summary>
    /// Counts per hour since Monday. Null when the week has barely started or nothing was timed:
    /// a rate from a few minutes, or from counts we could not place on a day, would be a guess.
    /// </summary>
    public static long? CountsPerHour(long timedCount, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (timedCount <= 0)
        {
            return null;
        }

        var elapsed = now - WeekStart(now, zone);
        if (elapsed < TimeSpan.FromHours(1))
        {
            return null;
        }

        return (long)Math.Round(timedCount / elapsed.TotalHours);
    }

    /// <summary>
    /// When the published percent would hit 100, using only the percent and the reset time the core already has.
    /// Null when either is missing, the window already ended, or the projection passes the reset
    /// (that next window is not this card's to invent). The bool is true only when the projection
    /// lands on or before the reset.
    /// </summary>
    public static (DateTimeOffset? At, bool Exhausts) Project(
        double? percent,
        DateTimeOffset? resetsAt,
        TimeSpan window,
        DateTimeOffset now)
    {
        if (percent is null || resetsAt is null || percent < 0 || percent > 100)
        {
            return (null, false);
        }

        if (percent >= 100)
        {
            return (now, true);
        }

        if (percent == 0)
        {
            return (null, false);
        }

        var remaining = resetsAt.Value - now;
        if (remaining <= TimeSpan.Zero || remaining > window)
        {
            return (null, false);
        }

        var elapsed = window - remaining;
        if (elapsed < TimeSpan.FromMinutes(1) || elapsed.Ticks <= 0)
        {
            return (null, false);
        }

        var ratePerTick = percent.Value / elapsed.Ticks;
        if (ratePerTick <= 0)
        {
            return (null, false);
        }

        var ticksLeft = (100.0 - percent.Value) / ratePerTick;
        if (double.IsNaN(ticksLeft) || double.IsInfinity(ticksLeft) || ticksLeft < 0)
        {
            return (null, false);
        }

        var at = now + TimeSpan.FromTicks((long)Math.Round(ticksLeft));
        if (at > resetsAt.Value)
        {
            return (null, false);
        }

        return (at, true);
    }

    public static long Median(IReadOnlyList<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(value => value).ToArray();
        var mid = sorted.Length / 2;
        if (sorted.Length % 2 == 1)
        {
            return sorted[mid];
        }

        return (sorted[mid - 1] + sorted[mid]) / 2;
    }

    /// <summary>
    /// A place is a spike only when there are enough registered places to form a median, and it is
    /// large in absolute counts, at least <see cref="SpikeMultiple"/> times that median, and at
    /// least <see cref="StandoutSharePercent"/> percent of everything counted this week. Usage is
    /// heavy-tailed, so some place is always several times the median: the multiple alone marks
    /// about one place in five. Fewer places means the comparison is unavailable, not that nothing spiked.
    /// </summary>
    public static bool IsSpike(long total, long median, int comparedCount, long weekTotal) =>
        comparedCount >= MinPlacesForSpike &&
        median > 0 &&
        total >= SpikeMinCount &&
        total >= (decimal)median * SpikeMultiple &&
        HasShare(total, weekTotal);

    /// <summary>
    /// Cache re-read is heavy when it is at least <see cref="CacheHeavyPercent"/> percent of
    /// everything the place sent as input (new input, cache writes, and cache reads) and at least
    /// <see cref="StandoutSharePercent"/> percent of the week's cache reads. New input alone is the
    /// wrong base: some agents report it without the cached part, and then any session passes.
    /// A place whose transcripts carry no cache count is never marked.
    /// </summary>
    public static bool IsCacheHeavy(long inputCount, long? cacheCreateCount, long? cacheReadCount, long? weekCacheReadCount)
    {
        if (cacheReadCount is not { } read || weekCacheReadCount is not { } week || read < CacheHeavyMinCount)
        {
            return false;
        }

        var sent = (decimal)inputCount + (cacheCreateCount ?? 0) + read;
        return read * 100m >= sent * CacheHeavyPercent && HasShare(read, week);
    }

    private static bool HasShare(long part, long whole) =>
        whole > 0 && part * 100m >= (decimal)whole * StandoutSharePercent;
}
