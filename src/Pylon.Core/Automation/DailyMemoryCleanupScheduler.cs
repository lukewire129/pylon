using System.Collections.Concurrent;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Core.Automation;

/// <summary>
/// Built-in daily memory cleanup for pinned scratch pads. It is not a user automation: nothing is written
/// under ~/.pylon/automations and <see cref="BotAutomationService.ListAll"/> never returns it.
/// Missed slots always skip; a deterministic activity check runs before the agent is woken.
/// </summary>
public sealed class DailyMemoryCleanupScheduler
{
    internal static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private readonly IWorkspaceStateService _state;
    private readonly IAutomationRunner _runner;
    private readonly Func<DateTimeOffset> _now;
    private readonly DailyMemoryCleanupStore _store;
    private readonly AutomationUsageLedger _usage;
    private readonly AutomationRunLock _locks;
    private readonly BackgroundCoreSettingsStore _settings;
    private readonly SemaphoreSlim _oneAtATime;
    private readonly string? _stateFilePath;
    private readonly ConcurrentDictionary<string, IReadOnlyList<CleanupNoteItem>> _pendingNormalizationBeforeNotes =
        new(StringComparer.OrdinalIgnoreCase);

    public DailyMemoryCleanupScheduler(
        IWorkspaceStateService state,
        IAutomationRunner runner,
        Func<DateTimeOffset> now,
        DailyMemoryCleanupStore store,
        AutomationUsageLedger usage,
        AutomationRunLock locks,
        BackgroundCoreSettingsStore settings,
        SemaphoreSlim oneAtATime,
        string? stateFilePath = null)
    {
        _state = state;
        _runner = runner;
        _now = now;
        _store = store;
        _usage = usage;
        _locks = locks;
        _settings = settings;
        _oneAtATime = oneAtATime;
        _stateFilePath = stateFilePath ?? TryStateFilePath(state);
    }

    public DailyMemoryCleanupStore Store => _store;

    public bool HasEnabled()
    {
        foreach (var bot in ListPinnedBots())
        {
            if (ScratchFolder.IsDailyMemoryCleanupEnabled(bot.Folder))
            {
                return true;
            }
        }

        return _store.Snapshot().Values.Any(record => record.ActiveRunId is not null);
    }

    public void RecoverInterruptedRuns()
    {
        foreach (var (folder, record) in _store.Snapshot())
        {
            var lockKey = DailyMemoryCleanup.LockKey(folder);
            if (record.ActiveRunId is null && !_locks.IsHeld(lockKey))
            {
                continue;
            }

            _store.Update(folder, r => r with
            {
                LastResult = "실행이 중단됨 (완료를 확인하지 못함)",
                ActiveRunId = null,
                ActiveRunStartedAt = null
            });
            _locks.Release(lockKey);
        }
    }

    public void Forget(string folder)
    {
        _pendingNormalizationBeforeNotes.TryRemove(WorkspacePath.Normalize(folder), out _);
        _store.Remove(folder);
    }

    public async Task<bool> TickAsync(CancellationToken cancellationToken = default)
    {
        var changed = false;
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bot in ListPinnedBots())
        {
            live.Add(WorkspacePath.Normalize(bot.Folder));
            cancellationToken.ThrowIfCancellationRequested();
            if (await TickBotAsync(bot, cancellationToken).ConfigureAwait(false))
            {
                changed = true;
            }
        }

        foreach (var folder in _store.Snapshot().Keys)
        {
            if (!live.Contains(folder))
            {
                _pendingNormalizationBeforeNotes.TryRemove(folder, out _);
                _store.Remove(folder);
                changed = true;
            }
        }

        return changed;
    }

    private async Task<bool> TickBotAsync(PinnedBot bot, CancellationToken cancellationToken)
    {
        var info = ScratchFolder.ReadInfo(bot.Folder);
        if (info is not { Pinned: true, DailyMemoryCleanup: true })
        {
            return false;
        }

        var changed = false;
        var record = _store.Get(bot.Folder);
        if (record.EnabledAt is null)
        {
            // Switching on must not catch up a slot that already passed; count from the moment we first see it on.
            record = _store.Update(bot.Folder, r => r with { EnabledAt = _now() });
            changed = true;
        }

        if (record.PendingNormalizationDueAt is not null)
        {
            if (await RetryPendingNormalizationAsync(bot, cancellationToken).ConfigureAwait(false))
            {
                changed = true;
            }

            record = _store.Get(bot.Folder);
            if (record.PendingNormalizationDueAt is not null)
            {
                return changed;
            }
        }

        var now = _now();
        if (SucceededToday(record, now))
        {
            return changed;
        }

        if (!AutomationSchedule.TryParse("daily " + DailyMemoryCleanup.NormalizeTime(info.DailyMemoryCleanupAt), out var schedule, out _))
        {
            return changed;
        }

        var due = NextDue(record, schedule, now);
        DateTimeOffset? lastMissed = null;
        // Walk missed slots in memory, then persist only the latest one so a long offline stretch writes once.
        while (due is { } missed && missed <= now && now - missed > MissedGrace)
        {
            lastMissed = missed;
            due = schedule.NextAfter(missed);
        }

        if (lastMissed is { } skipped)
        {
            RecordSlot(bot.Folder, skipped, record.LastRunAt, record.LastCompletedAt, "놓친 일정을 건너뛰었습니다.");
            changed = true;
        }

        if (due is not { } dueAt || dueAt > now)
        {
            return changed;
        }

        if (await RunAsync(bot, info, dueAt, cancellationToken).ConfigureAwait(false))
        {
            changed = true;
        }

        return changed;
    }

    private async Task<bool> RetryPendingNormalizationAsync(PinnedBot bot, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var lockKey = DailyMemoryCleanup.LockKey(bot.Folder);
        var runId = Guid.NewGuid().ToString("N");
        var acquired = false;
        try
        {
            var latest = _store.Get(bot.Folder);
            if (latest.PendingNormalizationDueAt is not { } pendingDueAt)
            {
                return false;
            }

            if (!_locks.TryAcquire(lockKey, runId, _now()))
            {
                return false;
            }

            acquired = true;
            var normalizedFolder = WorkspacePath.Normalize(bot.Folder);
            var beforeNotes = _pendingNormalizationBeforeNotes.TryGetValue(normalizedFolder, out var tracked)
                ? tracked
                : latest.PendingNormalizationBeforeNotes;

            if (!DailyMemoryCleanupNotes.NormalizeAfterRun(bot.Folder, beforeNotes))
            {
                return false;
            }

            _pendingNormalizationBeforeNotes.TryRemove(normalizedFolder, out _);
            var completedAt = _now();
            var effectiveDue = latest.LastDueAt is { } lastDue && lastDue > pendingDueAt ? lastDue : pendingDueAt;
            _store.Update(bot.Folder, r => r with
            {
                LastDueAt = effectiveDue,
                LastRunAt = completedAt,
                LastCompletedAt = completedAt,
                LastSucceededDueAt = pendingDueAt,
                LastResult = latest.PendingNormalizationResult ?? "완료",
                PendingNormalizationDueAt = null,
                PendingNormalizationResult = null,
                PendingNormalizationBeforeNotes = null,
                ActiveRunId = null,
                ActiveRunStartedAt = null
            });
            return true;
        }
        finally
        {
            if (acquired)
            {
                _locks.Release(lockKey);
            }

            _oneAtATime.Release();
        }
    }

    private async Task<bool> RunAsync(PinnedBot bot, ScratchBotInfo info, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var lockKey = DailyMemoryCleanup.LockKey(bot.Folder);
        var runId = Guid.NewGuid().ToString("N");
        var acquired = false;
        try
        {
            var latest = _store.Get(bot.Folder);
            if (latest.LastDueAt is { } lastDue && lastDue >= dueAt)
            {
                return false;
            }

            if (SucceededToday(latest, _now()))
            {
                return false;
            }

            if (!_locks.TryAcquire(lockKey, runId, _now()))
            {
                return false;
            }

            acquired = true;
            var startedAt = _now();
            _store.Update(bot.Folder, r => r with
            {
                ActiveRunId = runId,
                ActiveRunStartedAt = startedAt,
                LastDueAt = dueAt
            });

            if (!ScratchFolder.IsPinned(bot.Folder) || !ScratchFolder.IsDailyMemoryCleanupEnabled(bot.Folder))
            {
                RecordSlot(bot.Folder, dueAt, latest.LastRunAt, latest.LastCompletedAt, "고정이 해제되어 건너뛰었습니다.");
                return true;
            }

            var cutoff = DailyMemoryCleanup.ActivityCutoff(startedAt, latest.LastCompletedAt, latest.LastRunAt);
            if (!DailyMemoryCleanup.HasActivitySince(bot.Folder, cutoff, bot.ProjectId, _stateFilePath))
            {
                RecordSlot(bot.Folder, dueAt, latest.LastRunAt, latest.LastCompletedAt, "변경이 없어 건너뛰었습니다.");
                return true;
            }

            var prompt = DailyMemoryCleanup.BuildPrompt(startedAt);
            var settings = _settings.Load();
            var estimate = AutomationUsageLedger.EstimateTokens(prompt, null);
            if (_usage.WouldExceed(settings, extraRuns: 1, extraTokens: estimate))
            {
                RecordSlot(bot.Folder, dueAt, latest.LastRunAt, latest.LastCompletedAt, "오늘 토큰·실행 상한에 도달해 에이전트를 깨우지 않았습니다.");
                return true;
            }

            Directory.CreateDirectory(Path.Combine(bot.Folder, DailyMemoryCleanup.DailyFolderName));
            if (!DailyMemoryCleanupNotes.TryRead(bot.Folder, out var existingNotes))
            {
                // Avoid waking the agent while cleanup-notes.md is locked; restore LastDueAt so the next tick can retry.
                _store.Update(bot.Folder, r => r with
                {
                    LastDueAt = latest.LastDueAt,
                    LastResult = "기억 정리 메모 파일이 잠겨 있어 정리를 시작하지 못했습니다.",
                    ActiveRunId = null,
                    ActiveRunStartedAt = null
                });
                return true;
            }

            var definition = BuildDefinition(bot.Folder, info, prompt);
            AutomationRunResult result;
            try
            {
                result = await _runner.RunAsync(definition, definition.ResolveAgent(), cancellationToken).ConfigureAwait(false);
                if (result.Started)
                {
                    _usage.Record(1, AutomationUsageLedger.EstimateTokens(prompt, result.Output));
                }
            }
            catch (OperationCanceledException)
            {
                result = new AutomationRunResult(true, -1, false, string.Empty, TimeSpan.Zero, null, Interrupted: true);
            }
            catch (Exception ex)
            {
                result = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, ex.Message);
            }

            // Finalize cleanup-notes.md before persisting LastCompletedAt so the GUI poll sees the normalized file.
            // If normalization failed (e.g. due to a transient file lock), keep pending state so the next tick retries normalization.
            var normalized = !result.Succeeded || DailyMemoryCleanupNotes.NormalizeAfterRun(bot.Folder, existingNotes);
            var pendingNormalization = result.Succeeded && !normalized;
            var completed = result.Succeeded && normalized;
            var normalizedFolder = WorkspacePath.Normalize(bot.Folder);
            if (pendingNormalization)
            {
                _pendingNormalizationBeforeNotes[normalizedFolder] = existingNotes;
            }
            else
            {
                _pendingNormalizationBeforeNotes.TryRemove(normalizedFolder, out _);
            }

            var resultText = pendingNormalization
                ? "기억 정리 메모 파일이 잠겨 있어 정리를 완료하지 못했습니다."
                : result.ResultText;

            var completedAt = _now();
            _store.Update(bot.Folder, r => r with
            {
                LastDueAt = dueAt,
                LastRunAt = completed ? completedAt : r.LastRunAt,
                LastCompletedAt = completed ? completedAt : r.LastCompletedAt,
                LastSucceededDueAt = completed ? dueAt : r.LastSucceededDueAt,
                LastResult = resultText,
                PendingNormalizationDueAt = pendingNormalization ? dueAt : null,
                PendingNormalizationResult = pendingNormalization ? result.ResultText : null,
                PendingNormalizationBeforeNotes = pendingNormalization ? existingNotes : null,
                ActiveRunId = null,
                ActiveRunStartedAt = null
            });
            return true;
        }
        finally
        {
            if (acquired)
            {
                _store.Update(bot.Folder, r => r.ActiveRunId == runId
                    ? r with { ActiveRunId = null, ActiveRunStartedAt = null }
                    : r);
                _locks.Release(lockKey);
            }

            _oneAtATime.Release();
        }
    }

    private void RecordSlot(
        string folder,
        DateTimeOffset dueAt,
        DateTimeOffset? lastRunAt,
        DateTimeOffset? lastCompletedAt,
        string result)
    {
        _store.Update(folder, r => r with
        {
            LastDueAt = dueAt,
            LastRunAt = lastRunAt,
            LastCompletedAt = lastCompletedAt,
            LastResult = result,
            ActiveRunId = null,
            ActiveRunStartedAt = null
        });
    }

    private static bool SucceededToday(DailyMemoryCleanupRecord record, DateTimeOffset now) =>
        record.LastSucceededDueAt is { } due && due.ToLocalTime().Date == now.ToLocalTime().Date;

    private static DateTimeOffset? NextDue(DailyMemoryCleanupRecord record, AutomationSchedule schedule, DateTimeOffset now)
    {
        var baseFrom = record.EnabledAt ?? now;
        if (record.LastDueAt is { } lastDue && lastDue > baseFrom)
        {
            baseFrom = lastDue;
        }

        if (record.LastRunAt is { } lastRun && lastRun > baseFrom)
        {
            baseFrom = lastRun;
        }

        return schedule.NextAfter(baseFrom);
    }

    private static AutomationDefinition BuildDefinition(string folder, ScratchBotInfo info, string prompt) =>
        new(
            StorageRoot: folder,
            Name: DailyMemoryCleanup.BuiltInRunName,
            FilePath: ScratchFolder.MemoryPath(folder, ScratchFolder.BotFileName),
            Prompt: prompt,
            Schedule: AutomationSchedule.Manual,
            Permission: AutomationPermission.Edit,
            Timeout: DefaultTimeout,
            Hash: "builtin-daily-memory-cleanup",
            Error: null,
            MissedPolicy: AutomationMissedPolicy.Skip,
            BotFolder: folder,
            Agent: info.Agent);

    private IReadOnlyList<PinnedBot> ListPinnedBots()
    {
        var bots = new List<PinnedBot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? folder, string? projectId)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || !ScratchFolder.IsScratch(folder))
            {
                return;
            }

            var normalized = WorkspacePath.Normalize(folder);
            if (!seen.Add(normalized) || !ScratchFolder.IsPinned(normalized))
            {
                return;
            }

            bots.Add(new PinnedBot(normalized, projectId));
        }

        foreach (var project in _state.GetAllProjects())
        {
            if (string.Equals(project.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                || ScratchFolder.IsScratch(project.RootPath))
            {
                Add(project.RootPath, project.Id);
            }
        }

        if (_state.HasLoadedPersistedState)
        {
            var scratchRoot = ScratchFolder.ResolveRoot(
                (_state as WorkspaceStateService)?.CurrentUiState?.ScratchRootPath
                ?? _state.InitialUiState?.ScratchRootPath);
            foreach (var folder in ScratchFolder.Scan(scratchRoot))
            {
                Add(folder, projectId: null);
            }
        }

        return bots;
    }

    private static string? TryStateFilePath(IWorkspaceStateService state) =>
        state is WorkspaceStateService { } concrete ? concrete.AppStateFilePath : null;

    private sealed record PinnedBot(string Folder, string? ProjectId);
}
