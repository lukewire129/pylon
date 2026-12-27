using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

/// <summary>User-facing settings and last-run text for a pinned bot's built-in daily memory cleanup.</summary>
public static class DailyMemoryCleanup
{
    public const string DefaultTime = "23:00";
    public const string DailyFolderName = "daily";
    public const string BuiltInRunName = "daily-memory-cleanup";
    public const string NotesFileName = "cleanup-notes.md";
    public const int MaxMemoryLines = 100;

    private static readonly HashSet<string> IgnoredRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ScratchFolder.AgentsInstructionsFileName,
        ScratchFolder.LegacyClaudeInstructionsFileName,
        ScratchFolder.LegacyGeminiInstructionsFileName
    };

    public static string NormalizeTime(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || TimeOnly.TryParseExact(text, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return parsed.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return DefaultTime;
    }

    public static bool TryParseTime(string? raw, out string normalized)
    {
        normalized = DefaultTime;
        var text = (raw ?? string.Empty).Trim();
        if (TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            || TimeOnly.TryParseExact(text, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            normalized = parsed.ToString("HH:mm", CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    public static TimeOnly ParseTime(string? raw)
    {
        var text = NormalizeTime(raw);
        return TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture);
    }

    public static string DailyNotePath(string folder, DateTimeOffset day) =>
        Path.Combine(folder, DailyFolderName, day.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".md");

    public static string NotesPath(string folder) =>
        ScratchFolder.MemoryPath(folder, NotesFileName);

    public static string BuildPrompt(DateTimeOffset now)
    {
        var date = now.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"""
            오늘({date})의 기억 정리다. 사용자는 보고 있지 않으니 되묻지 말고 아래 규칙대로 정리한다.

            1. 봇 폴더의 `daily/{date}.md`에 오늘 핵심 작업·결정·트러블슈팅을 5줄 이내로 요약한다. 폴더가 없으면 만든다.
            2. `.memory/MEMORY.md`를 업데이트한다. 앞으로도 유효한 설계 결정·함정·규칙만 남기고, 이미 끝난 임시 작업과 중복은 지워 {MaxMemoryLines}줄 이내로 유지한다.
            3. 확인이 필요한 항목만 `.memory/cleanup-notes.md`에 남긴다.
               - 이전 결정과 새 메모가 충돌하거나 오래된 규칙을 지워도 될지 애매할 때는 임의로 삭제하거나 추측해 확정하지 말고, 선택지를 담은 짧은 질문(`- [ ] [질문] ...`)으로 남긴다.
               - 사용자가 꼭 알아야 할 주의사항·미결 사항이 있으면 짧은 알림(`- [ ] [알림] ...`)으로 남긴다.
               - 이번 정리에서 새로 추가하는 항목은 최대 3개 이내, 각 1~2문장으로 적고 이미 남아 있는 미확인 항목과 같은 내용이면 중복 추가하지 않는다.
               - 애매한 항목이나 알릴 사항이 전혀 없으면 `.memory/cleanup-notes.md`를 만들거나 수정하지 않는다.

            `.memory/bot.json`과 이 폴더 밖의 파일은 고치지 않는다. 끝나면 짧게 한 줄로 답한다.
            """;
    }

    /// <summary>Counts lines in <c>.memory/MEMORY.md</c> (0 when missing or unreadable).</summary>
    public static int CountMemoryLines(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return 0;
        }

        var path = ScratchFolder.MemoryPath(folder, ScratchFolder.MemoryFileName);
        if (!File.Exists(path))
        {
            return 0;
        }

        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            var count = 0;
            while (reader.ReadLine() is not null)
            {
                count++;
            }

            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Appends a warning when <c>.memory/MEMORY.md</c> exceeds <see cref="MaxMemoryLines"/> after cleanup.</summary>
    public static string AppendMemoryLineLimitWarning(string folder, string? resultText)
    {
        var baseText = resultText ?? string.Empty;
        var lineCount = CountMemoryLines(folder);
        if (lineCount <= MaxMemoryLines)
        {
            return baseText;
        }

        var warning = $"경고: MEMORY.md가 {lineCount}줄로 {MaxMemoryLines}줄 제한을 초과했습니다.";
        return string.IsNullOrWhiteSpace(baseText) ? warning : $"{baseText} ({warning})";
    }

    /// <summary>
    /// True when MEMORY.md, daily notes, other work files, or session activity changed after <paramref name="since"/>.
    /// Pylon-owned harness files, bot.json, and cleanup-notes.md are ignored; the cleanup run's own writes
    /// are excluded by <c>LastCompletedAt</c>.
    /// </summary>
    public static bool HasActivitySince(
        string folder,
        DateTimeOffset since,
        string? projectId = null,
        string? stateFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return false;
        }

        var sinceUtc = since.UtcDateTime;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (ShouldIgnore(folder, file))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) > sinceUtc)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked file still counts as recent activity rather than a silent skip.
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        return HasSessionActivitySince(projectId, stateFilePath, since);
    }

    public static DateTimeOffset ActivityCutoff(
        DateTimeOffset now,
        DateTimeOffset? lastCompletedAt,
        DateTimeOffset? lastRunAt = null,
        DateTimeOffset? enabledAt = null,
        DateTimeOffset? lastAttemptedAt = null)
    {
        DateTimeOffset? latest = null;
        if (lastCompletedAt is { } completed)
        {
            latest = completed;
        }

        if (lastRunAt is { } last && (latest is null || last > latest.Value))
        {
            latest = last;
        }

        if (lastAttemptedAt is { } attempted && (latest is null || attempted > latest.Value))
        {
            latest = attempted;
        }

        if (latest is { } cutoff)
        {
            return cutoff;
        }

        if (enabledAt is { } enabled)
        {
            var anchor = enabled <= now ? enabled : now;
            var enabledDay = anchor.ToLocalTime().Date;
            return new DateTimeOffset(enabledDay, TimeZoneInfo.Local.GetUtcOffset(enabledDay));
        }

        return now - TimeSpan.FromDays(1);
    }

    public static string FormatRecordStatus(DailyMemoryCleanupRecord record, DateTimeOffset now)
    {
        if (record.LastRunAt is { } succeeded)
        {
            return FormatLastStatus(succeeded, now);
        }

        if (IsFailureResult(record.LastResult))
        {
            return "마지막 정리: 실패";
        }

        return "마지막 정리: 안 함";
    }

    public static string FormatLastStatus(DateTimeOffset? lastRunAt, DateTimeOffset now)
    {
        if (lastRunAt is not { } at)
        {
            return "마지막 정리: 안 함";
        }

        var local = at.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today)
        {
            return $"마지막 정리: 오늘 {time}";
        }

        if (local.Date == today.AddDays(-1))
        {
            return $"마지막 정리: 어제 {time}";
        }

        return $"마지막 정리: {local.ToString("M/d HH:mm", CultureInfo.InvariantCulture)}";
    }

    public static string LockKey(string folder) =>
        "daily-memory-cleanup|" + WorkspacePath.Normalize(folder).ToLowerInvariant();

    public static bool IsSupportedAgent(string? agent)
    {
        var key = (agent ?? string.Empty).Trim().ToLowerInvariant();
        return key is "" or "claude" or "claude-code" or "codex" or "openai-codex" or "agy" or "antigravity" or "antigravity-cli";
    }

    private static bool IsFailureResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return false;
        }

        return result.Contains("실패", StringComparison.Ordinal)
               || result.Contains("중단", StringComparison.Ordinal)
               || result.Contains("시작하지 못함", StringComparison.Ordinal)
               || result.Contains("시간 초과", StringComparison.Ordinal)
               || result.Contains("알 수 없음", StringComparison.Ordinal);
    }

    private static string? _storeFilePath;

    public static string StoreFilePath =>
        string.IsNullOrWhiteSpace(_storeFilePath)
            ? Path.Combine(PylonPaths.UserRootDirectory, "daily-memory-cleanup.json")
            : _storeFilePath;

    public static void UseStoreFile(string? filePath) =>
        _storeFilePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);

    public static DailyMemoryCleanupStore OpenStore() => new(StoreFilePath);

    private static bool ShouldIgnore(string folder, string file)
    {
        var relative = Path.GetRelativePath(folder, file);
        if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            return true;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length == 1 && IgnoredRootFiles.Contains(parts[0]))
        {
            return true;
        }

        return parts.Length == 2
               && string.Equals(parts[0], ScratchFolder.MemoryDirectoryName, StringComparison.OrdinalIgnoreCase)
               && IsIgnoredMemoryFile(parts[1]);
    }

    private static bool IsIgnoredMemoryFile(string fileName) =>
        string.Equals(fileName, ScratchFolder.BotFileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, NotesFileName, StringComparison.OrdinalIgnoreCase)
        || (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && (fileName.StartsWith(NotesFileName + ".", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith(ScratchFolder.BotFileName + ".", StringComparison.OrdinalIgnoreCase)));

    private static bool HasSessionActivitySince(string? projectId, string? stateFilePath, DateTimeOffset since)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(stateFilePath))
        {
            return false;
        }

        try
        {
            if (!SessionJournalStore.TryCopyRecords(stateFilePath, out var records))
            {
                return false;
            }

            return records.Any(record =>
                string.Equals(record.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
                && record.At > since);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Last-run bookkeeping kept next to automations.json so an edit-permission agent cannot rewrite it.</summary>
public sealed record DailyMemoryCleanupRecord(
    DateTimeOffset? EnabledAt = null,
    DateTimeOffset? LastDueAt = null,
    DateTimeOffset? LastRunAt = null,
    DateTimeOffset? LastCompletedAt = null,
    DateTimeOffset? LastSucceededDueAt = null,
    string? LastResult = null,
    string? ActiveRunId = null,
    DateTimeOffset? ActiveRunStartedAt = null,
    DateTimeOffset? LastAttemptedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? PendingNormalizationDueAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PendingNormalizationResult = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CleanupNoteItem>? PendingNormalizationBeforeNotes = null);

public sealed class DailyMemoryCleanupStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private Dictionary<string, DailyMemoryCleanupRecord>? _records;
    private DateTime _loadedWriteTimeUtc;

    public DailyMemoryCleanupStore(string filePath)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }

    public bool TryGet(string folder, out DailyMemoryCleanupRecord record)
    {
        var found = new DailyMemoryCleanupRecord();
        var ok = false;
        WithLock(() =>
        {
            if (!TryLoadLocked(force: false, out var records, out _))
            {
                return true;
            }

            found = records.TryGetValue(Key(folder), out var existing) ? existing : new DailyMemoryCleanupRecord();
            ok = true;
            return true;
        });
        record = found;
        return ok;
    }

    public DailyMemoryCleanupRecord Get(string folder) =>
        TryGet(folder, out var record) ? record : new DailyMemoryCleanupRecord();

    public DailyMemoryCleanupRecord Update(string folder, Func<DailyMemoryCleanupRecord, DailyMemoryCleanupRecord> change)
    {
        DailyMemoryCleanupRecord? next = null;
        WithLock(() =>
        {
            if (!TryLoadLocked(force: true, out var loaded, out var readError)
                && readError is IOException or UnauthorizedAccessException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(readError).Throw();
            }

            var records = new Dictionary<string, DailyMemoryCleanupRecord>(loaded, StringComparer.OrdinalIgnoreCase);
            var key = Key(folder);
            next = change(records.TryGetValue(key, out var current) ? current : new DailyMemoryCleanupRecord());
            records[key] = next;
            Save(records);
            return true;
        });
        return next ?? new DailyMemoryCleanupRecord();
    }

    public void NoteEnabled(string folder, DateTimeOffset now) =>
        Update(folder, r => r with { EnabledAt = now });

    public void Remove(string folder)
    {
        WithLock(() =>
        {
            if (!TryLoadLocked(force: true, out var loaded, out var readError)
                && readError is IOException or UnauthorizedAccessException)
            {
                return true;
            }

            var records = new Dictionary<string, DailyMemoryCleanupRecord>(loaded, StringComparer.OrdinalIgnoreCase);
            if (!records.Remove(Key(folder)))
            {
                return true;
            }

            Save(records);
            return true;
        });
    }

    public bool TrySnapshot(out IReadOnlyDictionary<string, DailyMemoryCleanupRecord> snapshot)
    {
        Dictionary<string, DailyMemoryCleanupRecord>? copy = null;
        var ok = false;
        WithLock(() =>
        {
            if (!TryLoadLocked(force: true, out var loaded, out _))
            {
                return true;
            }

            copy = new Dictionary<string, DailyMemoryCleanupRecord>(loaded, StringComparer.OrdinalIgnoreCase);
            ok = true;
            return true;
        });
        snapshot = copy ?? new Dictionary<string, DailyMemoryCleanupRecord>(StringComparer.OrdinalIgnoreCase);
        return ok;
    }

    public IReadOnlyDictionary<string, DailyMemoryCleanupRecord> Snapshot() =>
        TrySnapshot(out var snapshot)
            ? snapshot
            : new Dictionary<string, DailyMemoryCleanupRecord>(StringComparer.OrdinalIgnoreCase);

    private bool TryLoadLocked(bool force, out Dictionary<string, DailyMemoryCleanupRecord> records, out Exception? error)
    {
        error = null;
        if (!File.Exists(FilePath))
        {
            if (_records is null || _loadedWriteTimeUtc != DateTime.MinValue)
            {
                _records = new Dictionary<string, DailyMemoryCleanupRecord>(StringComparer.OrdinalIgnoreCase);
                _loadedWriteTimeUtc = DateTime.MinValue;
            }

            records = _records;
            return true;
        }

        var writeTime = File.GetLastWriteTimeUtc(FilePath);
        if (!force && _records is not null && writeTime == _loadedWriteTimeUtc)
        {
            records = _records;
            return true;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, DailyMemoryCleanupRecord>>(File.ReadAllText(FilePath), Json);
            _records = parsed is null
                ? new Dictionary<string, DailyMemoryCleanupRecord>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DailyMemoryCleanupRecord>(parsed, StringComparer.OrdinalIgnoreCase);
            _loadedWriteTimeUtc = writeTime;
            records = _records;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Never cache an empty dictionary pinned to the current write time on a transient read failure.
            _records = null;
            _loadedWriteTimeUtc = DateTime.MinValue;
            records = new Dictionary<string, DailyMemoryCleanupRecord>(StringComparer.OrdinalIgnoreCase);
            error = ex;
            return false;
        }
    }

    private void Save(Dictionary<string, DailyMemoryCleanupRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(records, Json));
        _records = records;
        _loadedWriteTimeUtc = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
    }

    private bool WithLock(Func<bool> action)
    {
        lock (_sync)
        {
            var mutexName = MutexName(FilePath);
            using var mutex = new Mutex(initiallyOwned: false, mutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(3));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                return acquired && action();
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
                }
            }
        }
    }

    private static string MutexName(string filePath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(filePath).ToLowerInvariant())));
        return @"Local\pylon-daily-memory-" + hash[..16];
    }

    private static string Key(string folder) => WorkspacePath.Normalize(folder).ToLowerInvariant();
}
