using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pylon.Core.Scratch;

namespace Pylon.Core.Automation;

public enum AutomationRunOutcome
{
    Succeeded,
    Failed,
    StartedInTerminal,
    Interrupted,
    Unknown,
    Skipped
}

public enum AutomationDayStatus
{
    Future,
    None,
    Succeeded,
    Failed,
    Partial,
    StartedInTerminal,
    Interrupted
}

/// <summary>One recorded execution of a bot automation, kept in <c>.memory/automations/&lt;name&gt;/history.jsonl</c>.</summary>
public sealed record AutomationRunHistoryEntry(
    DateTimeOffset StartedAt,
    AutomationRunOutcome Outcome,
    string ResultText,
    int DurationSeconds,
    string? RunFilePath)
{
    public string LocalTimeText => StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string ShortTimeText => StartedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    public string OutcomeKey => Outcome switch
    {
        AutomationRunOutcome.Succeeded => "succeeded",
        AutomationRunOutcome.StartedInTerminal => "terminal",
        AutomationRunOutcome.Interrupted => "interrupted",
        AutomationRunOutcome.Unknown => "unknown",
        AutomationRunOutcome.Skipped => "skipped",
        _ => "failed"
    };

    public string OutcomeBadgeText => Outcome switch
    {
        AutomationRunOutcome.Succeeded => "성공",
        AutomationRunOutcome.StartedInTerminal => "터미널 시작",
        AutomationRunOutcome.Interrupted => "중단됨",
        AutomationRunOutcome.Unknown => "알 수 없음",
        AutomationRunOutcome.Skipped => "건너뜀",
        _ => "실패"
    };

    public string DurationText => Outcome == AutomationRunOutcome.StartedInTerminal
        ? "터미널 시작"
        : Outcome == AutomationRunOutcome.Skipped
            ? "건너뜀"
            : $"{Math.Max(1, DurationSeconds)}초";

    public bool HasRunFile => !string.IsNullOrWhiteSpace(RunFilePath) && File.Exists(RunFilePath);
}

/// <summary>One day inside a 4-week (28-day) execution history grid.</summary>
public sealed record AutomationHistoryDayCell(
    DateOnly Date,
    bool IsFuture,
    bool IsToday,
    AutomationDayStatus Status,
    IReadOnlyList<AutomationRunHistoryEntry> Runs)
{
    private static readonly CultureInfo KoreanCulture = CultureInfo.GetCultureInfo("ko-KR");

    public string StatusKey => Status.ToString().ToLowerInvariant();
    public string DayLabel => Date.Day == 1 ? $"{Date.Month}/{Date.Day}" : Date.Day.ToString(CultureInfo.InvariantCulture);
    public string DateText => Date.ToString("yyyy-MM-dd (ddd)", KoreanCulture);
    public int RunCount => Runs.Count;
    public int SuccessCount => Runs.Count(r => r.Outcome is AutomationRunOutcome.Succeeded or AutomationRunOutcome.StartedInTerminal);
    public int FailCount => Runs.Count(r => r.Outcome is AutomationRunOutcome.Failed or AutomationRunOutcome.Interrupted or AutomationRunOutcome.Unknown);
    public bool HasRuns => Runs.Count > 0;
    public string? LatestRunFilePath => Runs.FirstOrDefault(r => r.HasRunFile)?.RunFilePath;

    public string SummaryBadgeText => Runs.Count == 0
        ? string.Empty
        : Status switch
        {
            AutomationDayStatus.Succeeded => Runs.Count > 1 ? $"✓ {Runs.Count}" : "✓",
            AutomationDayStatus.StartedInTerminal => Runs.Count > 1 ? $"▶ {Runs.Count}" : "▶",
            AutomationDayStatus.Interrupted => Runs.Count > 1 ? $"! {Runs.Count}" : "!",
            AutomationDayStatus.Failed => Runs.Count > 1 ? $"✕ {Runs.Count}" : "✕",
            AutomationDayStatus.Partial => $"{SuccessCount}/{Runs.Count}",
            _ => string.Empty
        };

    public string TooltipText
    {
        get
        {
            if (IsFuture)
            {
                return $"{DateText} · 예정";
            }

            if (Runs.Count == 0)
            {
                return $"{DateText} · 실행 없음";
            }

            var latest = Runs[0];
            var countSummary = Runs.Count == 1
                ? $"{latest.ShortTimeText} {latest.ResultText}"
                : $"총 {Runs.Count}회 (성공 {SuccessCount} · 실패 {FailCount}) · 최근 {latest.ShortTimeText} {latest.ResultText}";
            return $"{DateText}\n{countSummary}";
        }
    }
}

/// <summary>One 4-week slice (Monday through Sunday, 28 days) of an automation's run history.</summary>
public sealed record AutomationFourWeekPage(
    int PageOffset,
    DateOnly StartDate,
    DateOnly EndDate,
    IReadOnlyList<AutomationHistoryDayCell> Days,
    int TotalRuns,
    int SucceededCount,
    int FailedCount,
    int ActiveDaysCount)
{
    public string RangeLabel => $"{StartDate:yyyy.MM.dd} ~ {EndDate:yyyy.MM.dd}";
    public bool CanGoNext => PageOffset < 0;
}

/// <summary>Reads, appends, and slices automation run history into 4-week windows.</summary>
public static partial class AutomationHistoryStore
{
    public const string HistoryFileName = "history.jsonl";
    private const int MaxHistoryEntries = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object FileSync = new();

    [GeneratedRegex(@"^(\d{4})(\d{2})(\d{2})-(\d{2})(\d{2})(\d{2})$")]
    private static partial Regex RunFileNameRegex();

    [GeneratedRegex(@"^-\s*결과:\s*(.+)$")]
    private static partial Regex ResultLineRegex();

    [GeneratedRegex(@"^-\s*걸린 시간:\s*(\d+)초")]
    private static partial Regex DurationLineRegex();

    public static string StandaloneRunsFolder(string automationsRoot, string automationName) =>
        Path.Combine(automationsRoot, AutomationFiles.RunsFolderName, automationName);

    public static string LegacyRunsFolder(string botFolder, string automationName) =>
        Path.Combine(botFolder, ScratchFolder.MemoryDirectoryName, AutomationFiles.FolderName, automationName);

    public static string RunsFolder(string storageRoot, string automationName) =>
        ScratchFolder.IsScratch(storageRoot)
            ? LegacyRunsFolder(storageRoot, automationName)
            : StandaloneRunsFolder(storageRoot, automationName);

    public static string HistoryFilePath(string storageRoot, string automationName) =>
        Path.Combine(RunsFolder(storageRoot, automationName), HistoryFileName);

    /// <summary>Moves an automation's run history and markdown logs from one folder to another, remapping paths.</summary>
    public static void MoveHistory(string sourceRoot, string targetRoot, string automationName, string? targetAutomationName = null)
    {
        var sourceFolder = RunsFolder(sourceRoot, automationName);
        var targetFolder = RunsFolder(targetRoot, targetAutomationName ?? automationName);
        MoveRunsDirectory(sourceFolder, targetFolder);
    }

    /// <summary>Moves a legacy bot automation's run history into the standalone automations runs folder.</summary>
    public static void MoveLegacyHistoryToStandalone(string legacyBotFolder, string legacyName, string automationsRoot, string targetName) =>
        MoveRunsDirectory(LegacyRunsFolder(legacyBotFolder, legacyName), StandaloneRunsFolder(automationsRoot, targetName));

    public static void MoveRunsDirectory(string sourceFolder, string targetFolder)
    {
        if (!Directory.Exists(sourceFolder) || string.Equals(Path.GetFullPath(sourceFolder), Path.GetFullPath(targetFolder), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            lock (FileSync)
            {
                var sourceEntries = ReadFolder(sourceFolder);
                var existingTargetEntries = Directory.Exists(targetFolder)
                    ? ReadFolder(targetFolder)
                    : [];

                Directory.CreateDirectory(targetFolder);
                foreach (var mdFile in Directory.EnumerateFiles(sourceFolder, "*.md"))
                {
                    var dest = Path.Combine(targetFolder, Path.GetFileName(mdFile));
                    if (!File.Exists(dest))
                    {
                        File.Move(mdFile, dest);
                    }
                }

                var remapped = sourceEntries.Select(e =>
                {
                    if (string.IsNullOrWhiteSpace(e.RunFilePath))
                    {
                        return e;
                    }

                    var dest = Path.Combine(targetFolder, Path.GetFileName(e.RunFilePath));
                    return e with { RunFilePath = dest };
                });

                var merged = existingTargetEntries
                    .Concat(remapped)
                    .OrderBy(e => e.StartedAt)
                    .GroupBy(e => (e.StartedAt.ToUnixTimeSeconds(), e.Outcome, e.ResultText))
                    .Select(g => g.First())
                    .TakeLast(MaxHistoryEntries)
                    .Select(e => JsonSerializer.Serialize(e, Json))
                    .ToArray();

                if (merged.Length > 0)
                {
                    File.WriteAllLines(Path.Combine(targetFolder, HistoryFileName), merged, new UTF8Encoding(false));
                }

                try
                {
                    Directory.Delete(sourceFolder, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of old runs directory.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Moving history is best-effort; the automation definition move still succeeds.
        }
    }

    public static AutomationRunOutcome ClassifyOutcome(AutomationRunResult result) =>
        result.Skipped ? AutomationRunOutcome.Skipped
        : result.Interrupted ? AutomationRunOutcome.Interrupted
        : result.Unknown ? AutomationRunOutcome.Unknown
        : !result.Started ? AutomationRunOutcome.Failed
        : result.InTerminal ? AutomationRunOutcome.StartedInTerminal
        : result.Succeeded ? AutomationRunOutcome.Succeeded
        : AutomationRunOutcome.Failed;

    public static void Append(string botFolder, string automationName, AutomationRunHistoryEntry entry)
    {
        try
        {
            var folder = RunsFolder(botFolder, automationName);
            var file = Path.Combine(folder, HistoryFileName);
            var line = JsonSerializer.Serialize(entry, Json);
            lock (FileSync)
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(file, line + "\n", new UTF8Encoding(false));

                var allLines = File.ReadAllLines(file);
                if (allLines.Length > MaxHistoryEntries)
                {
                    File.WriteAllLines(file, allLines[^MaxHistoryEntries..], new UTF8Encoding(false));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Run history is best-effort; never fail the automation run because of logging.
        }
    }

    /// <summary>
    /// Reads recorded runs (newest first), merging <c>history.jsonl</c> with any legacy <c>yyyyMMdd-HHmmss.md</c>
    /// run logs that were written before <c>history.jsonl</c> existed.
    /// </summary>
    public static IReadOnlyList<AutomationRunHistoryEntry> Read(string storageRoot, string automationName) =>
        ReadFolder(RunsFolder(storageRoot, automationName));

    public static IReadOnlyList<AutomationRunHistoryEntry> ReadFolder(string folder)
    {
        var entries = new List<AutomationRunHistoryEntry>();
        var recordedSeconds = new HashSet<long>();

        var historyPath = Path.Combine(folder, HistoryFileName);
        if (File.Exists(historyPath))
        {
            try
            {
                foreach (var raw in File.ReadAllLines(historyPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    try
                    {
                        if (JsonSerializer.Deserialize<AutomationRunHistoryEntry>(line, Json) is { } entry)
                        {
                            entries.Add(entry);
                            recordedSeconds.Add(entry.StartedAt.ToUnixTimeSeconds());
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore a malformed line rather than hiding the rest of the history.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep going with any markdown files we can still read.
            }
        }

        // Backfill from existing markdown run files that predate history.jsonl.
        if (Directory.Exists(folder))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.md"))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (RunFileNameRegex().Match(stem) is not { Success: true } m)
                    {
                        continue;
                    }

                    if (!TryBuildLocalTimestamp(m, out var startedAt))
                    {
                        continue;
                    }

                    var unix = startedAt.ToUnixTimeSeconds();
                    if (recordedSeconds.Contains(unix) || recordedSeconds.Contains(unix - 1) || recordedSeconds.Contains(unix + 1))
                    {
                        continue;
                    }

                    var (outcome, resultText, duration) = ParseLegacyMarkdown(file);
                    entries.Add(new AutomationRunHistoryEntry(startedAt, outcome, resultText, duration, file));
                    recordedSeconds.Add(unix);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Folder went away or became unreadable.
            }
        }

        return entries.OrderByDescending(e => e.StartedAt).ToList();
    }

    public static AutomationFourWeekPage BuildFourWeekPage(
        IReadOnlyList<AutomationRunHistoryEntry> entries,
        DateOnly today,
        int pageOffset = 0)
    {
        if (pageOffset > 0)
        {
            pageOffset = 0;
        }

        var daysSinceMonday = ((int)today.DayOfWeek + 6) % 7;
        var currentWeekSunday = today.AddDays(6 - daysSinceMonday);
        var endDate = currentWeekSunday.AddDays(pageOffset * 28);
        var startDate = endDate.AddDays(-27);

        var byDate = new Dictionary<DateOnly, List<AutomationRunHistoryEntry>>();
        foreach (var entry in entries)
        {
            var date = DateOnly.FromDateTime(entry.StartedAt.ToLocalTime().Date);
            if (date < startDate || date > endDate)
            {
                continue;
            }

            if (!byDate.TryGetValue(date, out var list))
            {
                list = [];
                byDate[date] = list;
            }

            list.Add(entry);
        }

        var days = new List<AutomationHistoryDayCell>(28);
        var totalRuns = 0;
        var succeededCount = 0;
        var failedCount = 0;
        var activeDays = 0;

        for (var i = 0; i < 28; i++)
        {
            var date = startDate.AddDays(i);
            var isFuture = date > today;
            var isToday = date == today;
            IReadOnlyList<AutomationRunHistoryEntry> dayRuns = byDate.TryGetValue(date, out var list)
                ? list.OrderByDescending(e => e.StartedAt).ToList()
                : [];

            var daySucceeded = dayRuns.Count(r => r.Outcome is AutomationRunOutcome.Succeeded or AutomationRunOutcome.StartedInTerminal);
            var dayFailed = dayRuns.Count(r => r.Outcome is AutomationRunOutcome.Failed or AutomationRunOutcome.Interrupted or AutomationRunOutcome.Unknown);
            var dayInterrupted = dayRuns.Count(r => r.Outcome is AutomationRunOutcome.Interrupted or AutomationRunOutcome.Unknown);

            AutomationDayStatus status;
            if (isFuture && dayRuns.Count == 0)
            {
                status = AutomationDayStatus.Future;
            }
            else if (dayRuns.Count == 0 || (daySucceeded == 0 && dayFailed == 0))
            {
                status = AutomationDayStatus.None;
            }
            else if (dayFailed > 0 && daySucceeded == 0 && dayInterrupted == dayFailed)
            {
                status = AutomationDayStatus.Interrupted;
            }
            else if (dayFailed > 0 && daySucceeded == 0)
            {
                status = AutomationDayStatus.Failed;
            }
            else if (dayFailed > 0)
            {
                status = AutomationDayStatus.Partial;
            }
            else if (dayRuns.Where(r => r.Outcome != AutomationRunOutcome.Skipped).All(r => r.Outcome == AutomationRunOutcome.StartedInTerminal))
            {
                status = AutomationDayStatus.StartedInTerminal;
            }
            else
            {
                status = AutomationDayStatus.Succeeded;
            }

            if (dayRuns.Count > 0)
            {
                activeDays++;
                totalRuns += dayRuns.Count;
                succeededCount += daySucceeded;
                failedCount += dayFailed;
            }

            days.Add(new AutomationHistoryDayCell(date, isFuture, isToday, status, dayRuns));
        }

        return new AutomationFourWeekPage(pageOffset, startDate, endDate, days, totalRuns, succeededCount, failedCount, activeDays);
    }

    private static bool TryBuildLocalTimestamp(Match m, out DateTimeOffset timestamp)
    {
        try
        {
            var dt = new DateTime(
                int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                DateTimeKind.Unspecified);
            timestamp = new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
            return true;
        }
        catch
        {
            timestamp = default;
            return false;
        }
    }

    private static (AutomationRunOutcome Outcome, string ResultText, int DurationSeconds) ParseLegacyMarkdown(string filePath)
    {
        var resultText = "성공";
        var duration = 0;
        try
        {
            foreach (var raw in File.ReadLines(filePath).Take(12))
            {
                var line = raw.Trim();
                if (ResultLineRegex().Match(line) is { Success: true } rm)
                {
                    resultText = rm.Groups[1].Value.Trim();
                }
                else if (DurationLineRegex().Match(line) is { Success: true } dm &&
                         int.TryParse(dm.Groups[1].Value, CultureInfo.InvariantCulture, out var seconds))
                {
                    duration = seconds;
                }
            }
        }
        catch
        {
            // Use defaults if unreadable.
        }

        var outcome = resultText.Contains("터미널에서 시작", StringComparison.Ordinal)
            ? AutomationRunOutcome.StartedInTerminal
            : resultText.Contains("건너뛰", StringComparison.Ordinal) ||
              resultText.Contains("건너뜀", StringComparison.Ordinal)
                ? AutomationRunOutcome.Skipped
                : resultText.Contains("중단", StringComparison.Ordinal)
                    ? AutomationRunOutcome.Interrupted
                    : resultText.Contains("알 수 없음", StringComparison.Ordinal)
                        ? AutomationRunOutcome.Unknown
                        : resultText.Contains("실패", StringComparison.Ordinal) ||
                          resultText.Contains("시작하지 못함", StringComparison.Ordinal) ||
                          resultText.Contains("시간 초과", StringComparison.Ordinal)
                            ? AutomationRunOutcome.Failed
                            : AutomationRunOutcome.Succeeded;

        return (outcome, resultText, duration);
    }
}
