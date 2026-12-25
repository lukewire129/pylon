using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;

namespace Pylon.Tests;

/// <summary>Built-in daily memory cleanup for pinned scratch pads: defaults, hiding, skip gates, missed slots, unpin.</summary>
public sealed class DailyMemoryCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-daily-memory-").FullName;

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
        public string? LastAgent;
        public AutomationPermission? LastPermission;
        public string? LastPrompt;

        public AutomationRunResult Next { get; set; } = new(true, 0, false, "ok", TimeSpan.FromSeconds(1), null);
        public bool TouchMemory { get; set; } = true;
        public Action? OnRun { get; set; }

        public Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            LastAgent = agent;
            LastPermission = definition.Permission;
            LastPrompt = definition.Prompt;
            OnRun?.Invoke();
            if (TouchMemory && definition.BotFolder is { } folder)
            {
                File.WriteAllText(ScratchFolder.MemoryPath(folder, ScratchFolder.MemoryFileName), "cleaned");
            }

            return Task.FromResult(Next);
        }
    }

    private async Task<(ProjectModel Bot, BotAutomationService Service, FakeRunner Runner, string Folder)> CreatePinnedAsync(
        Func<DateTimeOffset> now,
        bool enableCleanup = false,
        string time = "23:00")
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"), agent: "codex");
        ScratchFolder.Pin(folder, "비서", enableCleanup, time);
        var bot = await ScratchWorkspace.RegisterAsync(state, folder);
        var store = Path.Combine(_root, "home", "automations.json");
        var runner = new FakeRunner();
        var service = new BotAutomationService(state, new AutomationStore(store), runner, now);
        if (enableCleanup)
        {
            service.DailyMemoryCleanup.Store.NoteEnabled(folder, now());
        }

        return (bot, service, runner, folder);
    }

    private static void StampTree(string folder, DateTimeOffset at)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, at.UtcDateTime);
        }
    }

    [Fact]
    public void Pin_DailyMemoryCleanup_DefaultsOff_AndOldBotJsonStaysOff()
    {
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        ScratchFolder.Pin(folder, "비서");
        var pinned = ScratchFolder.ReadInfo(folder)!;
        Assert.False(pinned.DailyMemoryCleanup);
        Assert.False(ScratchFolder.IsDailyMemoryCleanupEnabled(folder));

        var legacy = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(Path.Combine(legacy, ".memory"));
        File.WriteAllText(
            ScratchFolder.MemoryPath(legacy, ScratchFolder.BotFileName),
            """{"name":"예전봇","pinned":true,"agent":"claude","createdAt":"2026-12-01T00:00:00+00:00"}""");
        var info = ScratchFolder.ReadInfo(legacy)!;
        Assert.True(info.Pinned);
        Assert.Equal("예전봇", info.Name);
        Assert.False(info.DailyMemoryCleanup);
        Assert.Null(info.DailyMemoryCleanupAt);
        Assert.False(ScratchFolder.IsDailyMemoryCleanupEnabled(legacy));
    }

    [Fact]
    public void Settings_SaveAndChangeTime_OnlyForPinnedBots()
    {
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        Assert.False(ScratchFolder.SetDailyMemoryCleanup(folder, true, "22:30"));

        ScratchFolder.Pin(folder, "비서");
        Assert.True(ScratchFolder.SetDailyMemoryCleanup(folder, true, "22:30"));
        var on = ScratchFolder.ReadInfo(folder)!;
        Assert.True(on.DailyMemoryCleanup);
        Assert.Equal("22:30", on.DailyMemoryCleanupAt);

        Assert.True(ScratchFolder.SetDailyMemoryCleanup(folder, true, "21:15"));
        Assert.Equal("21:15", ScratchFolder.ReadInfo(folder)!.DailyMemoryCleanupAt);

        Assert.True(ScratchFolder.Rename(folder, "새이름"));
        var renamed = ScratchFolder.ReadInfo(folder)!;
        Assert.True(renamed.DailyMemoryCleanup);
        Assert.Equal("21:15", renamed.DailyMemoryCleanupAt);

        ScratchFolder.Unpin(folder);
        var unpinned = ScratchFolder.ReadInfo(folder)!;
        Assert.False(unpinned.Pinned);
        Assert.False(unpinned.DailyMemoryCleanup);
        Assert.False(ScratchFolder.SetDailyMemoryCleanup(folder, true, "23:00"));
    }

    [Fact]
    public async Task BuiltInCleanup_DoesNotAppearInAutomationList()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, _, _) = await CreatePinnedAsync(() => now, enableCleanup: true);

        Assert.Empty(service.ListAll());
        Assert.True(service.HasEnabledAutomations());
        Assert.False(Directory.Exists(service.AutomationsRoot) && Directory.EnumerateFiles(service.AutomationsRoot, "*.md").Any());
    }

    [Fact]
    public async Task NoActivity_DoesNotWakeTheAgent()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 14, 18, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Contains("변경이 없어", service.DailyMemoryCleanup.Store.Get(folder).LastResult);
        Assert.Null(service.DailyMemoryCleanup.Store.Get(folder).LastRunAt);
    }

    [Fact]
    public async Task Activity_WakesConfiguredAgentWithEditPermission()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));
        File.SetLastWriteTimeUtc(ScratchFolder.MemoryPath(folder, ScratchFolder.MemoryFileName), Local(2026, 12, 15, 10, 0).UtcDateTime);

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(1, runner.Calls);
        Assert.Equal("codex", runner.LastAgent);
        Assert.Equal(AutomationPermission.Edit, runner.LastPermission);
        Assert.Contains("daily/2026-12-15.md", runner.LastPrompt);
        Assert.Contains("MEMORY.md", runner.LastPrompt);
        Assert.Contains("100줄", runner.LastPrompt);
        Assert.NotNull(service.DailyMemoryCleanup.Store.Get(folder).LastRunAt);
    }

    [Fact]
    public async Task MissedSkip_DoesNotCatchUpAfterWake()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 16, 8, 0);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Contains("건너뛰", service.DailyMemoryCleanup.Store.Get(folder).LastResult);
    }

    [Fact]
    public async Task SameDay_DoesNotRunTwice()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();
        await service.TickAsync();

        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Unpin_StopsFurtherRuns()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));
        ScratchFolder.Unpin(folder);

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.False(ScratchFolder.IsDailyMemoryCleanupEnabled(folder));
    }

    [Fact]
    public async Task UnpinnedPad_NeverRunsEvenIfFlagLeftOn()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
        ScratchFolder.WriteInfo(folder, ScratchFolder.ReadInfo(folder)! with
        {
            DailyMemoryCleanup = true,
            DailyMemoryCleanupAt = "23:00"
        });
        await ScratchWorkspace.RegisterAsync(state, folder);
        var runner = new FakeRunner();
        var service = new BotAutomationService(
            state,
            new AutomationStore(Path.Combine(_root, "home", "automations.json")),
            runner,
            () => now);
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.Empty(service.ListAll());
    }

    [Fact]
    public async Task DisabledByDefault_DoesNotRun()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: false);
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(0, runner.Calls);
        Assert.False(service.HasEnabledAutomations());
    }

    [Fact]
    public async Task SuccessfulCleanup_DoesNotRetriggerFromItsOwnMemoryWrite()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();
        Assert.Equal(1, runner.Calls);

        var completed = service.DailyMemoryCleanup.Store.Get(folder).LastCompletedAt;
        Assert.NotNull(completed);
        File.SetLastWriteTimeUtc(ScratchFolder.MemoryPath(folder, ScratchFolder.MemoryFileName), completed.Value.UtcDateTime);
        StampTreeExceptMemory(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 16, 23, 1);
        await service.TickAsync();

        Assert.Equal(1, runner.Calls);
        Assert.Contains("변경이 없어", service.DailyMemoryCleanup.Store.Get(folder).LastResult);
    }

    [Fact]
    public async Task MidnightCrossingSuccess_DoesNotBlockTheNextDaysSlot()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 15, 10, 0));
        runner.OnRun = () => now = Local(2026, 12, 16, 0, 5);

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();
        Assert.Equal(1, runner.Calls);
        Assert.Equal(Local(2026, 12, 15, 23, 0), service.DailyMemoryCleanup.Store.Get(folder).LastSucceededDueAt);

        runner.OnRun = null;
        StampTree(folder, Local(2026, 12, 16, 10, 0));
        now = Local(2026, 12, 16, 23, 1);
        await service.TickAsync();

        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public async Task FailedStart_DoesNotConsumeDailyUsage()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        runner.Next = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "시작하지 못함: grok");
        runner.TouchMemory = false;
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(0, service.Usage.Today().Runs);
        Assert.Null(service.DailyMemoryCleanup.Store.Get(folder).LastRunAt);
    }

    [Fact]
    public void ZipImport_ResetsDailyMemoryCleanupToOff()
    {
        var sourceRoot = Path.Combine(_root, "source-scratch");
        var folder = ScratchFolder.Create(sourceRoot);
        ScratchFolder.Pin(folder, "비서", dailyMemoryCleanup: true, dailyMemoryCleanupAt: "23:00");
        var zipPath = Path.Combine(_root, "pad.zip");
        ScratchArchive.ExportPad(folder, zipPath);

        var targetRoot = Path.Combine(_root, "target-scratch");
        var imported = ScratchArchive.ImportFromZip(zipPath, targetRoot);
        var restored = Assert.Single(imported.ImportedFolders);
        Assert.True(ScratchFolder.IsPinned(restored));
        Assert.False(ScratchFolder.IsDailyMemoryCleanupEnabled(restored));
    }

    [Fact]
    public async Task FailedRun_DoesNotCountAsSuccessfulCleanup()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        runner.Next = new AutomationRunResult(false, -1, false, string.Empty, TimeSpan.Zero, "시작하지 못함: grok");
        runner.TouchMemory = false;
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        var record = service.DailyMemoryCleanup.Store.Get(folder);
        Assert.Equal(1, runner.Calls);
        Assert.Null(record.LastRunAt);
        Assert.Equal("마지막 정리: 실패", DailyMemoryCleanup.FormatRecordStatus(record, now));
    }

    [Fact]
    public async Task TimeChangeAfterSkip_StillRunsLaterTheSameDay()
    {
        var now = Local(2026, 12, 15, 7, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true, time: "08:00");
        StampTree(folder, Local(2026, 12, 14, 18, 0));

        now = Local(2026, 12, 15, 8, 1);
        await service.TickAsync();
        Assert.Equal(0, runner.Calls);
        Assert.Equal(Local(2026, 12, 15, 8, 0), service.DailyMemoryCleanup.Store.Get(folder).LastDueAt);

        ScratchFolder.SetDailyMemoryCleanup(folder, true, "23:00");
        service.DailyMemoryCleanup.Store.NoteEnabled(folder, Local(2026, 12, 15, 10, 0));
        StampTree(folder, Local(2026, 12, 15, 10, 0));

        now = Local(2026, 12, 15, 23, 1);
        await service.TickAsync();

        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task LongOffline_StillRunsTodaysSlotInsideGrace()
    {
        var now = Local(2026, 12, 15, 8, 0);
        var (_, service, runner, folder) = await CreatePinnedAsync(() => now, enableCleanup: true);
        StampTree(folder, Local(2026, 12, 20, 10, 0));

        now = Local(2026, 12, 20, 23, 1);
        await service.TickAsync();

        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public void LastStatusText_UsesTodayOrNever()
    {
        var now = Local(2026, 12, 15, 23, 5);
        Assert.Equal("마지막 정리: 안 함", DailyMemoryCleanup.FormatLastStatus(null, now));
        Assert.Equal("마지막 정리: 오늘 23:00", DailyMemoryCleanup.FormatLastStatus(Local(2026, 12, 15, 23, 0), now));
        Assert.Equal("마지막 정리: 실패", DailyMemoryCleanup.FormatRecordStatus(new DailyMemoryCleanupRecord(LastResult: "시작하지 못함: grok"), now));
    }

    private static void StampTreeExceptMemory(string folder, DateTimeOffset at)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(file), ScratchFolder.MemoryFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.SetLastWriteTimeUtc(file, at.UtcDateTime);
        }
    }

    [Fact]
    public void TimeParser_AcceptsHourMinute_AndFallsBackToDefault()
    {
        Assert.True(DailyMemoryCleanup.TryParseTime("9:05", out var parsed));
        Assert.Equal("09:05", parsed);
        Assert.False(DailyMemoryCleanup.TryParseTime("25:00", out _));
        Assert.Equal("23:00", DailyMemoryCleanup.NormalizeTime("nope"));
    }
}
