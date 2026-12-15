using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// Wire format of the usage-ledger summary. Version 2 is the only format the core will write:
/// one row per work place (a registered project or worktree), each with a capped list of its sessions.
/// The document is usage numbers, short labels, and quota percents the core already had.
/// It has no credential, no transcript path, and no raw provider response.
/// Estimated cost is always unavailable: a price table would be a guess, and this card does not ask a billing API.
/// </summary>
public static class UsageLedgerSchema
{
    public const int Version = 2;
    public const int MaxPlaces = 20;
    public const int MaxSessionsPerPlace = 10;
    public const int MaxPlaceChars = 80;
    public const long MaxFileBytes = 1024 * 1024;
    public const string UnknownPlace = "알 수 없는 작업";

    private static readonly string[] Agents = ["claude", "codex", "agy", "grok"];
    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SafePlan = new("^[A-Za-z0-9 ._-]{1,40}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Parentheses are in real Windows ids, such as "Central Standard Time (Mexico)".
    private static readonly Regex SafeZone = new("^[A-Za-z0-9 _+./()-]{1,80}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> RootFields = new(StringComparer.Ordinal)
    {
        "version", "generatedAt", "timeZoneId", "weekStart", "truncated", "usageAvailable", "costAvailable",
        "totals", "pace", "spike", "cache", "days", "quotas", "places"
    };

    private static readonly HashSet<string> TotalFields = new(StringComparer.Ordinal)
    {
        "inputCount", "outputCount", "cacheReadCount", "cacheCreateCount",
        "totalCount", "turnCount", "sessionCount", "placeCount", "untimedCount"
    };

    private static readonly HashSet<string> PaceFields = new(StringComparer.Ordinal) { "available", "countsPerHour" };
    private static readonly HashSet<string> SpikeFields = new(StringComparer.Ordinal) { "available", "medianCount", "comparedCount" };
    private static readonly HashSet<string> CacheFields = new(StringComparer.Ordinal) { "readCount" };
    private static readonly HashSet<string> DayFields = new(StringComparer.Ordinal) { "date", "inputCount", "outputCount", "totalCount" };

    private static readonly HashSet<string> QuotaFields = new(StringComparer.Ordinal)
    {
        "agent", "fiveHourPercent", "sevenDayPercent", "fiveHourResetsAt", "sevenDayResetsAt", "planName",
        "fiveHourDepletesAt", "sevenDayDepletesAt", "fiveHourExhausts", "sevenDayExhausts"
    };

    private static readonly HashSet<string> PlaceFields = new(StringComparer.Ordinal)
    {
        "id", "place", "agents", "inputCount", "outputCount", "cacheReadCount", "cacheCreateCount",
        "totalCount", "turnCount", "sessionCount", "dayCounts", "spike", "cacheHeavy", "lastAt", "sessions"
    };

    private static readonly HashSet<string> SessionFields = new(StringComparer.Ordinal)
    {
        "agent", "inputCount", "outputCount", "cacheReadCount", "cacheCreateCount",
        "totalCount", "turnCount", "subagentCount", "lastAt"
    };

    public static string Serialize(UsageLedgerSummary summary) => JsonSerializer.Serialize(summary, JsonOptions);

    public static bool IsId(string? id)
    {
        if (id is null || id.Length != 23 || !id.StartsWith("ul_", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 3; i < id.Length; i++)
        {
            var ch = id[i];
            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsPlaceId(string? id) => id is not null && SafeId.IsMatch(id);

    public static UsageLedgerBuilt Build(
        UsageLedgerFacts facts,
        IReadOnlyList<UsageLedgerQuota>? quotas,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var dates = UsageLedgerWeek.WeekDates(now, zone);
        var rows = facts.UsageAvailable ? Normalize(facts.Sessions ?? []) : [];
        var groups = Group(rows);
        // Only registered places are compared with each other. The unmatched row is a remainder, not a work.
        var compared = groups.Where(group => group.Id is not null).Select(group => group.Total).ToList();
        var median = compared.Count >= UsageLedgerWeek.MinPlacesForSpike ? UsageLedgerWeek.Median(compared) : 0;
        var basis = new Basis(
            compared.Count,
            median > 0 ? median : null,
            rows.Sum(row => row.Total),
            KnownSum(rows, row => row.Source.CacheReadCount));
        var totals = Sum(rows, groups.Count, facts.UsageAvailable);
        var days = SumDays(rows, dates, facts.UsageAvailable);
        var truncated = facts.Truncated || groups.Count > MaxPlaces;
        var shown = groups.Count > MaxPlaces ? groups.Take(MaxPlaces).ToList() : groups;
        var quotaRows = NormalizeQuotas(quotas, now);
        var summary = Compose(now, zone, dates, truncated, facts.UsageAvailable, totals, days, basis, quotaRows, shown);
        var json = Serialize(summary);
        while (shown.Count > 0 && Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            shown.RemoveAt(shown.Count - 1);
            truncated = true;
            summary = Compose(now, zone, dates, true, facts.UsageAvailable, totals, days, basis, quotaRows, shown);
            json = Serialize(summary);
        }

        var index = shown
            .Where(group => group.Id is not null)
            .Select(group => new UsageLedgerIndexEntry(group.Id!, group.ProjectId!, group.WorktreeId))
            .ToList();
        return new UsageLedgerBuilt(summary, index);
    }

    public static bool TryValidate(string json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
        {
            error = "Summary is empty or larger than the allowed size.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = "Summary is not JSON: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ContainsSecretName(root) || !HasOnly(root, RootFields, out error))
            {
                error ??= "Summary root must be an object.";
                return false;
            }

            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
            {
                error = "Summary version must be " + Version + ".";
                return false;
            }

            if (!TryReadTimestamp(root, "generatedAt", required: true, out var generatedAt, out error) || generatedAt is null)
            {
                return false;
            }

            if (!TryReadText(root, "timeZoneId", 80, out var zoneId, out error) || zoneId is null || !SafeZone.IsMatch(zoneId) || zoneId.Contains("..", StringComparison.Ordinal))
            {
                error ??= "timeZoneId is not a time zone id.";
                return false;
            }

            TimeZoneInfo zone;
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            }
            catch (TimeZoneNotFoundException)
            {
                error = "timeZoneId is not a time zone on this machine.";
                return false;
            }
            catch (InvalidTimeZoneException)
            {
                error = "timeZoneId is not a time zone on this machine.";
                return false;
            }

            var dates = UsageLedgerWeek.WeekDates(generatedAt.Value, zone);
            if (!TryReadText(root, "weekStart", 10, out var weekStart, out error) || weekStart != dates[0])
            {
                error ??= "weekStart does not match generatedAt.";
                return false;
            }

            if (!TryBool(root, "truncated", out var truncated, out error) ||
                !TryBool(root, "usageAvailable", out var usageAvailable, out error) ||
                !TryBool(root, "costAvailable", out var costAvailable, out error))
            {
                return false;
            }

            if (costAvailable)
            {
                error = "Estimated cost is not available.";
                return false;
            }

            if (!TryReadTotals(root, out var totals, out error) ||
                !TryReadPace(root, totals, generatedAt.Value, zone, out error) ||
                !TryReadSpike(root, totals.PlaceCount, out var spike, out error) ||
                !TryReadCache(root, out var weekCacheRead, out error) ||
                !TryReadDays(root, dates, totals, out var dayTotals, out error) ||
                !TryReadQuotas(root, generatedAt.Value, out error) ||
                !TryReadPlaces(root, totals, truncated, usageAvailable, spike, weekCacheRead, dayTotals, out error))
            {
                return false;
            }

            if (!usageAvailable && (totals.TotalCount != 0 || totals.SessionCount != 0 || totals.PlaceCount != 0 ||
                                    totals.UntimedCount != 0 || totals.CacheRead is not null || totals.CacheCreate is not null ||
                                    weekCacheRead is not null || spike.ComparedCount != 0))
            {
                error = "Unavailable usage cannot carry counts.";
                return false;
            }

            return LeakyStrings(root, out error);
        }
    }

    /// <summary>Property names only. A place label may still mention ordinary words.</summary>
    public static bool IsSecretName(string name)
    {
        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return compact.Contains("token", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("password", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("authorization", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("apikey", StringComparison.OrdinalIgnoreCase);
    }

    public static string DisplayName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Contains(" · ", StringComparison.Ordinal))
        {
            var parts = trimmed.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Segment)
                .Where(part => part.Length > 0)
                .ToArray();
            trimmed = string.Join(" · ", parts);
        }
        else
        {
            trimmed = Segment(trimmed);
        }

        if (trimmed.Length == 0 || trimmed.Contains('/') || trimmed.Contains('\\') || LeakyText(trimmed))
        {
            return UnknownPlace;
        }

        return trimmed.Length <= MaxPlaceChars ? trimmed : trimmed[..MaxPlaceChars];
    }

    private static string Segment(string value)
    {
        var trimmed = value.Trim().TrimEnd('/', '\\');
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            trimmed = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        }

        return new string(trimmed.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
    }

    private static bool LeakyText(string text) =>
        text.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        text.Contains(".jsonl", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("bearer", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("access_token", StringComparison.OrdinalIgnoreCase) ||
        HasKeyPrefix(text);

    /// <summary>
    /// "sk-" starts an API key only where a word starts. Inside a word it is ordinary text:
    /// a worktree named "task-12" or "desk-app" is not a key and keeps its name on the card.
    /// </summary>
    private static bool HasKeyPrefix(string text)
    {
        var index = 0;
        while ((index = text.IndexOf("sk-", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (index == 0 || !char.IsLetterOrDigit(text[index - 1]))
            {
                return true;
            }

            index += 3;
        }

        return false;
    }

    private sealed record Prepared(UsageLedgerObserved Source, long[] Days, long Untimed, long Total);

    private static List<Prepared> Normalize(IReadOnlyList<UsageLedgerObserved> sessions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<Prepared>();
        foreach (var session in sessions)
        {
            if (!IsId(session.Id) || !Agents.Contains(session.Agent, StringComparer.Ordinal) || !seen.Add(session.Id))
            {
                continue;
            }

            if (session.InputCount < 0 || session.OutputCount < 0 || session.TurnCount < 0 || session.UntimedCount < 0)
            {
                continue;
            }

            var total = session.InputCount + session.OutputCount;
            var days = session.DayCounts is { Length: UsageLedgerWeek.Days } incoming && incoming.All(value => value >= 0) && incoming.Sum() + session.UntimedCount == total
                ? (long[])incoming.Clone()
                : new long[UsageLedgerWeek.Days];
            var untimed = days.Sum() + session.UntimedCount == total ? session.UntimedCount : total;
            if (days.Sum() + untimed != total)
            {
                days = new long[UsageLedgerWeek.Days];
                untimed = total;
            }

            rows.Add(new Prepared(session, days, untimed, total));
        }

        return rows
            .OrderByDescending(row => row.Total)
            .ThenBy(row => row.Source.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>What the two marks are compared against. It covers the whole week, also the places that are not shown.</summary>
    private sealed record Basis(int ComparedCount, long? Median, long WeekTotal, long? WeekCacheRead);

    private sealed class PlaceGroup(string? id, string? projectId, string? worktreeId, string label)
    {
        public string? Id { get; } = id;

        public string? ProjectId { get; } = projectId;

        public string? WorktreeId { get; } = worktreeId;

        public string Label { get; } = label;

        public List<Prepared> Sessions { get; } = [];

        public long Total { get; private set; }

        public void Add(Prepared row)
        {
            Sessions.Add(row);
            Total += row.Total;
        }
    }

    /// <summary>
    /// One group per registered place, and one for everything that matched none. A session whose
    /// place ids the core could not look up again goes to the unmatched group, so a row has an id
    /// exactly when the index can open it. Sessions arrive largest first and stay in that order.
    /// </summary>
    private static List<PlaceGroup> Group(List<Prepared> rows)
    {
        var groups = new Dictionary<string, PlaceGroup>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var source = row.Source;
            var registered = IsPlaceId(source.ProjectId) && (source.WorktreeId is null || IsPlaceId(source.WorktreeId));
            var key = registered ? source.ProjectId + "\n" + source.WorktreeId : "";
            if (!groups.TryGetValue(key, out var group))
            {
                group = registered
                    ? new PlaceGroup(UsageLedgerScan.PlaceIdFor(source.ProjectId!, source.WorktreeId), source.ProjectId, source.WorktreeId, DisplayName(source.Place))
                    : new PlaceGroup(null, null, null, UnknownPlace);
                groups[key] = group;
            }

            group.Add(row);
        }

        return groups.Values
            .OrderByDescending(group => group.Total)
            .ThenBy(group => group.Id ?? "", StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Sum of the counts that were reported. Null when no row reported one.</summary>
    private static long? KnownSum(List<Prepared> rows, Func<Prepared, long?> count)
    {
        long? sum = null;
        foreach (var row in rows)
        {
            if (count(row) is { } value)
            {
                sum = (sum ?? 0) + value;
            }
        }

        return sum;
    }

    private static UsageLedgerTotals Sum(List<Prepared> rows, int placeCount, bool usageAvailable)
    {
        long? cacheRead = !usageAvailable
            ? null
            : rows.All(row => row.Source.CacheReadCount is not null)
                ? rows.Sum(row => row.Source.CacheReadCount ?? 0)
                : null;
        long? cacheCreate = !usageAvailable
            ? null
            : rows.All(row => row.Source.CacheCreateCount is not null)
                ? rows.Sum(row => row.Source.CacheCreateCount ?? 0)
                : null;
        return new UsageLedgerTotals(
            rows.Sum(row => row.Source.InputCount),
            rows.Sum(row => row.Source.OutputCount),
            cacheRead,
            cacheCreate,
            rows.Sum(row => row.Total),
            rows.Sum(row => (long)row.Source.TurnCount),
            rows.Count,
            placeCount,
            rows.Sum(row => row.Untimed));
    }

    private static UsageLedgerDay[] SumDays(List<Prepared> rows, string[] dates, bool usageAvailable)
    {
        var days = new UsageLedgerDay[UsageLedgerWeek.Days];
        for (var i = 0; i < days.Length; i++)
        {
            long input = 0;
            long output = 0;
            if (usageAvailable)
            {
                foreach (var row in rows)
                {
                    var share = row.Days[i];
                    if (share <= 0 || row.Total <= 0)
                    {
                        continue;
                    }

                    var scaledInput = row.Total == 0 ? 0 : row.Source.InputCount * share / row.Total;
                    input += scaledInput;
                    output += share - scaledInput;
                }
            }

            days[i] = new UsageLedgerDay(dates[i], input, output, input + output);
        }

        return days;
    }

    private static List<UsageLedgerQuotaRow> NormalizeQuotas(IReadOnlyList<UsageLedgerQuota>? quotas, DateTimeOffset now)
    {
        var rows = new List<UsageLedgerQuotaRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var quota in quotas ?? [])
        {
            var agent = NormalizeAgent(quota.Agent);
            if (agent is null || !seen.Add(agent))
            {
                continue;
            }

            var five = Percent(quota.FiveHourPercent);
            var seven = Percent(quota.SevenDayPercent);
            var fiveReset = quota.FiveHourResetsAt;
            var sevenReset = quota.SevenDayResetsAt;
            var (fiveAt, fiveExhausts) = UsageLedgerWeek.Project(five, fiveReset, UsageLedgerWeek.FiveHourWindow, now);
            var (sevenAt, sevenExhausts) = UsageLedgerWeek.Project(seven, sevenReset, UsageLedgerWeek.SevenDayWindow, now);
            var plan = quota.PlanName is { } name && SafePlan.IsMatch(name.Trim()) && !LeakyText(name) ? name.Trim() : null;
            rows.Add(new UsageLedgerQuotaRow(agent, five, seven, fiveReset, sevenReset, plan, fiveAt, sevenAt, fiveExhausts, sevenExhausts));
            if (rows.Count == Agents.Length)
            {
                break;
            }
        }

        return rows;
    }

    private static string? NormalizeAgent(string? agent)
    {
        if (string.IsNullOrWhiteSpace(agent))
        {
            return null;
        }

        var text = agent.Trim().ToLowerInvariant();
        if (text.Contains("claude", StringComparison.Ordinal))
        {
            return "claude";
        }

        if (text.Contains("codex", StringComparison.Ordinal))
        {
            return "codex";
        }

        if (text.Contains("antigravity", StringComparison.Ordinal) || text.Contains("agy", StringComparison.Ordinal))
        {
            return "agy";
        }

        if (text.Contains("grok", StringComparison.Ordinal))
        {
            return "grok";
        }

        return null;
    }

    private static double? Percent(double? value) =>
        value is null || value < 0 || value > 100 ? null : value;

    private static UsageLedgerSummary Compose(
        DateTimeOffset now,
        TimeZoneInfo zone,
        string[] dates,
        bool truncated,
        bool usageAvailable,
        UsageLedgerTotals totals,
        UsageLedgerDay[] days,
        Basis basis,
        IReadOnlyList<UsageLedgerQuotaRow> quotas,
        List<PlaceGroup> shown)
    {
        var timed = totals.TotalCount - totals.UntimedCount;
        var perHour = usageAvailable ? UsageLedgerWeek.CountsPerHour(timed, now, zone) : null;
        return new UsageLedgerSummary(
            Version,
            now,
            zone.Id,
            dates[0],
            truncated,
            usageAvailable,
            false,
            totals,
            new UsageLedgerPace(perHour is not null, perHour),
            new UsageLedgerSpike(basis.Median is not null, basis.Median, basis.ComparedCount),
            new UsageLedgerCache(basis.WeekCacheRead),
            days,
            quotas,
            shown.Select(group => ToPlaceRow(group, basis)).ToList());
    }

    private static UsageLedgerPlaceRow ToPlaceRow(PlaceGroup group, Basis basis)
    {
        var sessions = group.Sessions;
        var input = sessions.Sum(row => row.Source.InputCount);
        var cacheRead = KnownSum(sessions, row => row.Source.CacheReadCount);
        var cacheCreate = KnownSum(sessions, row => row.Source.CacheCreateCount);
        var dayCounts = new long[UsageLedgerWeek.Days];
        DateTimeOffset? lastAt = null;
        foreach (var row in sessions)
        {
            for (var i = 0; i < dayCounts.Length; i++)
            {
                dayCounts[i] += row.Days[i];
            }

            if (row.Source.LastAt is { } at && (lastAt is null || at > lastAt))
            {
                lastAt = at;
            }
        }

        return new UsageLedgerPlaceRow(
            group.Id,
            group.Label,
            Agents.Where(agent => sessions.Exists(row => row.Source.Agent == agent)).ToArray(),
            input,
            sessions.Sum(row => row.Source.OutputCount),
            cacheRead,
            cacheCreate,
            group.Total,
            sessions.Sum(row => (long)row.Source.TurnCount),
            sessions.Count,
            dayCounts,
            IsSpike(group.Id is not null, group.Total, basis.Median, basis.ComparedCount, basis.WeekTotal),
            IsCacheHeavy(group.Id is not null, input, cacheCreate, cacheRead, basis.WeekCacheRead),
            lastAt,
            sessions.Take(MaxSessionsPerPlace).Select(ToSessionRow).ToList());
    }

    private static UsageLedgerSessionRow ToSessionRow(Prepared row) =>
        new(
            row.Source.Agent,
            row.Source.InputCount,
            row.Source.OutputCount,
            row.Source.CacheReadCount,
            row.Source.CacheCreateCount,
            row.Total,
            row.Source.TurnCount,
            Math.Max(0, row.Source.SubagentCount),
            row.Source.LastAt);

    // Both marks are for registered places only. The unmatched row mixes unrelated sessions,
    // so "this work stands out" would not be true of it.
    private static bool IsSpike(bool registered, long total, long? median, int comparedCount, long weekTotal) =>
        registered && median is { } mid && UsageLedgerWeek.IsSpike(total, mid, comparedCount, weekTotal);

    private static bool IsCacheHeavy(bool registered, long input, long? cacheCreate, long? cacheRead, long? weekCacheRead) =>
        registered && UsageLedgerWeek.IsCacheHeavy(input, cacheCreate, cacheRead, weekCacheRead);

    private readonly record struct TotalNumbers(long TotalCount, long UntimedCount, int SessionCount, int PlaceCount, long? CacheRead, long? CacheCreate);

    private static bool TryReadTotals(JsonElement root, out TotalNumbers totals, out string? error)
    {
        totals = default;
        error = null;
        if (!root.TryGetProperty("totals", out var obj) || obj.ValueKind != JsonValueKind.Object || !HasOnly(obj, TotalFields, out error))
        {
            error ??= "Summary totals are missing.";
            return false;
        }

        if (!TryLong(obj, "inputCount", out var input, out error) ||
            !TryLong(obj, "outputCount", out var output, out error) ||
            !TryOptionalLong(obj, "cacheReadCount", out var cacheRead, out error) ||
            !TryOptionalLong(obj, "cacheCreateCount", out var cacheCreate, out error) ||
            !TryLong(obj, "totalCount", out var total, out error) ||
            !TryLong(obj, "turnCount", out _, out error) ||
            !TryInt(obj, "sessionCount", out var sessionCount, out error) ||
            !TryInt(obj, "placeCount", out var placeCount, out error) ||
            !TryLong(obj, "untimedCount", out var untimed, out error))
        {
            return false;
        }

        // Every place has at least one session, and every session sits in one place.
        if (total != input + output || untimed > total || placeCount > sessionCount || (placeCount == 0) != (sessionCount == 0))
        {
            error = "Summary totals do not add up.";
            return false;
        }

        totals = new TotalNumbers(total, untimed, sessionCount, placeCount, cacheRead, cacheCreate);
        return true;
    }

    private static bool TryReadPace(JsonElement root, TotalNumbers totals, DateTimeOffset now, TimeZoneInfo zone, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("pace", out var pace) || pace.ValueKind != JsonValueKind.Object || !HasOnly(pace, PaceFields, out error))
        {
            error ??= "Summary pace is missing.";
            return false;
        }

        if (!TryBool(pace, "available", out var available, out error) || !TryOptionalLong(pace, "countsPerHour", out var perHour, out error))
        {
            return false;
        }

        var expected = UsageLedgerWeek.CountsPerHour(totals.TotalCount - totals.UntimedCount, now, zone);
        if (available != (expected is not null) || perHour != expected)
        {
            error = "Pace does not match the week's counts.";
            return false;
        }

        return true;
    }

    private readonly record struct SpikeBasis(bool Available, long? Median, int ComparedCount);

    private static bool TryReadSpike(JsonElement root, int placeCount, out SpikeBasis basis, out string? error)
    {
        basis = default;
        error = null;
        if (!root.TryGetProperty("spike", out var spike) || spike.ValueKind != JsonValueKind.Object || !HasOnly(spike, SpikeFields, out error))
        {
            error ??= "Summary spike is missing.";
            return false;
        }

        if (!TryBool(spike, "available", out var available, out error) ||
            !TryOptionalLong(spike, "medianCount", out var median, out error) ||
            !TryInt(spike, "comparedCount", out var compared, out error))
        {
            return false;
        }

        if (compared > placeCount)
        {
            error = "More places were compared than the week has.";
            return false;
        }

        if (compared < UsageLedgerWeek.MinPlacesForSpike && (available || median is not null))
        {
            error = "A spike comparison needs more places.";
            return false;
        }

        if (available != (median is > 0))
        {
            error = "Spike availability does not match its median.";
            return false;
        }

        basis = new SpikeBasis(available, median, compared);
        return true;
    }

    private static bool TryReadCache(JsonElement root, out long? weekCacheRead, out string? error)
    {
        weekCacheRead = null;
        error = null;
        if (!root.TryGetProperty("cache", out var cache) || cache.ValueKind != JsonValueKind.Object || !HasOnly(cache, CacheFields, out error))
        {
            error ??= "Summary cache is missing.";
            return false;
        }

        return TryOptionalLong(cache, "readCount", out weekCacheRead, out error);
    }

    private static bool TryReadDays(JsonElement root, string[] dates, TotalNumbers totals, out long[] dayTotals, out string? error)
    {
        dayTotals = new long[UsageLedgerWeek.Days];
        error = null;
        if (!root.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Array)
        {
            error = "Summary days must be an array.";
            return false;
        }

        var index = 0;
        long sum = 0;
        foreach (var day in days.EnumerateArray())
        {
            if (index >= dates.Length || day.ValueKind != JsonValueKind.Object || !HasOnly(day, DayFields, out error))
            {
                error ??= "Summary days must be the seven days of this week.";
                return false;
            }

            if (!TryReadText(day, "date", 10, out var date, out error) || date != dates[index] ||
                !TryLong(day, "inputCount", out var input, out error) ||
                !TryLong(day, "outputCount", out var output, out error) ||
                !TryLong(day, "totalCount", out var total, out error) ||
                total != input + output)
            {
                error ??= "A day does not match the week.";
                return false;
            }

            dayTotals[index] = total;
            sum += total;
            index++;
        }

        if (index != dates.Length || sum + totals.UntimedCount != totals.TotalCount)
        {
            error = "Daily counts do not match the week total.";
            return false;
        }

        return true;
    }

    private static bool TryReadQuotas(JsonElement root, DateTimeOffset now, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("quotas", out var quotas) || quotas.ValueKind != JsonValueKind.Array)
        {
            error = "Summary quotas must be an array.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var quota in quotas.EnumerateArray())
        {
            if (quota.ValueKind != JsonValueKind.Object || !HasOnly(quota, QuotaFields, out error))
            {
                error ??= "A quota must be an object.";
                return false;
            }

            if (!TryReadText(quota, "agent", 20, out var agent, out error) || agent is null || !Agents.Contains(agent, StringComparer.Ordinal) || !seen.Add(agent))
            {
                error ??= "Quota agent is not one this card knows.";
                return false;
            }

            if (!TryPercent(quota, "fiveHourPercent", out var five, out error) ||
                !TryPercent(quota, "sevenDayPercent", out var seven, out error) ||
                !TryReadTimestamp(quota, "fiveHourResetsAt", required: false, out var fiveReset, out error) ||
                !TryReadTimestamp(quota, "sevenDayResetsAt", required: false, out var sevenReset, out error) ||
                !TryNullableText(quota, "planName", 40, out var plan, out error) ||
                !TryReadTimestamp(quota, "fiveHourDepletesAt", required: false, out var fiveAt, out error) ||
                !TryReadTimestamp(quota, "sevenDayDepletesAt", required: false, out var sevenAt, out error) ||
                !TryBool(quota, "fiveHourExhausts", out var fiveExhausts, out error) ||
                !TryBool(quota, "sevenDayExhausts", out var sevenExhausts, out error))
            {
                return false;
            }

            if (plan is not null && (!SafePlan.IsMatch(plan) || LeakyText(plan)))
            {
                error = "planName is not a short plan label.";
                return false;
            }

            var (expectFive, expectFiveFlag) = UsageLedgerWeek.Project(five, fiveReset, UsageLedgerWeek.FiveHourWindow, now);
            var (expectSeven, expectSevenFlag) = UsageLedgerWeek.Project(seven, sevenReset, UsageLedgerWeek.SevenDayWindow, now);
            if (fiveExhausts != expectFiveFlag || sevenExhausts != expectSevenFlag || !Close(fiveAt, expectFive) || !Close(sevenAt, expectSeven))
            {
                error = "Quota depletion does not match the percent and the reset time.";
                return false;
            }

            count++;
        }

        if (count > Agents.Length)
        {
            error = "Too many quotas.";
            return false;
        }

        return true;
    }

    private static bool TryReadPlaces(
        JsonElement root,
        TotalNumbers totals,
        bool truncated,
        bool usageAvailable,
        SpikeBasis spike,
        long? weekCacheRead,
        long[] dayTotals,
        out string? error)
    {
        error = null;
        if (!root.TryGetProperty("places", out var places) || places.ValueKind != JsonValueKind.Array)
        {
            error = "Summary places must be an array.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = 0;
        var unmatched = 0;
        long shownTotal = 0;
        long shownSessions = 0;
        long? shownCacheRead = null;
        long? previous = null;
        var shownDays = new long[UsageLedgerWeek.Days];
        var compared = new List<long>();
        foreach (var place in places.EnumerateArray())
        {
            if (place.ValueKind != JsonValueKind.Object || !HasOnly(place, PlaceFields, out error))
            {
                error ??= "A place must be an object.";
                return false;
            }

            if (!TryReadPlaceId(place, out var id, out error))
            {
                return false;
            }

            if (id is null ? ++unmatched > 1 : !seen.Add(id))
            {
                error = "A place is listed twice.";
                return false;
            }

            if (!TryReadText(place, "place", MaxPlaceChars, out var label, out error) || label is null ||
                label.Contains('/') || label.Contains('\\') || LeakyText(label) ||
                (id is null && label != UnknownPlace))
            {
                error ??= "A place label is not a short name.";
                return false;
            }

            if (!TryReadAgents(place, out var agents, out error) ||
                !TryLong(place, "inputCount", out var input, out error) ||
                !TryLong(place, "outputCount", out var output, out error) ||
                !TryOptionalLong(place, "cacheReadCount", out var cacheRead, out error) ||
                !TryOptionalLong(place, "cacheCreateCount", out var cacheCreate, out error) ||
                !TryLong(place, "totalCount", out var total, out error) ||
                !TryLong(place, "turnCount", out var turns, out error) ||
                !TryInt(place, "sessionCount", out var sessionCount, out error) ||
                !TryReadDayCounts(place, out var dayCounts, out error) ||
                !TryBool(place, "spike", out var spiked, out error) ||
                !TryBool(place, "cacheHeavy", out var cacheHeavy, out error) ||
                !TryReadTimestamp(place, "lastAt", required: false, out _, out error))
            {
                return false;
            }

            if (total != input + output || sessionCount < 1 || dayCounts.Sum() > total)
            {
                error = "A place's counts do not add up.";
                return false;
            }

            if (!TryReadSessions(place, agents, new PlaceNumbers(input, output, cacheRead, cacheCreate, turns, sessionCount), out error))
            {
                return false;
            }

            if (spiked != IsSpike(id is not null, total, spike.Available ? spike.Median : null, spike.ComparedCount, totals.TotalCount) ||
                cacheHeavy != IsCacheHeavy(id is not null, input, cacheCreate, cacheRead, weekCacheRead))
            {
                error = "A place mark does not match its counts.";
                return false;
            }

            if (previous is { } prior && total > prior)
            {
                error = "Places must be ordered by count.";
                return false;
            }

            previous = total;
            shownTotal += total;
            shownSessions += sessionCount;
            if (cacheRead is { } read)
            {
                shownCacheRead = (shownCacheRead ?? 0) + read;
            }

            if (id is not null)
            {
                compared.Add(total);
            }

            for (var i = 0; i < shownDays.Length; i++)
            {
                shownDays[i] += dayCounts[i];
            }

            rows++;
        }

        if (rows > MaxPlaces || rows > totals.PlaceCount)
        {
            error = "Too many places for the reported count.";
            return false;
        }

        if (!usageAvailable && rows != 0)
        {
            error = "Unavailable usage cannot list places.";
            return false;
        }

        if (!truncated)
        {
            if (rows != totals.PlaceCount || shownTotal != totals.TotalCount || shownSessions != totals.SessionCount ||
                compared.Count != spike.ComparedCount || shownCacheRead != weekCacheRead || !shownDays.SequenceEqual(dayTotals))
            {
                error = "Place list does not match the totals.";
                return false;
            }

            if (spike.Available && spike.Median is { } expected && expected != UsageLedgerWeek.Median(compared))
            {
                error = "Spike median does not match the places.";
                return false;
            }

            return true;
        }

        if (shownTotal > totals.TotalCount || shownSessions > totals.SessionCount || compared.Count > spike.ComparedCount ||
            (shownCacheRead ?? 0) > (weekCacheRead ?? 0) || shownDays.Where((count, day) => count > dayTotals[day]).Any())
        {
            error = "Shown places exceed the week totals.";
            return false;
        }

        return true;
    }

    private readonly record struct PlaceNumbers(long Input, long Output, long? CacheRead, long? CacheCreate, long Turns, int SessionCount);

    /// <summary>
    /// A place lists its largest sessions, up to the cap. When that is all of them they must add up
    /// to the place. When some are left out, the listed ones cannot be more than the place.
    /// </summary>
    private static bool TryReadSessions(JsonElement place, HashSet<string> agents, PlaceNumbers numbers, out string? error)
    {
        error = null;
        if (!place.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Array)
        {
            error = "A place's sessions must be an array.";
            return false;
        }

        var rows = 0;
        long input = 0;
        long output = 0;
        long turns = 0;
        long? cacheRead = null;
        long? cacheCreate = null;
        long? previous = null;
        var listedAgents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions.EnumerateArray())
        {
            if (session.ValueKind != JsonValueKind.Object || !HasOnly(session, SessionFields, out error))
            {
                error ??= "A session must be an object.";
                return false;
            }

            if (!TryReadText(session, "agent", 20, out var agent, out error) || agent is null || !agents.Contains(agent))
            {
                error ??= "A session's agent is not one of its place's agents.";
                return false;
            }

            if (!TryLong(session, "inputCount", out var sessionInput, out error) ||
                !TryLong(session, "outputCount", out var sessionOutput, out error) ||
                !TryOptionalLong(session, "cacheReadCount", out var sessionRead, out error) ||
                !TryOptionalLong(session, "cacheCreateCount", out var sessionCreate, out error) ||
                !TryLong(session, "totalCount", out var total, out error) ||
                !TryInt(session, "turnCount", out var sessionTurns, out error) ||
                !TryInt(session, "subagentCount", out _, out error) ||
                !TryReadTimestamp(session, "lastAt", required: false, out _, out error))
            {
                return false;
            }

            if (total != sessionInput + sessionOutput)
            {
                error = "A session total must be input plus output.";
                return false;
            }

            if (previous is { } prior && total > prior)
            {
                error = "Sessions must be ordered by count.";
                return false;
            }

            previous = total;
            input += sessionInput;
            output += sessionOutput;
            turns += sessionTurns;
            if (sessionRead is { } read)
            {
                cacheRead = (cacheRead ?? 0) + read;
            }

            if (sessionCreate is { } created)
            {
                cacheCreate = (cacheCreate ?? 0) + created;
            }

            listedAgents.Add(agent);
            rows++;
        }

        if (rows != Math.Min(numbers.SessionCount, MaxSessionsPerPlace))
        {
            error = "A place must list its largest sessions, up to the cap.";
            return false;
        }

        var matches = rows == numbers.SessionCount
            ? input == numbers.Input && output == numbers.Output && turns == numbers.Turns &&
              cacheRead == numbers.CacheRead && cacheCreate == numbers.CacheCreate && listedAgents.Count == agents.Count
            : input <= numbers.Input && output <= numbers.Output && turns <= numbers.Turns &&
              (cacheRead ?? 0) <= (numbers.CacheRead ?? 0) && (cacheCreate ?? 0) <= (numbers.CacheCreate ?? 0);
        if (!matches)
        {
            error = "A place's sessions do not match its counts.";
            return false;
        }

        return true;
    }

    /// <summary>Null is the one row for usage that matched no registered place. Anything else must be a usage id.</summary>
    private static bool TryReadPlaceId(JsonElement place, out string? id, out string? error)
    {
        id = null;
        error = null;
        if (!place.TryGetProperty("id", out var value))
        {
            error = "Missing summary field 'id'.";
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        id = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (!IsId(id))
        {
            error = "A place id is not a usage id.";
            return false;
        }

        return true;
    }

    private static bool TryReadAgents(JsonElement place, out HashSet<string> agents, out string? error)
    {
        agents = new HashSet<string>(StringComparer.Ordinal);
        error = null;
        if (!place.TryGetProperty("agents", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            error = "A place's agents must be an array.";
            return false;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } agent ||
                !Agents.Contains(agent, StringComparer.Ordinal) || !agents.Add(agent))
            {
                error = "A place's agent is not one this card knows.";
                return false;
            }
        }

        if (agents.Count == 0)
        {
            error = "A place needs at least one agent.";
            return false;
        }

        return true;
    }

    private static bool TryReadDayCounts(JsonElement place, out long[] dayCounts, out string? error)
    {
        dayCounts = new long[UsageLedgerWeek.Days];
        error = null;
        if (!place.TryGetProperty("dayCounts", out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() != UsageLedgerWeek.Days)
        {
            error = "A place's dayCounts must be the seven days of this week.";
            return false;
        }

        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var count) || count < 0)
            {
                error = "A place's dayCounts must be non-negative integers.";
                return false;
            }

            dayCounts[index++] = count;
        }

        return true;
    }

    private static bool LeakyStrings(JsonElement element, out string? error)
    {
        error = null;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value && LeakyText(value))
                    {
                        error = "Summary contains a credential or a transcript path.";
                        return false;
                    }

                    if (!LeakyStrings(property.Value, out error))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (!LeakyStrings(item, out error))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return true;
        }
    }

    private static bool Close(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return Math.Abs((left.Value - right.Value).TotalSeconds) <= 2;
    }

    private static bool TryPercent(JsonElement obj, string name, out double? percent, out string? error)
    {
        percent = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || number < 0 || number > 100)
        {
            error = name + " must be a percent from 0 to 100, or null.";
            return false;
        }

        percent = number;
        return true;
    }

    private static bool TryLong(JsonElement obj, string name, out long number, out string? error)
    {
        number = 0;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out number) || number < 0)
        {
            error = name + " must be a non-negative integer.";
            return false;
        }

        return true;
    }

    private static bool TryInt(JsonElement obj, string name, out int number, out string? error)
    {
        number = 0;
        if (!TryLong(obj, name, out var wide, out error) || wide > int.MaxValue)
        {
            error ??= name + " must be a non-negative integer.";
            return false;
        }

        number = (int)wide;
        return true;
    }

    private static bool TryOptionalLong(JsonElement obj, string name, out long? number, out string? error)
    {
        number = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed) || parsed < 0)
        {
            error = name + " must be a non-negative integer, or null.";
            return false;
        }

        number = parsed;
        return true;
    }

    private static bool TryBool(JsonElement obj, string name, out bool flag, out string? error)
    {
        flag = false;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = name + " must be a boolean.";
            return false;
        }

        flag = value.GetBoolean();
        return true;
    }

    private static bool TryReadTimestamp(JsonElement obj, string name, bool required, out DateTimeOffset? timestamp, out string? error)
    {
        timestamp = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                error = name + " is required.";
                return false;
            }

            return true;
        }

        if (value.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            error = name + " must be an ISO-8601 timestamp.";
            return false;
        }

        timestamp = parsed;
        return true;
    }

    private static bool TryReadText(JsonElement obj, string name, int max, out string? text, out string? error)
    {
        text = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            error = name + " must be a string.";
            return false;
        }

        text = value.GetString() ?? "";
        if (text.Length == 0 || text.Length > max || text.Any(char.IsControl))
        {
            error = name + " is empty or too long.";
            return false;
        }

        return true;
    }

    private static bool TryNullableText(JsonElement obj, string name, int max, out string? text, out string? error)
    {
        text = null;
        error = null;
        if (!obj.TryGetProperty(name, out var value))
        {
            error = "Missing summary field '" + name + "'.";
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            error = name + " must be a string or null.";
            return false;
        }

        text = value.GetString() ?? "";
        if (text.Length > max || text.Any(char.IsControl))
        {
            error = name + " is too long.";
            return false;
        }

        if (text.Length == 0)
        {
            text = null;
        }

        return true;
    }

    private static bool HasOnly(JsonElement obj, HashSet<string> allowed, out string? error)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                error = "Unknown summary field '" + property.Name + "'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool ContainsSecretName(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSecretName(property.Name) || ContainsSecretName(property.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsSecretName(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }
}

public sealed record UsageLedgerBuilt(UsageLedgerSummary Summary, IReadOnlyList<UsageLedgerIndexEntry> Places);

public sealed record UsageLedgerIndexEntry(string Id, string ProjectId, string? WorktreeId);

public sealed record UsageLedgerSummary(
    int Version,
    DateTimeOffset GeneratedAt,
    string TimeZoneId,
    string WeekStart,
    bool Truncated,
    bool UsageAvailable,
    bool CostAvailable,
    UsageLedgerTotals Totals,
    UsageLedgerPace Pace,
    UsageLedgerSpike Spike,
    UsageLedgerCache Cache,
    IReadOnlyList<UsageLedgerDay> Days,
    IReadOnlyList<UsageLedgerQuotaRow> Quotas,
    IReadOnlyList<UsageLedgerPlaceRow> Places);

public sealed record UsageLedgerTotals(
    long InputCount,
    long OutputCount,
    long? CacheReadCount,
    long? CacheCreateCount,
    long TotalCount,
    long TurnCount,
    int SessionCount,
    int PlaceCount,
    long UntimedCount);

public sealed record UsageLedgerPace(bool Available, long? CountsPerHour);

/// <summary>The median of the registered places' totals, and how many places it was taken over.</summary>
public sealed record UsageLedgerSpike(bool Available, long? MedianCount, int ComparedCount);

/// <summary>Cache reads the week's transcripts reported. Null when none of them reported any.</summary>
public sealed record UsageLedgerCache(long? ReadCount);

public sealed record UsageLedgerDay(string Date, long InputCount, long OutputCount, long TotalCount);

public sealed record UsageLedgerQuota(
    string Agent,
    double? FiveHourPercent,
    double? SevenDayPercent,
    DateTimeOffset? FiveHourResetsAt,
    DateTimeOffset? SevenDayResetsAt,
    string? PlanName);

public sealed record UsageLedgerQuotaRow(
    string Agent,
    double? FiveHourPercent,
    double? SevenDayPercent,
    DateTimeOffset? FiveHourResetsAt,
    DateTimeOffset? SevenDayResetsAt,
    string? PlanName,
    DateTimeOffset? FiveHourDepletesAt,
    DateTimeOffset? SevenDayDepletesAt,
    bool FiveHourExhausts,
    bool SevenDayExhausts);

/// <summary>
/// One work place. <see cref="Id"/> is null only for the row that gathers usage matching no
/// registered place. Counts cover every session of the place, also those <see cref="Sessions"/> leaves out.
/// A cache count adds up the sessions that reported one, and is null when none did.
/// </summary>
public sealed record UsageLedgerPlaceRow(
    string? Id,
    string Place,
    IReadOnlyList<string> Agents,
    long InputCount,
    long OutputCount,
    long? CacheReadCount,
    long? CacheCreateCount,
    long TotalCount,
    long TurnCount,
    int SessionCount,
    long[] DayCounts,
    bool Spike,
    bool CacheHeavy,
    DateTimeOffset? LastAt,
    IReadOnlyList<UsageLedgerSessionRow> Sessions);

/// <summary>A session inside a place. It has no id and no name: the card opens the place, not the session.</summary>
public sealed record UsageLedgerSessionRow(
    string Agent,
    long InputCount,
    long OutputCount,
    long? CacheReadCount,
    long? CacheCreateCount,
    long TotalCount,
    int TurnCount,
    int SubagentCount,
    DateTimeOffset? LastAt);
