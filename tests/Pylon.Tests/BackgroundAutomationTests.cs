using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Tests;

/// <summary>Background core ownership, duplicate-run protection, interrupted status, missed policy, approvals, caps, TUI badges.</summary>
public sealed class BackgroundAutomationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-bg-auto-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute)
    {
        var at = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at));
    }

    private sealed class FakeRunner : IAutomationRunner
    {
        public int Calls;
        public AutomationRunResult Next { get; set; } = new(true, 0, false, "ok", TimeSpan.FromSeconds(1), null);
        public TaskCompletionSource? Hold;

        public async Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return Next;
        }
    }

    private async Task<(WorkspaceStateService State, ProjectModel Bot, BotAutomationService Service, FakeRunner Runner, string Store)> CreateAsync(bool confirm = true)
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        ScratchFolder.Pin(folder, "비서");
        var bot = await ScratchWorkspace.RegisterAsync(state, folder);
        var store = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner();
        DateTimeOffset now = Local(2026, 12, 15, 8, 0);
        var service = new BotAutomationService(state, new AutomationStore(store), runner, () => now);
        if (confirm)
        {
            service.ConfirmApproval = (_, _) => true;
        }

        return (state, bot, service, runner, store);
    }

    [Fact]
    public void BackgroundSettings_AutoStartIsOffByDefault()
    {
        var store = new BackgroundCoreSettingsStore(Path.Combine(_root, "background.json"));
        var settings = store.Load();
        Assert.False(settings.AutoStartOnLogin);
        Assert.Equal(BackgroundCoreSettings.DefaultDailyRunCap, settings.DailyRunCap);
        Assert.Equal(BackgroundCoreSettings.DefaultDailyTokenCap, settings.DailyTokenCap);
    }

    [Fact]
    public void SchedulerLease_AllowsOnlyOneOwner()
    {
        var store = Path.Combine(_root, "automations.json");
        using var first = new AutomationSchedulerLease(store);
        using var second = new AutomationSchedulerLease(store);
        Assert.True(first.TryAcquire());
        Assert.False(second.TryAcquire());
    }

    [Fact]
    public async Task UnapprovedAutomation_IsQueued_WhenNobodyCanConfirm()
    {
        var (_, _, service, runner, _) = await CreateAsync(confirm: false);
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");

        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        var pending = Assert.Single(service.PendingApprovals());
        Assert.Equal("daily", pending.AutomationName);
        Assert.True(service.ResolveApproval("daily", accepted: true));
        Assert.Empty(service.PendingApprovals());
        Assert.True(Assert.Single(service.ListAll()).IsApproved);
    }

    [Fact]
    public async Task DuplicateTick_DoesNotRunTheSameDueSlotTwice()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var storeFile = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner { Hold = new TaskCompletionSource() };
        var now = Local(2026, 12, 15, 8, 0);
        var service = new BotAutomationService(state, new AutomationStore(storeFile), runner, () => now)
        {
            ConfirmApproval = (_, _) => true
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        await service.TickAsync();

        now = Local(2026, 12, 15, 9, 1);
        var first = service.TickAsync();
        await WaitUntilAsync(() => runner.Calls == 1);
        await service.TickAsync();
        Assert.Equal(1, runner.Calls);
        runner.Hold.SetResult();
        await first;
        await service.TickAsync();
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Restart_RecordsInterrupted_NeverSuccess()
    {
        var (_, _, service, _, storeFile) = await CreateAsync();
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        await service.TickAsync();
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));
        var locks = new AutomationRunLock(AutomationSidecarPaths.Locks(storeFile));
        Assert.True(locks.TryAcquire(definition.Key, "run-1", Local(2026, 12, 15, 9, 0)));
        new AutomationStore(storeFile).Update(definition.Key, r => r with
        {
            ActiveRunId = "run-1",
            ActiveRunStartedAt = Local(2026, 12, 15, 9, 0)
        });

        service.RecoverInterruptedRuns();

        var history = Assert.Single(service.ReadHistory("daily"));
        Assert.Equal(AutomationRunOutcome.Interrupted, history.Outcome);
        Assert.NotEqual(AutomationRunOutcome.Succeeded, history.Outcome);
        Assert.Contains("중단", history.ResultText);
        Assert.False(locks.IsHeld(definition.Key));
    }

    [Fact]
    public async Task MissedSkipPolicy_DoesNotCatchUpAfterWake()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var storeFile = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner();
        var now = Local(2026, 12, 15, 8, 0);
        var service = new BotAutomationService(state, new AutomationStore(storeFile), runner, () => now)
        {
            ConfirmApproval = (_, _) => true
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\nmissed: skip\n---\n정리");
        await service.TickAsync();

        now = Local(2026, 12, 15, 12, 0);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Contains("건너뛰", Assert.Single(service.ListAll()).LastResult);
    }

    [Fact]
    public async Task TokenCap_BlocksWakingTheAgent()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var storeFile = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner();
        var now = Local(2026, 12, 15, 9, 1);
        new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(storeFile))
            .Save(new BackgroundCoreSettings(DailyRunCap: 1, DailyTokenCap: 1));
        var usage = new AutomationUsageLedger(AutomationSidecarPaths.Usage(storeFile), () => now);
        usage.Record(1, 1);
        var service = new BotAutomationService(state, new AutomationStore(storeFile), runner, () => now,
            usage: usage,
            settings: new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(storeFile)))
        {
            ConfirmApproval = (_, _) => true
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        now = Local(2026, 12, 14, 8, 0);
        service.Approve(Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot)));
        now = Local(2026, 12, 15, 9, 1);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Contains("상한", Assert.Single(service.ListAll()).LastResult);
    }

    [Fact]
    public void TuiAmbientStatus_ShowsAutoAndApprovalBadgeOnly()
    {
        Assert.Empty(AutomationAmbientStatus.Badges(null));
        var idle = new AutomationRuntimeSnapshot(1, DateTimeOffset.Now, [], [], 0, 0, 24, 200_000);
        Assert.Empty(AutomationAmbientStatus.Badges(idle));

        var busy = idle with
        {
            Running = [new AutomationActiveRun("k", "r", "bot", "daily", DateTimeOffset.Now, null)],
            PendingApprovals =
            [
                new AutomationApprovalRequest("k2", "bot", "비서", "weekly", "h", "켜까요?", DateTimeOffset.Now)
            ]
        };
        var badges = AutomationAmbientStatus.Badges(busy);
        Assert.Equal(["AUTO", "승인 1"], badges.Select(b => b.Text).ToArray());
    }

    [Fact]
    public async Task BackgroundHost_SecondOwnerDoesNotStart()
    {
        var stateFile = Path.Combine(_root, "state.json");
        File.WriteAllText(stateFile, "{}");
        var store = Path.Combine(_root, "automations.json");
        using var first = new AutomationBackgroundHost(stateFile, store, runner: new FakeRunner());
        using var second = new AutomationBackgroundHost(stateFile, store, runner: new FakeRunner());
        Assert.True(first.TryStart());
        Assert.False(second.TryStart());
        await Task.Delay(50);
    }

    [Fact]
    public async Task GateSkip_IsRecordedAsSkipped_DoesNotConsumeMaxRuns_AndDoesNotStickRunning()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        ScratchFolder.Pin(folder, "비서");
        var bot = await ScratchWorkspace.RegisterAsync(state, folder);
        var storeFile = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner();
        var now = Local(2026, 12, 15, 8, 0);
        var service = new BotAutomationService(state, new AutomationStore(storeFile), runner, () => now)
        {
            ConfirmApproval = (_, _) => true
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        Directory.CreateDirectory(Path.Combine(bot.RootPath, "checks"));
        var checkScript = Path.Combine(bot.RootPath, "checks", "gate.ps1");
        File.WriteAllText(checkScript, "exit 1\n");
        File.WriteAllText(
            Path.Combine(service.AutomationsRoot, "poll.md"),
            $"---\nschedule: every 10m\nmax-runs: 1\nbot: {bot.RootPath}\ncheck: checks/gate.ps1\n---\n점검");
        await service.TickAsync();

        // Two check skips must not exhaust max-runs: 1 and must not leave the bot stuck in "running".
        now = Local(2026, 12, 15, 8, 11);
        await service.TickAsync();
        now = Local(2026, 12, 15, 8, 22);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        var historyAfterSkips = service.ReadHistory("poll");
        Assert.Equal(2, historyAfterSkips.Count);
        Assert.All(historyAfterSkips, entry => Assert.Equal(AutomationRunOutcome.Skipped, entry.Outcome));
        Assert.NotEqual(WorktreeRunStatus.Running, state.GetProject(bot.Id)?.RunStatus);

        // Once the check passes, the agent is allowed to wake.
        File.WriteAllText(checkScript, "exit 0\n");
        now = Local(2026, 12, 15, 8, 33);
        await service.TickAsync();
        Assert.Equal(1, runner.Calls);
    }

    private sealed class CancellingTerminal : IAutomationTerminal
    {
        public int Calls;
        public bool Cancel { get; set; }

        public Task<string?> StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (Cancel)
            {
                throw new OperationCanceledException();
            }

            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task WorkspaceAutomation_RespectsDailyCap_AndReleasesLockOnCancellation()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var wsDir = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        await state.RegisterLocalProjectAsync(wsDir, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);

        var storeFile = Path.Combine(_root, "home", "automations.json");
        var now = Local(2026, 12, 14, 8, 0);
        new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(storeFile))
            .Save(new BackgroundCoreSettings(DailyRunCap: 1, DailyTokenCap: 100_000));
        var usage = new AutomationUsageLedger(AutomationSidecarPaths.Usage(storeFile), () => now);
        var terminal = new CancellingTerminal();
        var service = new BotAutomationService(state, new AutomationStore(storeFile), new FakeRunner(), () => now,
            usage: usage,
            settings: new BackgroundCoreSettingsStore(AutomationSidecarPaths.Settings(storeFile)))
        {
            ConfirmApproval = (_, _) => true,
            Terminal = terminal
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(
            Path.Combine(service.AutomationsRoot, "ws.md"),
            $"---\nschedule: daily 09:00\nworkspace: {wsDir}\n---\n점검");
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));
        service.Approve(definition);

        // Exhaust daily cap on 12/15 and verify scheduled workspace run is skipped and lock is released.
        now = Local(2026, 12, 15, 9, 1);
        usage.Record(1, 10);
        await service.TickAsync();
        Assert.Equal(0, terminal.Calls);
        var locks = new AutomationRunLock(AutomationSidecarPaths.Locks(storeFile));
        Assert.False(locks.IsHeld(definition.Key));

        // Verify cancellation during workspace launch still releases the lock and records Interrupted.
        terminal.Cancel = true;
        var manualResult = await service.RunNowAsync("ws");
        Assert.NotNull(manualResult);
        Assert.True(manualResult!.Interrupted);
        Assert.False(locks.IsHeld(definition.Key));
    }

    [Fact]
    public async Task LockedStoreDuringBeginRun_ReleasesRunLock_AndAllowsSubsequentRunNow()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var storeDir = Directory.CreateDirectory(Path.Combine(_root, "locked-store")).FullName;
        var storeFile = Path.Combine(storeDir, "automations.json");
        var locksDir = Path.Combine(_root, "separate-locks");
        var locks = new AutomationRunLock(locksDir);
        var runner = new FakeRunner();
        var now = Local(2026, 12, 15, 8, 0);
        var service = new BotAutomationService(
            state,
            new AutomationStore(storeFile),
            runner,
            () => now,
            locks: locks,
            automationsRoot: Path.Combine(_root, "locked-automations"))
        {
            ConfirmApproval = (_, _) => true
        };
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));
        service.Approve(definition);

        // Lock automations.json (Windows file lock / Unix read-only directory) so TryBeginRun acquires the lock file
        // first and then fails during _store.Update.
        FileStream? exclusiveLock = null;
        var changedUnixMode = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                exclusiveLock = new FileStream(storeFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                File.SetUnixFileMode(storeDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                changedUnixMode = true;
            }

            var blocked = await service.RunNowAsync("daily");
            Assert.NotNull(blocked);
            Assert.False(blocked!.Succeeded);
        }
        finally
        {
            exclusiveLock?.Dispose();
            if (changedUnixMode && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(storeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.False(locks.IsHeld(definition.Key));
        Assert.False(Assert.Single(service.ListAll()).IsRunning);

        var recovered = await service.RunNowAsync("daily");
        Assert.NotNull(recovered);
        Assert.True(recovered!.Succeeded);
        Assert.Equal(1, runner.Calls);
        Assert.False(locks.IsHeld(definition.Key));
        Assert.False(Assert.Single(service.ListAll()).IsRunning);
    }

    [Fact]
    public async Task BlockedRun_DoesNotReleaseAnotherOwnersRunLock()
    {
        var (_, _, service, runner, storeFile) = await CreateAsync();
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));
        service.Approve(definition);

        var locks = new AutomationRunLock(AutomationSidecarPaths.Locks(storeFile));
        Assert.True(locks.TryAcquire(definition.Key, "external-owner", Local(2026, 12, 15, 8, 5)));

        var blocked = await service.RunNowAsync("daily");
        Assert.NotNull(blocked);
        Assert.False(blocked!.Succeeded);
        Assert.Equal(0, runner.Calls);
        Assert.True(locks.IsHeld(definition.Key));

        locks.Release(definition.Key);
    }

    [Fact]
    public async Task ChangedEvent_ThrowingSubscriber_DoesNotBreakOtherSubscribersOrRunNow()
    {
        var (_, _, service, runner, _) = await CreateAsync();
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));

        var beforeCount = 0;
        var afterCount = 0;
        service.Changed += () => beforeCount++;
        service.Changed += () => throw new InvalidOperationException("subscriber boom");
        service.Changed += () => afterCount++;

        service.Approve(definition);
        Assert.Equal(1, beforeCount);
        Assert.Equal(1, afterCount);

        var result = await service.RunNowAsync("daily");
        Assert.NotNull(result);
        Assert.True(result!.Succeeded);
        Assert.Equal(1, runner.Calls);
        Assert.True(beforeCount >= 3);
        Assert.Equal(beforeCount, afterCount);
    }

    [Fact]
    public async Task PendingApprovalsOnly_DoesNotKeepBackgroundHostResident()
    {
        var stateFile = Path.Combine(_root, "residency", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
        File.WriteAllText(stateFile, "{}");
        var storeFile = Path.Combine(Path.GetDirectoryName(stateFile)!, "automations.json");

        using var host = new AutomationBackgroundHost(stateFile, storeFile, keepAlive: false, runner: new FakeRunner());
        Assert.True(host.TryStart());
        var service = host.Service!;
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "pending.md"), "---\nschedule: daily 09:00\n---\n정리");

        await service.TickAsync();

        Assert.Single(service.PendingApprovals());
        Assert.False(service.HasEnabledAutomations());
        Assert.False(host.ShouldStayResident);

        Assert.True(host.ResolveApproval("pending", accepted: true));
        Assert.Empty(service.PendingApprovals());
        Assert.True(service.HasEnabledAutomations());
        Assert.True(host.ShouldStayResident);
    }

    [Fact]
    public async Task TransientReadLockOnAutomationsStore_DoesNotPoisonInMemoryCache()
    {
        var (_, _, service, _, storeFile) = await CreateAsync();
        Directory.CreateDirectory(service.AutomationsRoot);
        File.WriteAllText(Path.Combine(service.AutomationsRoot, "daily.md"), "---\nschedule: daily 09:00\n---\n정리");
        var definition = Assert.Single(AutomationFiles.ScanStandalone(service.AutomationsRoot));
        service.Approve(definition);

        var readerStore = new AutomationStore(storeFile);
        FileStream? exclusiveLock = null;
        var changedUnixMode = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                exclusiveLock = new FileStream(storeFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            else
            {
                File.SetUnixFileMode(storeFile, UnixFileMode.None);
                changedUnixMode = true;
            }

            // Transiently unreadable store returns an unapproved default record for this call only.
            Assert.Null(readerStore.Get(definition.Key).ApprovedHash);
        }
        finally
        {
            exclusiveLock?.Dispose();
            if (changedUnixMode && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(storeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        // File mtime did not change after unlocking, yet the real ApprovedHash must load again.
        Assert.Equal(definition.Hash, readerStore.Get(definition.Key).ApprovedHash);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(condition());
    }
}
