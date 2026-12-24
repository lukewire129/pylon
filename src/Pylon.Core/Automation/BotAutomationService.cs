using System.Globalization;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>What Pylon remembers about one automation. Kept in ~/.pylon/automations.json, outside the bot folder.</summary>
public sealed record AutomationRecord(
    string? ApprovedHash = null,
    string? DeclinedHash = null,
    DateTimeOffset? EnabledAt = null,
    DateTimeOffset? LastRunAt = null,
    string? LastResult = null,
    string? LastRunFile = null,
    DateTimeOffset? DeferredUntil = null,
    DateTimeOffset? SnoozedUntil = null,
    string? ActiveRunId = null,
    DateTimeOffset? ActiveRunStartedAt = null,
    DateTimeOffset? LastDueAt = null);

/// <summary>
/// The approvals and last runs of every automation. The file lives outside the bot folders on purpose: an agent
/// running with "edit" permission can write inside its bot folder, and it must not be able to approve itself.
/// </summary>
public sealed class AutomationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private Dictionary<string, AutomationRecord>? _records;
    private DateTime _loadedWriteTimeUtc;

    public string FilePath { get; }

    public AutomationStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(PylonPaths.UserRootDirectory, "automations.json");
    }

    public AutomationRecord Get(string key)
    {
        lock (_sync)
        {
            return Load().TryGetValue(key, out var record) ? record : new AutomationRecord();
        }
    }

    public IReadOnlyDictionary<string, AutomationRecord> Snapshot()
    {
        lock (_sync)
        {
            return new Dictionary<string, AutomationRecord>(Load(), StringComparer.Ordinal);
        }
    }

    public AutomationRecord Update(string key, Func<AutomationRecord, AutomationRecord> change)
    {
        lock (_sync)
        {
            var records = Load();
            var next = change(records.TryGetValue(key, out var current) ? current : new AutomationRecord());
            records[key] = next;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(records, Json));
            _loadedWriteTimeUtc = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
            return next;
        }
    }

    private Dictionary<string, AutomationRecord> Load()
    {
        var writeTime = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
        if (_records is not null && writeTime == _loadedWriteTimeUtc)
        {
            return _records;
        }

        try
        {
            if (File.Exists(FilePath))
            {
                _records = JsonSerializer.Deserialize<Dictionary<string, AutomationRecord>>(File.ReadAllText(FilePath), Json);
            }
            else
            {
                _records = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file means "nothing approved": every automation asks again rather than running unasked.
            _records = null;
        }

        _loadedWriteTimeUtc = writeTime;
        return _records ??= new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
    }
}

/// <summary>One automation as the user sees it: the file plus what Pylon knows about it.</summary>
public sealed record AutomationInfo(
    AutomationDefinition Definition,
    bool IsApproved,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    string? LastResult,
    string? LastRunFile,
    bool IsRunning,
    bool IsDeferred = false)
{
    public string StatusText => !Definition.IsValid ? $"쓸 수 없음: {Definition.Error}"
        : IsRunning ? "실행 중"
        : !IsApproved ? "꺼짐"
        : NextRunAt is { } next
            ? (IsDeferred
                ? $"미뤄짐 · {next.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)}"
                : $"다음 실행 {next.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)}")
        : Definition.Schedule.Describe();
}

/// <summary>
/// Runs the automations of the bots (pinned scratch pads). An automation is a file the bot or the user wrote in the
/// bot's folder; it runs only after the user approved that exact file, and each run is one unattended agent run
/// in the bot's folder. Scheduling is owned by the background core; GUI and TUI only read status and queue approvals.
/// </summary>
public sealed class BotAutomationService
{
    private const int KeptRunFiles = 60;
    internal static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(2);

    private readonly IWorkspaceStateService _state;
    private readonly AutomationStore _store;
    private readonly IAutomationRunner _runner;
    private readonly Func<DateTimeOffset> _now;
    private readonly AutomationRuntimeStore _runtime;
    private readonly AutomationApprovalQueue _approvals;
    private readonly AutomationUsageLedger _usage;
    private readonly AutomationRunLock _locks;
    private readonly BackgroundCoreSettingsStore _settings;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly HashSet<string> _moving = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _lastDeferredState = new(StringComparer.Ordinal);
    private int _ticking;

    public BotAutomationService(
        IWorkspaceStateService state,
        AutomationStore? store = null,
        IAutomationRunner? runner = null,
        Func<DateTimeOffset>? now = null,
        AutomationRuntimeStore? runtime = null,
        AutomationApprovalQueue? approvals = null,
        AutomationUsageLedger? usage = null,
        AutomationRunLock? locks = null,
        BackgroundCoreSettingsStore? settings = null)
    {
        _state = state;
        _store = store ?? new AutomationStore();
        _runner = runner ?? new AutomationRunner();
        _now = now ?? (() => DateTimeOffset.Now);
        _runtime = runtime ?? new AutomationRuntimeStore(AutomationSidecarPaths.Runtime(_store.FilePath));
        _approvals = approvals ?? new AutomationApprovalQueue(AutomationSidecarPaths.Approvals(_store.FilePath));
        _usage = usage ?? new AutomationUsageLedger(AutomationSidecarPaths.Usage(_store.FilePath), _now);
        _locks = locks ?? new AutomationRunLock(AutomationSidecarPaths.Locks(_store.FilePath));
        _settings = settings ?? new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(_store.FilePath));
    }

    public AutomationStore Store => _store;
    public AutomationRuntimeStore Runtime => _runtime;
    public AutomationApprovalQueue Approvals => _approvals;
    public AutomationUsageLedger Usage => _usage;
    public BackgroundCoreSettingsStore Settings => _settings;
    public AutomationRuntimeSnapshot ReadRuntime() => _runtime.Read();
    public IReadOnlyList<AutomationApprovalRequest> PendingApprovals() => _approvals.List();

    /// <summary>
    /// Asks the user whether a new or changed automation may run (title, message). Set by the window; it is called
    /// from a worker thread. While it is null nothing gets approved, so nothing scheduled runs.
    /// </summary>
    public Func<string, string, bool>? ConfirmApproval { get; set; }

    /// <summary>Raised after an approval or a run changed what <see cref="List"/> returns.</summary>
    public event Action? Changed;

    /// <summary>Lets the GUI refresh after the background core wrote new status.</summary>
    public void NotifyExternalChange() => Changed?.Invoke();

    /// <summary>
    /// Opens a workspace's terminal for an automation with a <c>workspace</c>. Set by the window; while it is null
    /// such an automation cannot start and its run says so.
    /// </summary>
    public IAutomationTerminal? Terminal { get; set; }

    /// <summary>The workspaces an automation may run in: registered folders that are not scratch pads.</summary>
    public IReadOnlyList<ProjectModel> Workspaces() => _state.GetAllProjects()
        .Where(p => p.IsRealPath
                    && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>
    /// Saves what the user set in the automation editor. The user writing it in Pylon is the approval of that exact
    /// file, so with <paramref name="switchOn"/> it is on at once; without it, it stays off and is not asked about.
    /// </summary>
    public (AutomationDefinition? Definition, string? Error) Save(ProjectModel bot, AutomationDraft draft, string? previousName, bool switchOn)
    {
        var (definition, error) = AutomationFiles.Save(bot.RootPath, draft, previousName);
        if (definition is null)
        {
            return (null, error);
        }

        if (switchOn)
        {
            Approve(definition);
        }
        else
        {
            Disable(definition);
        }

        return (definition, null);
    }

    /// <summary>Deletes the automation's file. Its past run records stay in the bot's memory folder.</summary>
    public string? Delete(AutomationDefinition definition)
    {
        try
        {
            File.Delete(definition.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"파일을 지우지 못했습니다: {ex.Message}";
        }

        _store.Update(definition.Key, r => r with
        {
            ApprovedHash = null,
            DeclinedHash = null,
            DeferredUntil = null,
            SnoozedUntil = null
        });
        Changed?.Invoke();
        return null;
    }

    /// <summary>Other pinned scratch pads that this bot's automations can be migrated to.</summary>
    public IReadOnlyList<ProjectModel> OtherBots(ProjectModel sourceBot) =>
        Bots()
            .Where(b => !WorkspacePath.IsSame(b.RootPath, sourceBot.RootPath))
            .OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>
    /// Migrates an automation file, its execution history, and its approval/schedule state to another pinned scratch pad.
    /// </summary>
    public (AutomationDefinition? Moved, string? Error) Move(ProjectModel sourceBot, AutomationDefinition definition, ProjectModel targetBot)
    {
        if (WorkspacePath.IsSame(sourceBot.RootPath, targetBot.RootPath))
        {
            return (null, "같은 낙서장으로는 이관할 수 없습니다.");
        }

        if (!Directory.Exists(targetBot.RootPath) || !ScratchFolder.IsPinned(targetBot.RootPath))
        {
            return (null, $"'{targetBot.Name}'은(는) 고정된 낙서장이 아닙니다. 먼저 고정한 뒤 이관해 주세요.");
        }

        var targetFolder = AutomationFiles.FolderOf(targetBot.RootPath);
        var targetFile = Path.Combine(targetFolder, definition.Name + ".md");
        var targetKey = $"{WorkspacePath.Normalize(targetBot.RootPath).ToLowerInvariant()}|{definition.Name.ToLowerInvariant()}";

        lock (_running)
        {
            if (_running.Contains(definition.Key) || _moving.Contains(definition.Key) || _moving.Contains(targetKey))
            {
                return (null, "실행 중이거나 이관 중인 자동화는 이관할 수 없습니다. 끝난 뒤 다시 시도해 주세요.");
            }

            _moving.Add(definition.Key);
            _moving.Add(targetKey);
        }

        try
        {
            if (!File.Exists(definition.FilePath))
            {
                return (null, $"자동화 파일을 찾을 수 없습니다: {definition.Name}");
            }

            if (File.Exists(targetFile))
            {
                return (null, $"'{targetBot.Name}' 낙서장에 '{definition.Name}' 자동화가 이미 있습니다.");
            }

            string sourceText;
            try
            {
                sourceText = File.ReadAllText(definition.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, $"자동화 파일을 읽지 못했습니다: {ex.Message}");
            }

            var moved = AutomationFiles.Parse(targetBot.RootPath, targetFile, sourceText);
            var oldRecord = _store.Get(definition.Key);

            // Persist the migrated approval/schedule/deferral state under the destination key BEFORE
            // moving the file on disk, so a concurrent TickAsync pass can never see the moved file as
            // unapproved and prompt/reset its approval or deferral state.
            _store.Update(moved.Key, _ => oldRecord);

            try
            {
                Directory.CreateDirectory(targetFolder);
                File.Move(definition.FilePath, targetFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _store.Update(moved.Key, _ => new AutomationRecord());
                return (null, $"자동화 파일을 옮기지 못했습니다: {ex.Message}");
            }

            AutomationHistoryStore.MoveHistory(sourceBot.RootPath, targetBot.RootPath, definition.Name);

            var movedLastRunFile = oldRecord.LastRunFile is { Length: > 0 } oldFile
                ? Path.Combine(AutomationHistoryStore.RunsFolder(targetBot.RootPath, definition.Name), Path.GetFileName(oldFile))
                : null;
            if (movedLastRunFile is not null && !File.Exists(movedLastRunFile))
            {
                movedLastRunFile = null;
            }

            _store.Update(moved.Key, r => r with { LastRunFile = movedLastRunFile });
            _store.Update(definition.Key, _ => new AutomationRecord());
            Changed?.Invoke();
            return (moved, null);
        }
        finally
        {
            lock (_running)
            {
                _moving.Remove(definition.Key);
                _moving.Remove(targetKey);
            }
        }
    }

    /// <summary>Skips remaining scheduled runs for today so the next run happens starting tomorrow (or the next matching day).</summary>
    public DateTimeOffset? DeferToday(AutomationDefinition definition) => DeferDays(definition, 1);

    /// <summary>Skips scheduled runs for <paramref name="days"/> calendar days (1 = skip today, 3 = skip 3 days, etc.).</summary>
    public DateTimeOffset? DeferDays(AutomationDefinition definition, int days)
    {
        if (!definition.IsValid || definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return null;
        }

        var count = Math.Max(1, days);
        var localToday = _now().ToLocalTime().Date;
        var resumeDay = localToday.AddDays(count);
        var until = new DateTimeOffset(resumeDay, TimeZoneInfo.Local.GetUtcOffset(resumeDay)).AddTicks(-1);
        var updated = _store.Update(definition.Key, r => r with { DeferredUntil = until, SnoozedUntil = null });
        Changed?.Invoke();
        return NextRun(definition, updated);
    }

    /// <summary>Skips only the single upcoming scheduled occurrence and moves to the one after it.</summary>
    public DateTimeOffset? SkipNext(AutomationDefinition definition)
    {
        if (!definition.IsValid || definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return null;
        }

        var current = _store.Get(definition.Key);
        var next = NextRun(definition, current);
        if (next is null)
        {
            return null;
        }

        var now = _now();
        var until = next.Value > now ? next.Value : now;
        var updated = _store.Update(definition.Key, r => r with { DeferredUntil = until, SnoozedUntil = null });
        Changed?.Invoke();
        return NextRun(definition, updated);
    }

    /// <summary>Postpones the upcoming run by <paramref name="duration"/> (e.g. +1h or +3h) instead of skipping to tomorrow.</summary>
    public DateTimeOffset? Snooze(AutomationDefinition definition, TimeSpan duration)
    {
        if (!definition.IsValid || definition.Schedule.Kind == AutomationScheduleKind.Manual || duration <= TimeSpan.Zero)
        {
            return null;
        }

        var now = _now();
        var current = _store.Get(definition.Key);
        var next = NextRun(definition, current);
        var anchor = next is { } n && n > now ? n : now;
        var target = anchor + duration;
        var updated = _store.Update(definition.Key, r => r with { SnoozedUntil = target });
        Changed?.Invoke();
        return NextRun(definition, updated);
    }

    /// <summary>
    /// Returns the next run time that <see cref="PullEarlier"/> would move to, or null when the automation is already
    /// at its earliest upcoming scheduled run.
    /// </summary>
    public DateTimeOffset? PreviewPullEarlier(AutomationDefinition definition)
    {
        var current = _store.Get(definition.Key);
        return ComputePullEarlier(definition, current, _now()).TargetNext;
    }

    /// <summary>
    /// Pulls a deferred or snoozed automation earlier by one scheduled occurrence (or 1 hour for an active snooze),
    /// never moving earlier than the earliest upcoming regular occurrence.
    /// </summary>
    public DateTimeOffset? PullEarlier(AutomationDefinition definition)
    {
        var current = _store.Get(definition.Key);
        var (targetNext, updatedRecord) = ComputePullEarlier(definition, current, _now());
        if (updatedRecord is null)
        {
            return NextRun(definition, current);
        }

        _store.Update(definition.Key, _ => updatedRecord);
        Changed?.Invoke();
        return targetNext;
    }

    /// <summary>
    /// Clears any active deferral or snooze so the automation returns to its regular schedule without triggering
    /// already-passed occurrences immediately.
    /// </summary>
    public void ClearDeferral(AutomationDefinition definition)
    {
        var now = _now();
        _store.Update(definition.Key, r =>
        {
            var normalNext = NextRun(definition, r with { DeferredUntil = null, SnoozedUntil = null });
            return ClearDeferralRecord(r, normalNext, now);
        });
        Changed?.Invoke();
    }

    /// <summary>A bot is a pinned scratch pad: a throwaway pad is deleted when closed, so it gets no schedule.</summary>
    public IReadOnlyList<ProjectModel> Bots() => _state.GetAllProjects()
        .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(p.RootPath)
                    && ScratchFolder.IsPinned(p.RootPath))
        .ToList();

    public IReadOnlyList<AutomationInfo> List(string botFolder) =>
        AutomationFiles.Scan(botFolder).Select(Describe).ToList();

    public AutomationInfo? Get(string botFolder, string automationName) =>
        AutomationFiles.Scan(botFolder)
            .Where(d => string.Equals(d.Name, automationName, StringComparison.OrdinalIgnoreCase))
            .Select(Describe)
            .FirstOrDefault();

    public IReadOnlyList<AutomationRunHistoryEntry> ReadHistory(string botFolder, string automationName) =>
        AutomationHistoryStore.Read(botFolder, automationName);

    private AutomationInfo Describe(AutomationDefinition definition)
    {
        var record = _store.Get(definition.Key);
        var approved = definition.IsValid && record.ApprovedHash == definition.Hash;
        bool running;
        lock (_running)
        {
            running = _running.Contains(definition.Key) || _locks.IsHeld(LockKey(definition.Key));
        }

        var now = _now();
        var nextRun = approved ? NextRun(definition, record) : null;
        var isDeferred = approved && IsCurrentlyDeferred(definition, record, nextRun, now);
        lock (_running)
        {
            _lastDeferredState[definition.Key] = isDeferred;
        }

        return new AutomationInfo(
            definition,
            approved,
            nextRun,
            record.LastRunAt,
            record.LastResult,
            record.LastRunFile is { } file && File.Exists(file) ? file : null,
            running,
            isDeferred);
    }

    private static DateTimeOffset? BaseFrom(AutomationRecord record) =>
        record.LastRunAt is { } last && record.EnabledAt is { } on ? (last > on ? last : on)
        : record.LastRunAt ?? record.EnabledAt;

    private static DateTimeOffset? EarliestUpcoming(AutomationDefinition definition, DateTimeOffset? normalNext, DateTimeOffset now) =>
        normalNext is { } n && n > now
            ? n
            : definition.Schedule.NextAfter(now);

    private static AutomationRecord ClearDeferralRecord(AutomationRecord record, DateTimeOffset? normalNext, DateTimeOffset now) =>
        normalNext is { } n && n <= now
            ? record with { DeferredUntil = now, SnoozedUntil = null }
            : record with { DeferredUntil = null, SnoozedUntil = null };

    private static bool IsCurrentlyDeferred(
        AutomationDefinition definition,
        AutomationRecord record,
        DateTimeOffset? nextRun,
        DateTimeOffset now)
    {
        if (nextRun is null || definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return false;
        }

        if (record.SnoozedUntil is { } snoozed && snoozed > now && nextRun.Value == snoozed)
        {
            return true;
        }

        if (record.DeferredUntil is { } deferred && deferred > now)
        {
            var normalNext = NextRun(definition, record with { DeferredUntil = null, SnoozedUntil = null });
            var earliest = EarliestUpcoming(definition, normalNext, now);
            return earliest is null || nextRun.Value > earliest.Value;
        }

        return false;
    }

    private static (DateTimeOffset? TargetNext, AutomationRecord? UpdatedRecord) ComputePullEarlier(
        AutomationDefinition definition,
        AutomationRecord record,
        DateTimeOffset now)
    {
        if (!definition.IsValid || definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return (null, null);
        }

        var currentNext = NextRun(definition, record);
        if (currentNext is null)
        {
            return (null, null);
        }

        var scheduled = NextRun(definition, record with { SnoozedUntil = null });
        if (record.SnoozedUntil is { } snoozed &&
            snoozed > now &&
            (scheduled is null || snoozed > scheduled.Value) &&
            currentNext.Value == snoozed)
        {
            var oneHourEarlier = snoozed - TimeSpan.FromHours(1);
            if (scheduled is { } sched && sched > now)
            {
                if (oneHourEarlier <= sched)
                {
                    return (sched, record with { SnoozedUntil = null });
                }

                return (oneHourEarlier, record with { SnoozedUntil = oneHourEarlier });
            }

            if (oneHourEarlier > now)
            {
                return (oneHourEarlier, record with { SnoozedUntil = oneHourEarlier });
            }

            return (null, null);
        }

        var normalNext = NextRun(definition, record with { DeferredUntil = null, SnoozedUntil = null });
        var earliest = EarliestUpcoming(definition, normalNext, now);
        if (earliest is null || currentNext.Value <= earliest.Value)
        {
            return (null, null);
        }

        var previous = definition.Schedule.PreviousBefore(currentNext.Value);
        if (previous is null || previous.Value <= earliest.Value)
        {
            var cleared = ClearDeferralRecord(record, normalNext, now);
            return (NextRun(definition, cleared), cleared);
        }

        var anchor = definition.Schedule.PreviousBefore(previous.Value);
        var baseFrom = BaseFrom(record);
        if (anchor is null || (baseFrom is { } bf && anchor.Value <= bf))
        {
            var cleared = ClearDeferralRecord(record, normalNext, now);
            return (NextRun(definition, cleared), cleared);
        }

        var updated = record with { DeferredUntil = anchor.Value, SnoozedUntil = null };
        return (NextRun(definition, updated), updated);
    }

    private static DateTimeOffset? NextRun(AutomationDefinition definition, AutomationRecord record)
    {
        if (definition.Schedule.Kind == AutomationScheduleKind.Manual)
        {
            return null;
        }

        // Counted from the later of "last ran" and "switched on": switching on must not run something at once
        // just because its time of day already passed today.
        var baseFrom = BaseFrom(record);
        if (baseFrom is null)
        {
            return null;
        }

        var effectiveFrom = record.DeferredUntil is { } deferred && deferred > baseFrom.Value
            ? deferred
            : baseFrom.Value;
        var scheduled = definition.Schedule.NextAfter(effectiveFrom);
        if (scheduled is null)
        {
            return null;
        }

        if (record.SnoozedUntil is { } snoozed && snoozed > baseFrom.Value && snoozed > scheduled.Value)
        {
            return snoozed;
        }

        return scheduled;
    }

    private bool IsMoving(string key)
    {
        lock (_running)
        {
            return _moving.Contains(key);
        }
    }

    /// <summary>Switches the automation on as it is written now. A later edit of the file needs a new approval.</summary>
    public void Approve(AutomationDefinition definition)
    {
        if (!definition.IsValid)
        {
            return;
        }

        var now = _now();
        _store.Update(definition.Key, r => r with
        {
            ApprovedHash = definition.Hash,
            DeclinedHash = null,
            EnabledAt = now,
            DeferredUntil = null,
            SnoozedUntil = null
        });
        _approvals.Remove(definition.Key);
        PublishRuntime();
        Changed?.Invoke();
    }

    /// <summary>Switches it off, and remembers the user said no to this version so it is not asked again.</summary>
    public void Disable(AutomationDefinition definition)
    {
        _store.Update(definition.Key, r => r with { ApprovedHash = null, DeclinedHash = definition.Hash });
        _approvals.Remove(definition.Key);
        PublishRuntime();
        Changed?.Invoke();
    }

    /// <summary>
    /// Marks leftover in-progress runs as interrupted. Called when the background core starts, before any new tick.
    /// A lost completion signal is never recorded as success.
    /// </summary>
    public void RecoverInterruptedRuns()
    {
        var held = _locks.List().ToDictionary(item => item.Key, item => item, StringComparer.OrdinalIgnoreCase);
        foreach (var bot in Bots())
        {
            foreach (var definition in AutomationFiles.Scan(bot.RootPath))
            {
                var record = _store.Get(definition.Key);
                var lockName = Path.GetFileNameWithoutExtension(_locks.PathFor(definition.Key));
                var hasLock = held.TryGetValue(lockName, out var heldLock);
                if (!hasLock && record.ActiveRunId is null)
                {
                    continue;
                }

                var startedAt = hasLock && heldLock.StartedAt != DateTimeOffset.MinValue
                    ? heldLock.StartedAt
                    : record.ActiveRunStartedAt ?? _now();
                RecordInterrupted(definition, startedAt, record.ActiveRunId ?? heldLock.RunId);
                _locks.Release(definition.Key);
            }
        }

        PublishRuntime();
        Changed?.Invoke();
    }

    /// <summary>
    /// One pass: queues or asks about new automations, then runs what is due, one at a time.
    /// Meant to be called on a timer; a pass that is still running makes the next call return at once.
    /// </summary>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0)
        {
            return;
        }

        var deferredStateChanged = false;
        try
        {
            foreach (var bot in Bots())
            {
                foreach (var definition in AutomationFiles.Scan(bot.RootPath).Where(d => d.IsValid))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsMoving(definition.Key))
                    {
                        continue;
                    }

                    var record = _store.Get(definition.Key);
                    if (record.ApprovedHash != definition.Hash)
                    {
                        if (record.DeclinedHash == definition.Hash)
                        {
                            _approvals.Remove(definition.Key);
                            continue;
                        }

                        var message = ApprovalMessage(bot, definition, changed: record.ApprovedHash is not null);
                        if (ConfirmApproval is not { } confirm)
                        {
                            _approvals.Enqueue(new AutomationApprovalRequest(
                                definition.Key, bot.RootPath, bot.Name, definition.Name, definition.Hash, message, _now()));
                            continue;
                        }

                        var accepted = confirm("자동화 켜기", message);

                        // Re-verify the file and store after the modal prompt: it may have been moved,
                        // edited, or already approved while waiting for the user's answer.
                        if (IsMoving(definition.Key) || !File.Exists(definition.FilePath))
                        {
                            continue;
                        }

                        var latestRecord = _store.Get(definition.Key);
                        if (latestRecord.ApprovedHash == definition.Hash)
                        {
                            _approvals.Remove(definition.Key);
                            continue;
                        }

                        if (accepted)
                        {
                            Approve(definition);
                        }
                        else
                        {
                            Disable(definition);
                        }

                        continue; // just switched on: its first run is at its next time, not now
                    }

                    _approvals.Remove(definition.Key);

                    var now = _now();
                    var nextRun = NextRun(definition, record);
                    var currentlyDeferred = IsCurrentlyDeferred(definition, record, nextRun, now);
                    lock (_running)
                    {
                        if (_lastDeferredState.TryGetValue(definition.Key, out var wasDeferred) && wasDeferred != currentlyDeferred)
                        {
                            deferredStateChanged = true;
                        }

                        _lastDeferredState[definition.Key] = currentlyDeferred;
                    }

                    if (nextRun is { } due && due <= now)
                    {
                        if (ShouldSkipMissed(definition, due, now))
                        {
                            RecordSkippedMiss(bot, definition, due);
                            continue;
                        }

                        await RunAsync(bot, definition, cancellationToken, due).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
            PublishRuntime();
        }

        if (deferredStateChanged)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>True when any approved automation still needs the background core to stay alive.</summary>
    public bool HasEnabledAutomations()
    {
        foreach (var bot in Bots())
        {
            foreach (var definition in AutomationFiles.Scan(bot.RootPath).Where(d => d.IsValid))
            {
                var record = _store.Get(definition.Key);
                if (record.ApprovedHash == definition.Hash)
                {
                    return true;
                }
            }
        }

        return _approvals.List().Count > 0 || _runtime.Read().RunningCount > 0;
    }

    /// <summary>
    /// Asks the user about this automation right now (the "켜기" menu item) and switches it on or leaves it off.
    /// False when there is nobody to ask or the answer was no.
    /// </summary>
    public bool RequestApproval(ProjectModel bot, AutomationDefinition definition)
    {
        if (!definition.IsValid || ConfirmApproval is not { } confirm)
        {
            return false;
        }

        var record = _store.Get(definition.Key);
        if (!confirm("자동화 켜기", ApprovalMessage(bot, definition, changed: record.ApprovedHash is not null && record.ApprovedHash != definition.Hash)))
        {
            return false;
        }

        Approve(definition);
        return true;
    }

    private static string ApprovalMessage(ProjectModel bot, AutomationDefinition definition, bool changed)
    {
        var prompt = definition.Prompt.Length > 600 ? definition.Prompt[..600] + "…" : definition.Prompt;
        return $"""
            봇 '{bot.Name}'의 자동화 '{definition.Name}'{(changed ? "이(가) 바뀌었습니다. 다시 켤까요?" : "을(를) 켤까요?")}

            언제: {definition.Schedule.Describe()}
            어디서: {definition.PlaceText}
            권한: {definition.PermissionText}

            할 일:
            {prompt}

            {(definition.RunsInWorkspace
                ? "켜면 정해진 때에 그 작업공간의 터미널을 열고 이 봇의 에이전트를 시작합니다. 백그라운드 코어가 켜져 있으면 GUI를 닫아도 실행됩니다."
                : "켜면 정해진 때에 이 봇을 혼자 실행합니다. 백그라운드 코어가 켜져 있으면 GUI를 닫아도 실행됩니다.")}
            """;
    }

    /// <summary>
    /// Runs it now, whether or not it is switched on: the user asking for this run is the consent for this run.
    /// Null when the bot has no usable automation of that name.
    /// </summary>
    public async Task<AutomationRunResult?> RunNowAsync(ProjectModel bot, string name, CancellationToken cancellationToken = default)
    {
        var definition = AutomationFiles.Scan(bot.RootPath)
            .FirstOrDefault(d => d.IsValid && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        return definition is null ? null : await RunAsync(bot, definition, cancellationToken, dueAt: null, manual: true).ConfigureAwait(false);
    }

    /// <summary>Applies a queued approval from the GUI or CLI. False when the file changed or the request is gone.</summary>
    public bool ResolveApproval(string key, bool accepted)
    {
        var pending = _approvals.List().FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
        if (pending is null)
        {
            return false;
        }

        var definition = AutomationFiles.Scan(pending.BotFolder)
            .FirstOrDefault(d => string.Equals(d.Name, pending.AutomationName, StringComparison.OrdinalIgnoreCase));
        if (definition is null || !definition.IsValid || definition.Hash != pending.Hash)
        {
            _approvals.Remove(key);
            return false;
        }

        if (accepted)
        {
            Approve(definition);
        }
        else
        {
            Disable(definition);
        }

        _approvals.Remove(key);
        PublishRuntime();
        return true;
    }

    private Task<AutomationRunResult> RunAsync(
        ProjectModel bot,
        AutomationDefinition definition,
        CancellationToken cancellationToken,
        DateTimeOffset? dueAt = null,
        bool manual = false) =>
        definition.RunsInWorkspace
            ? RunInWorkspaceAsync(bot, definition, cancellationToken, dueAt, manual)
            : RunUnattendedAsync(bot, definition, cancellationToken, dueAt, manual);

    /// <summary>
    /// Opens the workspace's terminal and starts the bot's agent there with the automation's text, then is done:
    /// what the agent does next is in that terminal, like an agent the user started by hand.
    /// </summary>
    private async Task<AutomationRunResult> RunInWorkspaceAsync(
        ProjectModel bot,
        AutomationDefinition definition,
        CancellationToken cancellationToken,
        DateTimeOffset? dueAt,
        bool manual)
    {
        if (!TryBeginRun(definition, dueAt, manual, out var runId, out var blocked))
        {
            return blocked!;
        }

        try
        {
            var startedAt = _now();
            if (!manual)
            {
                var skip = await CheckDeterministicGatesAsync(definition, startedAt, dueAt, cancellationToken).ConfigureAwait(false);
                if (skip is not null)
                {
                    return skip;
                }
            }

            var agent = ScratchFolder.ReadInfo(bot.RootPath)?.Agent ?? "claude";
            AutomationRunResult result;
            try
            {
                var error = await StartInWorkspaceAsync(bot, definition, agent, cancellationToken).ConfigureAwait(false);
                result = error is null
                    ? new AutomationRunResult(true, 0, false,
                        $"작업공간 터미널에서 {agent}을(를) 시작했습니다. 진행과 결과는 그 터미널에서 확인하세요.", TimeSpan.Zero, null, InTerminal: true)
                    : new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, error);
            }
            catch (OperationCanceledException)
            {
                result = new AutomationRunResult(true, -1, false, string.Empty, TimeSpan.Zero, null, Interrupted: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
            }

            if (result.Started && !result.Interrupted)
            {
                _usage.Record(1, AutomationUsageLedger.EstimateTokens(definition.Prompt, null));
            }

            var runFile = TryWriteRunFile(definition, startedAt, result);
            AutomationHistoryStore.Append(
                definition.BotFolder,
                definition.Name,
                new AutomationRunHistoryEntry(
                    startedAt,
                    AutomationHistoryStore.ClassifyOutcome(result),
                    result.ResultText,
                    Math.Max(0, (int)Math.Round(result.Duration.TotalSeconds)),
                    runFile));
            FinishRun(definition, startedAt, result, runFile, dueAt);
            if (!result.Started || result.Interrupted)
            {
                // The bot's dot shows that its automation could not start; a started one shows on the workspace's terminal.
                Report(bot, "failed", agent, "automation:" + definition.Name);
            }

            return result;
        }
        finally
        {
            EndRun(definition, runId);
            PublishRuntime();
            Changed?.Invoke();
        }
    }

    /// <summary>Null when the agent was started in the workspace's terminal; otherwise why not.</summary>
    private async Task<string?> StartInWorkspaceAsync(ProjectModel bot, AutomationDefinition definition, string agent, CancellationToken cancellationToken)
    {
        // Only a registered workspace: the user chose it in the editor, and Pylon needs its record to open its terminal.
        if (Workspaces().FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, definition.Workspace)) is not { } workspace)
        {
            return $"등록된 작업공간이 아닙니다: {definition.Workspace}. 먼저 그 폴더를 작업공간으로 추가해 주세요.";
        }

        if (!Directory.Exists(workspace.RootPath))
        {
            return $"작업공간 폴더가 없습니다: {workspace.RootPath}";
        }

        if (Terminal is not { } terminal)
        {
            return "터미널을 열 수 없는 상태입니다.";
        }

        var promptFile = PromptFilePath(definition);
        if (AutomationTerminalLaunch.BuildLaunchCommand(agent, definition.Permission, promptFile) is not { } launch)
        {
            return $"작업공간 터미널에서는 Claude나 Codex 봇만 시작할 수 있습니다. (이 봇의 에이전트: {agent})";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(promptFile)!);
        await File.WriteAllTextAsync(promptFile, AutomationTerminalLaunch.BuildPrompt(definition, bot.Name),
            new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return await terminal.StartAsync(workspace, definition.Name, launch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The prompt file the workspace's agent is pointed at. Kept beside Pylon's records, outside every repository.</summary>
    private string PromptFilePath(AutomationDefinition definition)
    {
        var bot = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(WorkspacePath.Normalize(definition.BotFolder).ToLowerInvariant())))[..12].ToLowerInvariant();
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.FilePath))!, "automation-prompts", $"{bot}-{definition.Name}.md");
    }

    private async Task<AutomationRunResult> RunUnattendedAsync(
        ProjectModel bot,
        AutomationDefinition definition,
        CancellationToken cancellationToken,
        DateTimeOffset? dueAt,
        bool manual)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var agent = ScratchFolder.ReadInfo(bot.RootPath)?.Agent ?? "claude";
        // Reported like a terminal of its own, so the bot's dot shows it working and then "not looked at yet",
        // and a chat the user has open in the same bot keeps its own status.
        var terminalKey = "automation:" + definition.Name;
        string? runId = null;
        try
        {
            if (!TryBeginRun(definition, dueAt, manual, out runId, out var blocked))
            {
                return blocked!;
            }

            var startedAt = _now();
            if (!manual)
            {
                AutomationRunResult? gateSkip;
                try
                {
                    gateSkip = await CheckDeterministicGatesAsync(definition, startedAt, dueAt, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    var interrupted = new AutomationRunResult(true, -1, false, string.Empty, TimeSpan.Zero, null, Interrupted: true);
                    var interruptedFile = TryWriteRunFile(definition, startedAt, interrupted);
                    AutomationHistoryStore.Append(
                        definition.BotFolder,
                        definition.Name,
                        new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Interrupted, interrupted.ResultText, 0, interruptedFile));
                    FinishRun(definition, startedAt, interrupted, interruptedFile, dueAt);
                    return interrupted;
                }

                if (gateSkip is not null)
                {
                    return gateSkip;
                }
            }

            lock (_running)
            {
                _running.Add(definition.Key);
            }

            Report(bot, "running", agent, terminalKey);
            PublishRuntime();
            Changed?.Invoke();

            AutomationRunResult result;
            try
            {
                result = await _runner.RunAsync(definition, agent, cancellationToken).ConfigureAwait(false);
                _usage.Record(1, AutomationUsageLedger.EstimateTokens(definition.Prompt, result.Output));
            }
            catch (OperationCanceledException)
            {
                result = new AutomationRunResult(true, -1, false, string.Empty, TimeSpan.Zero, null, Interrupted: true);
            }
            catch (Exception ex)
            {
                result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
            }

            var runFile = TryWriteRunFile(definition, startedAt, result);
            AutomationHistoryStore.Append(
                definition.BotFolder,
                definition.Name,
                new AutomationRunHistoryEntry(
                    startedAt,
                    AutomationHistoryStore.ClassifyOutcome(result),
                    result.ResultText,
                    Math.Max(0, (int)Math.Round(result.Duration.TotalSeconds)),
                    runFile));
            FinishRun(definition, startedAt, result, runFile, dueAt);
            Report(bot, result.Succeeded ? "completed" : "failed", agent, terminalKey);
            return result;
        }
        finally
        {
            lock (_running)
            {
                _running.Remove(definition.Key);
            }

            if (runId is not null)
            {
                EndRun(definition, runId);
            }

            _oneAtATime.Release();
            PublishRuntime();
            Changed?.Invoke();
        }
    }

    private bool ShouldSkipMissed(AutomationDefinition definition, DateTimeOffset due, DateTimeOffset now) =>
        definition.MissedPolicy == AutomationMissedPolicy.Skip && now - due > MissedGrace;

    private void RecordSkippedMiss(ProjectModel bot, AutomationDefinition definition, DateTimeOffset due)
    {
        var result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "놓친 일정을 건너뛰었습니다.", Skipped: true);
        var startedAt = _now();
        var runFile = TryWriteRunFile(definition, startedAt, result);
        AutomationHistoryStore.Append(
            definition.BotFolder,
            definition.Name,
            new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Skipped, result.ResultText, 0, runFile));
        FinishRun(definition, startedAt, result, runFile, due);
        Changed?.Invoke();
    }

    /// <summary>
    /// Deterministic gates that run before an agent is woken: daily caps, per-automation max-runs, and an optional check script.
    /// Returns a skipped result when the agent must not start; null when the agent may proceed.
    /// </summary>
    private async Task<AutomationRunResult?> CheckDeterministicGatesAsync(
        AutomationDefinition definition,
        DateTimeOffset startedAt,
        DateTimeOffset? dueAt,
        CancellationToken cancellationToken)
    {
        var settings = _settings.Load();
        var estimate = AutomationUsageLedger.EstimateTokens(definition.Prompt, null);
        if (_usage.WouldExceed(settings, extraRuns: 1, extraTokens: estimate))
        {
            return RecordGateSkip(definition, startedAt, dueAt, "오늘 토큰·실행 상한에 도달해 에이전트를 깨우지 않았습니다.");
        }

        if (definition.MaxRunsPerDay is { } maxRuns)
        {
            var today = DateOnly.FromDateTime(startedAt.ToLocalTime().Date);
            var ranToday = AutomationHistoryStore.Read(definition.BotFolder, definition.Name)
                .Count(entry => DateOnly.FromDateTime(entry.StartedAt.ToLocalTime().Date) == today
                                && entry.Outcome is AutomationRunOutcome.Succeeded or AutomationRunOutcome.Failed
                                    or AutomationRunOutcome.StartedInTerminal or AutomationRunOutcome.Interrupted
                                    or AutomationRunOutcome.Unknown);
            if (ranToday >= maxRuns)
            {
                return RecordGateSkip(definition, startedAt, dueAt, $"오늘 실행 한도({maxRuns}회)에 도달했습니다.");
            }
        }

        if (definition.CheckPath is { Length: > 0 } checkPath)
        {
            var (wake, detail) = await AutomationCheckRunner.RunAsync(definition.BotFolder, checkPath, cancellationToken).ConfigureAwait(false);
            if (!wake)
            {
                return RecordGateSkip(definition, startedAt, dueAt, detail);
            }
        }

        return null;
    }

    private AutomationRunResult RecordGateSkip(AutomationDefinition definition, DateTimeOffset startedAt, DateTimeOffset? dueAt, string reason)
    {
        var result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, reason, Skipped: true);
        var runFile = TryWriteRunFile(definition, startedAt, result);
        AutomationHistoryStore.Append(
            definition.BotFolder,
            definition.Name,
            new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Skipped, result.ResultText, 0, runFile));
        FinishRun(definition, startedAt, result, runFile, dueAt: dueAt ?? startedAt);
        return result;
    }

    private bool TryBeginRun(AutomationDefinition definition, DateTimeOffset? dueAt, bool manual, out string runId, out AutomationRunResult? blocked)
    {
        runId = Guid.NewGuid().ToString("N");
        blocked = null;
        var record = _store.Get(definition.Key);
        if (!manual && dueAt is { } due && record.LastDueAt is { } lastDue && lastDue >= due)
        {
            blocked = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "이미 처리한 일정입니다.");
            return false;
        }

        if (!manual && dueAt is { } dueAgain && record.LastRunAt is { } lastRun && lastRun >= dueAgain && record.LastDueAt is null)
        {
            // Existing records from before LastDueAt: last run after the due time means this slot already fired.
            blocked = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "이미 처리한 일정입니다.");
            return false;
        }

        if (!_locks.TryAcquire(definition.Key, runId, _now()))
        {
            blocked = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "이미 실행 중입니다.");
            return false;
        }

        var started = _now();
        var capturedRunId = runId;
        _store.Update(definition.Key, r => r with { ActiveRunId = capturedRunId, ActiveRunStartedAt = started, LastDueAt = dueAt ?? r.LastDueAt });
        return true;
    }

    private void EndRun(AutomationDefinition definition, string runId)
    {
        _store.Update(definition.Key, r => r.ActiveRunId == runId ? r with { ActiveRunId = null, ActiveRunStartedAt = null } : r);
        _locks.Release(definition.Key);
    }

    private void FinishRun(AutomationDefinition definition, DateTimeOffset startedAt, AutomationRunResult result, string? runFile, DateTimeOffset? dueAt)
    {
        _store.Update(definition.Key, r => r with
        {
            LastRunAt = startedAt,
            LastResult = result.ResultText,
            LastRunFile = runFile,
            LastDueAt = dueAt ?? r.LastDueAt,
            DeferredUntil = r.DeferredUntil > startedAt ? r.DeferredUntil : null,
            SnoozedUntil = r.SnoozedUntil > startedAt ? r.SnoozedUntil : null
        });
    }

    private void RecordInterrupted(AutomationDefinition definition, DateTimeOffset startedAt, string? runId)
    {
        var result = new AutomationRunResult(true, -1, false, string.Empty, TimeSpan.Zero, null, Interrupted: true);
        var runFile = TryWriteRunFile(definition, startedAt, result);
        AutomationHistoryStore.Append(
            definition.BotFolder,
            definition.Name,
            new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Interrupted, result.ResultText, 0, runFile));
        _store.Update(definition.Key, r => r with
        {
            LastRunAt = startedAt,
            LastResult = result.ResultText,
            LastRunFile = runFile,
            ActiveRunId = null,
            ActiveRunStartedAt = null
        });
    }

    private void PublishRuntime()
    {
        var settings = _settings.Load();
        var (runs, tokens) = _usage.Today();
        List<AutomationActiveRun> running;
        lock (_running)
        {
            running = _running.Select(key =>
            {
                var record = _store.Get(key);
                var parts = key.Split('|');
                return new AutomationActiveRun(key, record.ActiveRunId ?? string.Empty, parts[0], parts.Length > 1 ? parts[1] : key,
                    record.ActiveRunStartedAt ?? _now(), record.LastDueAt);
            }).ToList();
        }

        _runtime.Write(new AutomationRuntimeSnapshot(
            Environment.ProcessId,
            _now(),
            running,
            _approvals.List(),
            runs,
            tokens,
            settings.DailyRunCap,
            settings.DailyTokenCap));
    }

    private static string LockKey(string key) => key;

    private void Report(ProjectModel bot, string evt, string agent, string terminalKey)
    {
        try
        {
            _state.ApplyAgentHookToProject(bot.Id, AgentHookFacts.From(evt, agent, null, null, null, _now(), terminalKey));
        }
        catch
        {
            // The dot is a courtesy; a state error must not lose the run or its record.
        }
    }

    /// <summary>The folder with the records of an automation's runs (inside the bot's memory: it is what happened, not what the bot is).</summary>
    public static string RunsFolder(AutomationDefinition definition) =>
        Path.Combine(definition.BotFolder, ScratchFolder.MemoryDirectoryName, AutomationFiles.FolderName, definition.Name);

    private static string? TryWriteRunFile(AutomationDefinition definition, DateTimeOffset startedAt, AutomationRunResult result)
    {
        try
        {
            var folder = RunsFolder(definition);
            Directory.CreateDirectory(folder);
            var local = startedAt.ToLocalTime();
            var file = Path.Combine(folder, local.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".md");
            var text = new StringBuilder()
                .AppendLine($"# {definition.Name} · {local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}")
                .AppendLine()
                .AppendLine($"- 결과: {result.ResultText}")
                .AppendLine($"- 걸린 시간: {Math.Max(1, (int)Math.Round(result.Duration.TotalSeconds))}초")
                .AppendLine($"- 어디서: {definition.PlaceText}")
                .AppendLine($"- 권한: {definition.PermissionText}")
                .AppendLine()
                .AppendLine(result.Output.Length > 0 ? result.Output : "(출력 없음)")
                .ToString();
            File.WriteAllText(file, text, new UTF8Encoding(false));

            foreach (var old in Directory.EnumerateFiles(folder, "*.md").OrderDescending(StringComparer.Ordinal).Skip(KeptRunFiles))
            {
                try { File.Delete(old); } catch { /* next run tries again */ }
            }

            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
