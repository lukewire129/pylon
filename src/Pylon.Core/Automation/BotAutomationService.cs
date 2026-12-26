using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>What Pylon remembers about one automation. Kept in ~/.pylon/automations.json, outside every bot/workspace folder.</summary>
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
/// The approvals and last runs of every automation. Kept in ~/.pylon/automations.json so an agent running with
/// "edit" permission cannot approve itself.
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
            TryLoadLocked(force: false, out var records, out _);
            return records.TryGetValue(key, out var record) ? record : new AutomationRecord();
        }
    }

    public IReadOnlyDictionary<string, AutomationRecord> Snapshot()
    {
        lock (_sync)
        {
            TryLoadLocked(force: false, out var records, out _);
            return new Dictionary<string, AutomationRecord>(records, StringComparer.Ordinal);
        }
    }

    public AutomationRecord Update(string key, Func<AutomationRecord, AutomationRecord> change)
    {
        lock (_sync)
        {
            if (!TryLoadLocked(force: true, out var records, out var readError)
                && readError is IOException or UnauthorizedAccessException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(readError).Throw();
            }

            var next = change(records.TryGetValue(key, out var current) ? current : new AutomationRecord());
            var updated = new Dictionary<string, AutomationRecord>(records, StringComparer.Ordinal)
            {
                [key] = next
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            AtomicFileWriter.WriteAllText(FilePath, JsonSerializer.Serialize(updated, Json));
            _records = updated;
            _loadedWriteTimeUtc = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
            return next;
        }
    }

    private bool TryLoadLocked(bool force, out Dictionary<string, AutomationRecord> records, out Exception? error)
    {
        error = null;
        if (!File.Exists(FilePath))
        {
            _records ??= new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
            if (_loadedWriteTimeUtc != DateTime.MinValue)
            {
                _records = new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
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
            var parsed = JsonSerializer.Deserialize<Dictionary<string, AutomationRecord>>(File.ReadAllText(FilePath), Json);
            _records = parsed ?? new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
            _loadedWriteTimeUtc = writeTime;
            records = _records;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file means "nothing approved" for this call, but must never poison the cache
            // with an empty dictionary pinned to the current write time.
            _records = null;
            _loadedWriteTimeUtc = DateTime.MinValue;
            records = new Dictionary<string, AutomationRecord>(StringComparer.Ordinal);
            error = ex;
            return false;
        }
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

/// <summary>One legacy bot automation migrated into the standalone automations folder.</summary>
public sealed record MigratedAutomationEntry(
    string SourceBotFolder,
    string SourceBotName,
    string OldName,
    string NewName,
    bool PreservedApproval);

/// <summary>Summary returned by <see cref="BotAutomationService.MigrateLegacyBotAutomations"/>.</summary>
public sealed record AutomationMigrationResult(
    IReadOnlyList<MigratedAutomationEntry> Items,
    IReadOnlyList<string> Errors)
{
    public int MigratedCount => Items.Count;
}

/// <summary>
/// Runs Pylon automations stored under <see cref="AutomationsRoot"/> (<c>~/.pylon/automations/</c>).
/// Each automation is an independent scheduled job that can run standalone, in a pinned scratch pad's
/// (assistant bot's) SOUL/MEMORY context, or in a registered workspace terminal.
/// Legacy automations stored under pinned scratch pads (<c>&lt;bot&gt;/automations/*.md</c>) are migrated
/// automatically on startup/scan while preserving approvals, schedules, and run history.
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
    private readonly DailyMemoryCleanupScheduler _dailyMemoryCleanup;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _lastDeferredState = new(StringComparer.Ordinal);
    private readonly object _migrationSync = new();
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
        BackgroundCoreSettingsStore? settings = null,
        string? automationsRoot = null,
        DailyMemoryCleanupStore? dailyMemoryCleanupStore = null,
        string? stateFilePath = null)
    {
        _state = state;
        _store = store ?? new AutomationStore();
        AutomationsRoot = string.IsNullOrWhiteSpace(automationsRoot)
            ? AutomationSidecarPaths.AutomationsFolder(_store.FilePath)
            : Path.GetFullPath(automationsRoot);
        _runner = runner ?? new AutomationRunner();
        _now = now ?? (() => DateTimeOffset.Now);
        _runtime = runtime ?? new AutomationRuntimeStore(AutomationSidecarPaths.Runtime(_store.FilePath));
        _approvals = approvals ?? new AutomationApprovalQueue(AutomationSidecarPaths.Approvals(_store.FilePath));
        _usage = usage ?? new AutomationUsageLedger(AutomationSidecarPaths.Usage(_store.FilePath), _now);
        _locks = locks ?? new AutomationRunLock(AutomationSidecarPaths.Locks(_store.FilePath));
        _settings = settings ?? new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(_store.FilePath));
        _dailyMemoryCleanup = new DailyMemoryCleanupScheduler(
            _state,
            _runner,
            _now,
            dailyMemoryCleanupStore ?? new DailyMemoryCleanupStore(AutomationSidecarPaths.DailyMemoryCleanup(_store.FilePath)),
            _usage,
            _locks,
            _settings,
            _oneAtATime,
            stateFilePath);
    }

    public string AutomationsRoot { get; }
    public AutomationStore Store => _store;
    public AutomationRuntimeStore Runtime => _runtime;
    public AutomationApprovalQueue Approvals => _approvals;
    public AutomationUsageLedger Usage => _usage;
    public BackgroundCoreSettingsStore Settings => _settings;
    public DailyMemoryCleanupScheduler DailyMemoryCleanup => _dailyMemoryCleanup;
    public AutomationRuntimeSnapshot ReadRuntime() => _runtime.Read();
    public IReadOnlyList<AutomationApprovalRequest> PendingApprovals() => _approvals.List();

    /// <summary>
    /// Asks the user whether a new or changed automation may run (title, message). Set by the window; it is called
    /// from a worker thread. While it is null, approvals are queued for GUI/CLI resolution.
    /// </summary>
    public Func<string, string, bool>? ConfirmApproval { get; set; }

    /// <summary>Raised after an approval, migration, save, or run changed what <see cref="ListAll"/> returns.</summary>
    public event Action? Changed;

    /// <summary>Lets the GUI refresh after the background core wrote new status.</summary>
    public void NotifyExternalChange() => NotifyChangedSafely();

    /// <summary>
    /// Opens a workspace's terminal for an automation with a <c>workspace</c>. Set by the window or daemon.
    /// </summary>
    public IAutomationTerminal? Terminal { get; set; }

    /// <summary>The workspaces an automation may run in: registered folders that are not scratch pads.</summary>
    public IReadOnlyList<ProjectModel> Workspaces() => _state.GetAllProjects()
        .Where(p => p.IsRealPath
                    && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>Pinned scratch pads (assistant bots) that can be referenced as an automation's execution context.</summary>
    public IReadOnlyList<ProjectModel> Bots() => _state.GetAllProjects()
        .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(p.RootPath)
                    && ScratchFolder.IsPinned(p.RootPath))
        .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>
    /// Automatically migrates legacy bot-scoped automations (<c>&lt;pinned-bot&gt;/automations/*.md</c>) into
    /// <see cref="AutomationsRoot"/>, preserving approval/schedule state and execution history.
    /// Throwaway (unpinned) scratch pads are intentionally skipped. Safe to call repeatedly.
    /// </summary>
    public AutomationMigrationResult MigrateLegacyBotAutomations(IReadOnlyList<string>? extraScratchFolders = null)
    {
        lock (_migrationSync)
        {
            var items = new List<MigratedAutomationEntry>();
            var errors = new List<string>();
            var candidateFolders = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFolder(string? folder)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    return;
                }

                var normalized = WorkspacePath.Normalize(folder);
                if (seen.Add(normalized) && ScratchFolder.IsScratch(normalized) && ScratchFolder.IsPinned(normalized))
                {
                    candidateFolders.Add(normalized);
                }
            }

            foreach (var project in _state.GetAllProjects())
            {
                if (string.Equals(project.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                    || ScratchFolder.IsScratch(project.RootPath))
                {
                    AddFolder(project.RootPath);
                }
            }

            if (extraScratchFolders is not null)
            {
                foreach (var folder in extraScratchFolders)
                {
                    AddFolder(folder);
                }
            }

            foreach (var botFolder in candidateFolders)
            {
                var legacyDir = AutomationFiles.FolderOf(botFolder);
                if (!Directory.Exists(legacyDir))
                {
                    continue;
                }

                string[] mdFiles;
                try
                {
                    mdFiles = Directory.EnumerateFiles(legacyDir, "*.md")
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{botFolder}: {ex.Message}");
                    continue;
                }

                if (mdFiles.Length == 0)
                {
                    continue;
                }

                var botName = ScratchFolder.DisplayName(botFolder);
                var botAgent = AutomationFiles.NormalizeAgentKey(ScratchFolder.ReadInfo(botFolder)?.Agent) ?? "claude";

                foreach (var legacyFile in mdFiles)
                {
                    var oldName = Path.GetFileNameWithoutExtension(legacyFile);
                    try
                    {
                        var rawText = File.ReadAllText(legacyFile);
                        var oldDef = AutomationFiles.Parse(botFolder, legacyFile, rawText);
                        var targetName = ChooseMigrationTargetName(oldName, botName);
                        var targetFile = Path.Combine(AutomationsRoot, targetName + ".md");

                        string newText;
                        if (oldDef.IsValid)
                        {
                            var draft = new AutomationDraft(
                                targetName,
                                oldDef.Schedule,
                                oldDef.Permission,
                                oldDef.Timeout,
                                Workspace: oldDef.Workspace,
                                Prompt: oldDef.Prompt,
                                MissedPolicy: oldDef.MissedPolicy,
                                CheckPath: oldDef.CheckPath,
                                MaxRunsPerDay: oldDef.MaxRunsPerDay,
                                BotFolder: oldDef.RunsInWorkspace ? null : (oldDef.BotFolder ?? botFolder),
                                Agent: oldDef.Agent ?? botAgent);
                            newText = AutomationFiles.Compose(draft);
                        }
                        else
                        {
                            newText = rawText;
                        }

                        var newDef = AutomationFiles.Parse(AutomationsRoot, targetFile, newText);
                        var oldKey = oldDef.Key;
                        var oldRecord = _store.Get(oldKey);
                        var preservedApproval = oldDef.IsValid && newDef.IsValid && oldRecord.ApprovedHash == oldDef.Hash;

                        var migratedRecord = oldRecord with
                        {
                            ApprovedHash = preservedApproval ? newDef.Hash : null,
                            DeclinedHash = !preservedApproval && oldDef.IsValid && newDef.IsValid && oldRecord.DeclinedHash == oldDef.Hash
                                ? newDef.Hash
                                : null,
                            ActiveRunId = null,
                            ActiveRunStartedAt = null
                        };

                        // Persist migrated state BEFORE creating the new file on disk so concurrent ticks never reset approval.
                        _store.Update(newDef.Key, _ => migratedRecord);

                        Directory.CreateDirectory(AutomationsRoot);
                        File.WriteAllText(targetFile, newText, new UTF8Encoding(false));

                        AutomationHistoryStore.MoveLegacyHistoryToStandalone(botFolder, oldName, AutomationsRoot, targetName);
                        var targetRunsFolder = AutomationHistoryStore.StandaloneRunsFolder(AutomationsRoot, targetName);
                        var remappedLastRunFile = oldRecord.LastRunFile is { Length: > 0 } oldRunFile
                            ? Path.Combine(targetRunsFolder, Path.GetFileName(oldRunFile))
                            : null;
                        if (remappedLastRunFile is not null && !File.Exists(remappedLastRunFile))
                        {
                            remappedLastRunFile = null;
                        }

                        _store.Update(newDef.Key, r => r with { LastRunFile = remappedLastRunFile });
                        _store.Update(oldKey, _ => new AutomationRecord());
                        _approvals.Remove(oldKey);

                        try
                        {
                            File.Delete(legacyFile);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            errors.Add($"원본 파일 삭제 실패({legacyFile}): {ex.Message}");
                        }

                        items.Add(new MigratedAutomationEntry(botFolder, botName, oldName, targetName, preservedApproval));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{legacyFile}: {ex.Message}");
                    }
                }

                try
                {
                    if (Directory.Exists(legacyDir) && !Directory.EnumerateFileSystemEntries(legacyDir).Any())
                    {
                        Directory.Delete(legacyDir, recursive: false);
                    }
                }
                catch
                {
                    // Best-effort cleanup of empty legacy folder.
                }
            }

            if (items.Count > 0)
            {
                PublishRuntime();
                NotifyChangedSafely();
            }

            return new AutomationMigrationResult(items, errors);
        }
    }

    private string ChooseMigrationTargetName(string baseName, string botName)
    {
        var candidate = AutomationFiles.IsValidName(baseName) ? baseName.Trim() : SanitizeFallbackName(baseName);
        if (!File.Exists(Path.Combine(AutomationsRoot, candidate + ".md")))
        {
            return candidate;
        }

        var safeBot = SanitizeFallbackName(botName);
        var withBot = TrimToMaxName($"{safeBot}-{candidate}");
        if (!File.Exists(Path.Combine(AutomationsRoot, withBot + ".md")))
        {
            return withBot;
        }

        for (var i = 2; ; i++)
        {
            var suffix = $"-{i}";
            var numbered = TrimToMaxName(withBot, suffix.Length) + suffix;
            if (!File.Exists(Path.Combine(AutomationsRoot, numbered + ".md")))
            {
                return numbered;
            }
        }
    }

    private static string SanitizeFallbackName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var cleaned = new string((raw ?? string.Empty).Trim().Select(c => char.IsControl(c) || invalid.Contains(c) ? '-' : c).ToArray()).Trim('.', ' ');
        return cleaned.Length == 0 ? "automation" : TrimToMaxName(cleaned);
    }

    private static string TrimToMaxName(string value, int reserveChars = 0)
    {
        var max = Math.Max(1, AutomationFiles.MaxNameLength - reserveChars);
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max].TrimEnd('.', ' ');
    }

    /// <summary>
    /// Saves what the user set in the automation editor. The user writing it in Pylon is the approval of that exact
    /// file, so with <paramref name="switchOn"/> it is on at once; without it, it stays off and is not asked about.
    /// </summary>
    public (AutomationDefinition? Definition, string? Error) Save(AutomationDraft draft, string? previousName, bool switchOn)
    {
        MigrateLegacyBotAutomations();

        var previousKey = !string.IsNullOrWhiteSpace(previousName)
            ? $"{WorkspacePath.Normalize(AutomationsRoot).ToLowerInvariant()}|{previousName.Trim().ToLowerInvariant()}"
            : null;
        var previousRecord = previousKey is not null ? _store.Get(previousKey) : null;

        var (definition, error) = AutomationFiles.SaveStandalone(AutomationsRoot, draft, previousName);
        if (definition is null)
        {
            return (null, error);
        }

        var renamed = !string.IsNullOrWhiteSpace(previousName)
                      && !string.Equals(previousName.Trim(), definition.Name, StringComparison.OrdinalIgnoreCase);
        if (renamed && previousKey is not null && previousRecord is not null)
        {
            var oldRuns = AutomationHistoryStore.StandaloneRunsFolder(AutomationsRoot, previousName!.Trim());
            var newRuns = AutomationHistoryStore.StandaloneRunsFolder(AutomationsRoot, definition.Name);
            AutomationHistoryStore.MoveRunsDirectory(oldRuns, newRuns);

            var oldMemory = AutomationFiles.StandaloneMemoryFolder(AutomationsRoot, previousName.Trim());
            var newMemory = AutomationFiles.StandaloneMemoryFolder(AutomationsRoot, definition.Name);
            if (Directory.Exists(oldMemory) && !Directory.Exists(newMemory))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(newMemory)!);
                    Directory.Move(oldMemory, newMemory);
                }
                catch
                {
                    // Best-effort move of standalone memory folder.
                }
            }

            var remappedLastRun = previousRecord.LastRunFile is { Length: > 0 } oldRunFile
                ? Path.Combine(newRuns, Path.GetFileName(oldRunFile))
                : null;
            if (remappedLastRun is not null && !File.Exists(remappedLastRun))
            {
                remappedLastRun = null;
            }

            _store.Update(definition.Key, _ => previousRecord with { LastRunFile = remappedLastRun });
            _store.Update(previousKey, _ => new AutomationRecord());
            _approvals.Remove(previousKey);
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

    /// <summary>Deletes the automation's file. Its past run records stay in <c>.runs</c>.</summary>
    public string? Delete(AutomationDefinition definition)
    {
        try
        {
            if (File.Exists(definition.FilePath))
            {
                File.Delete(definition.FilePath);
            }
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
        _approvals.Remove(definition.Key);
        PublishRuntime();
        NotifyChangedSafely();
        return null;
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
        NotifyChangedSafely();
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
        NotifyChangedSafely();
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
        NotifyChangedSafely();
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
        NotifyChangedSafely();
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
        NotifyChangedSafely();
    }

    /// <summary>Lists all standalone automations under <see cref="AutomationsRoot"/> (auto-migrating any legacy bot automations first).</summary>
    public IReadOnlyList<AutomationInfo> ListAll()
    {
        MigrateLegacyBotAutomations();
        return AutomationFiles.ScanStandalone(AutomationsRoot).Select(Describe).ToList();
    }

    public AutomationInfo? Get(string automationName)
    {
        MigrateLegacyBotAutomations();
        return AutomationFiles.ScanStandalone(AutomationsRoot)
            .Where(d => string.Equals(d.Name, automationName, StringComparison.OrdinalIgnoreCase))
            .Select(Describe)
            .FirstOrDefault();
    }

    public IReadOnlyList<AutomationRunHistoryEntry> ReadHistory(string automationName) =>
        AutomationHistoryStore.Read(AutomationsRoot, automationName);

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
        NotifyChangedSafely();
    }

    /// <summary>Switches it off, and remembers the user said no to this version so it is not asked again.</summary>
    public void Disable(AutomationDefinition definition)
    {
        _store.Update(definition.Key, r => r with { ApprovedHash = null, DeclinedHash = definition.Hash });
        _approvals.Remove(definition.Key);
        PublishRuntime();
        NotifyChangedSafely();
    }

    /// <summary>
    /// Marks leftover in-progress runs as interrupted. Called when the background core starts, before any new tick.
    /// A lost completion signal is never recorded as success.
    /// </summary>
    public void RecoverInterruptedRuns()
    {
        MigrateLegacyBotAutomations();
        var held = _locks.List().ToDictionary(item => item.Key, item => item, StringComparer.OrdinalIgnoreCase);
        foreach (var definition in AutomationFiles.ScanStandalone(AutomationsRoot))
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

        _dailyMemoryCleanup.RecoverInterruptedRuns();
        PublishRuntime();
        NotifyChangedSafely();
    }

    /// <summary>
    /// One pass: migrates any legacy files, queues or asks about new automations, then runs what is due, one at a time.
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
            MigrateLegacyBotAutomations();

            foreach (var definition in AutomationFiles.ScanStandalone(AutomationsRoot).Where(d => d.IsValid))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var record = _store.Get(definition.Key);
                if (record.ApprovedHash != definition.Hash)
                {
                    if (record.DeclinedHash == definition.Hash)
                    {
                        _approvals.Remove(definition.Key);
                        continue;
                    }

                    var message = ApprovalMessage(definition, changed: record.ApprovedHash is not null);
                    if (ConfirmApproval is not { } confirm)
                    {
                        _approvals.Enqueue(new AutomationApprovalRequest(
                            definition.Key,
                            definition.StorageRoot,
                            definition.PlaceText,
                            definition.Name,
                            definition.Hash,
                            message,
                            _now()));
                        continue;
                    }

                    var accepted = confirm("자동화 켜기", message);

                    // Re-verify the file and store after the modal prompt.
                    if (!File.Exists(definition.FilePath))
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
                        RecordSkippedMiss(definition, due);
                        continue;
                    }

                    await RunAsync(definition, cancellationToken, due).ConfigureAwait(false);
                }
            }

            if (await _dailyMemoryCleanup.TickAsync(cancellationToken).ConfigureAwait(false))
            {
                deferredStateChanged = true;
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
            NotifyChangedSafely();
        }
    }

    private void NotifyChangedSafely()
    {
        var handlers = Changed?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers)
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
                // Isolate observer exceptions so background scheduling and remaining subscribers continue cleanly.
            }
        }
    }

    /// <summary>True when any approved automation or active run still needs the background core to stay alive.</summary>
    public bool HasEnabledAutomations()
    {
        MigrateLegacyBotAutomations();
        foreach (var definition in AutomationFiles.ScanStandalone(AutomationsRoot).Where(d => d.IsValid))
        {
            var record = _store.Get(definition.Key);
            if (record.ApprovedHash == definition.Hash)
            {
                return true;
            }
        }

        bool hasInProcessRun;
        lock (_running)
        {
            hasInProcessRun = _running.Count > 0;
        }

        return hasInProcessRun
               || _runtime.Read().RunningCount > 0
               || _dailyMemoryCleanup.HasEnabled();
    }

    /// <summary>
    /// Asks the user about this automation right now (the "켜기" menu item) and switches it on or leaves it off.
    /// False when there is nobody to ask or the answer was no.
    /// </summary>
    public bool RequestApproval(AutomationDefinition definition)
    {
        if (!definition.IsValid || ConfirmApproval is not { } confirm)
        {
            return false;
        }

        var record = _store.Get(definition.Key);
        if (!confirm("자동화 켜기", ApprovalMessage(definition, changed: record.ApprovedHash is not null && record.ApprovedHash != definition.Hash)))
        {
            return false;
        }

        Approve(definition);
        return true;
    }

    private static string ApprovalMessage(AutomationDefinition definition, bool changed)
    {
        var prompt = definition.Prompt.Length > 600 ? definition.Prompt[..600] + "…" : definition.Prompt;
        var agent = definition.ResolveAgent();
        return $"""
            자동화 '{definition.Name}'{(changed ? "이(가) 바뀌었습니다. 다시 켤까요?" : "을(를) 켤까요?")}

            언제: {definition.Schedule.Describe()}
            어디서: {definition.PlaceText}
            에이전트: {agent}
            권한: {definition.PermissionText}

            할 일:
            {prompt}

            {(definition.RunsInWorkspace
                ? "켜면 정해진 때에 그 작업공간의 터미널을 열고 에이전트를 시작합니다. 백그라운드 코어가 켜져 있으면 GUI를 닫아도 실행됩니다."
                : "켜면 정해진 때에 화면 없이 혼자 실행합니다. 백그라운드 코어가 켜져 있으면 GUI를 닫아도 실행됩니다.")}
            """;
    }

    /// <summary>
    /// Runs it now, whether or not it is switched on: the user asking for this run is the consent for this run.
    /// Null when no usable automation of that name exists.
    /// </summary>
    public async Task<AutomationRunResult?> RunNowAsync(string name, CancellationToken cancellationToken = default)
    {
        MigrateLegacyBotAutomations();
        var definition = AutomationFiles.ScanStandalone(AutomationsRoot)
            .FirstOrDefault(d => d.IsValid && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        return definition is null ? null : await RunAsync(definition, cancellationToken, dueAt: null, manual: true).ConfigureAwait(false);
    }

    /// <summary>Applies a queued approval from the GUI or CLI (by exact key or automation name). False when changed or missing.</summary>
    public bool ResolveApproval(string keyOrName, bool accepted)
    {
        MigrateLegacyBotAutomations();
        var pending = _approvals.List().FirstOrDefault(item =>
            string.Equals(item.Key, keyOrName, StringComparison.Ordinal) ||
            string.Equals(item.AutomationName, keyOrName, StringComparison.OrdinalIgnoreCase));
        if (pending is null)
        {
            return false;
        }

        var definition = AutomationFiles.ScanStandalone(AutomationsRoot)
            .FirstOrDefault(d => string.Equals(d.Name, pending.AutomationName, StringComparison.OrdinalIgnoreCase));
        if (definition is null || !definition.IsValid || definition.Hash != pending.Hash)
        {
            _approvals.Remove(pending.Key);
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

        _approvals.Remove(pending.Key);
        PublishRuntime();
        return true;
    }

    private Task<AutomationRunResult> RunAsync(
        AutomationDefinition definition,
        CancellationToken cancellationToken,
        DateTimeOffset? dueAt = null,
        bool manual = false) =>
        definition.RunsInWorkspace
            ? RunInWorkspaceAsync(definition, cancellationToken, dueAt, manual)
            : RunUnattendedAsync(definition, cancellationToken, dueAt, manual);

    private ProjectModel? FindLinkedBot(AutomationDefinition definition) =>
        definition.UsesBot && !string.IsNullOrWhiteSpace(definition.BotFolder)
            ? _state.GetAllProjects().FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, definition.BotFolder))
            : null;

    /// <summary>
    /// Opens the workspace's terminal and starts the agent there with the automation's text, then is done:
    /// what the agent does next is in that terminal, like an agent the user started by hand.
    /// </summary>
    private async Task<AutomationRunResult> RunInWorkspaceAsync(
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

            var agent = definition.ResolveAgent();
            AutomationRunResult result;
            try
            {
                var error = await StartInWorkspaceAsync(definition, agent, cancellationToken).ConfigureAwait(false);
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
                definition.StorageRoot,
                definition.Name,
                new AutomationRunHistoryEntry(
                    startedAt,
                    AutomationHistoryStore.ClassifyOutcome(result),
                    result.ResultText,
                    Math.Max(0, (int)Math.Round(result.Duration.TotalSeconds)),
                    runFile));
            FinishRun(definition, startedAt, result, runFile, dueAt);
            return result;
        }
        finally
        {
            EndRun(definition, runId);
            PublishRuntime();
            NotifyChangedSafely();
        }
    }

    /// <summary>Null when the agent was started in the workspace's terminal; otherwise why not.</summary>
    private async Task<string?> StartInWorkspaceAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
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
            return $"작업공간 터미널에서는 Claude나 Codex만 시작할 수 있습니다. (설정된 에이전트: {agent})";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(promptFile)!);
        await File.WriteAllTextAsync(promptFile, AutomationTerminalLaunch.BuildPrompt(definition),
            new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return await terminal.StartAsync(workspace, definition.Name, launch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The prompt file the workspace's agent is pointed at. Kept beside Pylon's records, outside every repository.</summary>
    private string PromptFilePath(AutomationDefinition definition)
    {
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition.Key)))[..16].ToLowerInvariant();
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.FilePath))!, "automation-prompts", $"{keyHash}.md");
    }

    private async Task<AutomationRunResult> RunUnattendedAsync(
        AutomationDefinition definition,
        CancellationToken cancellationToken,
        DateTimeOffset? dueAt,
        bool manual)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var agent = definition.ResolveAgent();
        var linkedBot = FindLinkedBot(definition);
        var terminalKey = "automation:" + definition.Name;
        string? runId = null;
        try
        {
            if (!TryBeginRun(definition, dueAt, manual, out var startedRunId, out var blocked))
            {
                return blocked!;
            }

            runId = startedRunId;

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
                        definition.StorageRoot,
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

            if (definition.UsesBot && !Directory.Exists(definition.BotFolder))
            {
                var missing = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero,
                    $"연결된 비서봇 폴더를 찾을 수 없습니다: {definition.BotFolder}");
                var missingFile = TryWriteRunFile(definition, startedAt, missing);
                AutomationHistoryStore.Append(
                    definition.StorageRoot,
                    definition.Name,
                    new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Failed, missing.ResultText, 0, missingFile));
                FinishRun(definition, startedAt, missing, missingFile, dueAt);
                return missing;
            }

            if (definition.IsStandalone)
            {
                try
                {
                    var workDir = definition.ExecutionDirectory;
                    Directory.CreateDirectory(workDir);
                    var memoryFile = Path.Combine(workDir, "MEMORY.md");
                    if (!File.Exists(memoryFile))
                    {
                        File.WriteAllText(memoryFile, "# MEMORY\n\n한 줄에 하나, 날짜를 붙여 적는다.\n", new UTF8Encoding(false));
                    }
                }
                catch
                {
                    // Runner will report if directory cannot be created.
                }
            }

            lock (_running)
            {
                _running.Add(definition.Key);
            }

            if (linkedBot is not null)
            {
                Report(linkedBot, "running", agent, terminalKey);
            }

            PublishRuntime();
            NotifyChangedSafely();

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
                definition.StorageRoot,
                definition.Name,
                new AutomationRunHistoryEntry(
                    startedAt,
                    AutomationHistoryStore.ClassifyOutcome(result),
                    result.ResultText,
                    Math.Max(0, (int)Math.Round(result.Duration.TotalSeconds)),
                    runFile));
            FinishRun(definition, startedAt, result, runFile, dueAt);
            if (linkedBot is not null)
            {
                Report(linkedBot, result.Succeeded ? "completed" : "failed", agent, terminalKey);
            }

            return result;
        }
        finally
        {
            try
            {
                lock (_running)
                {
                    _running.Remove(definition.Key);
                }

                if (runId is not null)
                {
                    EndRun(definition, runId);
                }
            }
            finally
            {
                _oneAtATime.Release();
            }

            PublishRuntime();
            NotifyChangedSafely();
        }
    }

    private bool ShouldSkipMissed(AutomationDefinition definition, DateTimeOffset due, DateTimeOffset now) =>
        definition.MissedPolicy == AutomationMissedPolicy.Skip && now - due > MissedGrace;

    private void RecordSkippedMiss(AutomationDefinition definition, DateTimeOffset due)
    {
        var result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "놓친 일정을 건너뛰었습니다.", Skipped: true);
        var startedAt = _now();
        var runFile = TryWriteRunFile(definition, startedAt, result);
        AutomationHistoryStore.Append(
            definition.StorageRoot,
            definition.Name,
            new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Skipped, result.ResultText, 0, runFile));
        FinishRun(definition, startedAt, result, runFile, due);
        NotifyChangedSafely();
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
            var ranToday = AutomationHistoryStore.Read(definition.StorageRoot, definition.Name)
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
            var (wake, detail) = await AutomationCheckRunner.RunAsync(definition.CheckBaseDirectory, checkPath, cancellationToken).ConfigureAwait(false);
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
            definition.StorageRoot,
            definition.Name,
            new AutomationRunHistoryEntry(startedAt, AutomationRunOutcome.Skipped, result.ResultText, 0, runFile));
        FinishRun(definition, startedAt, result, runFile, dueAt: dueAt ?? startedAt);
        return result;
    }

    private bool TryBeginRun(AutomationDefinition definition, DateTimeOffset? dueAt, bool manual, out string runId, out AutomationRunResult? blocked)
    {
        runId = string.Empty;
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

        var candidateRunId = Guid.NewGuid().ToString("N");
        if (!_locks.TryAcquire(definition.Key, candidateRunId, _now()))
        {
            blocked = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "이미 실행 중입니다.");
            return false;
        }

        var started = _now();
        try
        {
            _store.Update(definition.Key, r => r with { ActiveRunId = candidateRunId, ActiveRunStartedAt = started, LastDueAt = dueAt ?? r.LastDueAt });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _locks.Release(definition.Key);
            blocked = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
            return false;
        }
        catch
        {
            _locks.Release(definition.Key);
            throw;
        }

        runId = candidateRunId;
        return true;
    }

    private void EndRun(AutomationDefinition definition, string runId)
    {
        try
        {
            _store.Update(definition.Key, r => r.ActiveRunId == runId ? r with { ActiveRunId = null, ActiveRunStartedAt = null } : r);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort clear of ActiveRunId; the run lock must still be released below.
        }
        finally
        {
            _locks.Release(definition.Key);
        }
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
            definition.StorageRoot,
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

        try
        {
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort runtime snapshot; a transient lock must not abort run cleanup or Changed notifications.
        }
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

    /// <summary>The folder with the records of an automation's runs.</summary>
    public static string RunsFolder(AutomationDefinition definition) =>
        AutomationHistoryStore.RunsFolder(definition.StorageRoot, definition.Name);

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
                .AppendLine($"- 에이전트: {definition.ResolveAgent()}")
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
