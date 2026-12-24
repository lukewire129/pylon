using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;
using Xunit;

namespace Pylon.Tests;

/// <summary>Standalone Pylon automations: independent scheduled jobs, relaxed names, bot/workspace targets, and legacy migration.</summary>
public sealed class BotAutomationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-auto-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute)
    {
        var at = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at));
    }

    // ---- schedule ----

    [Theory]
    [InlineData("manual", "직접 실행할 때만")]
    [InlineData("", "직접 실행할 때만")]
    [InlineData("every 30m", "30분마다")]
    [InlineData("every 2h", "2시간마다")]
    [InlineData("Every 90 min", "90분마다")]
    [InlineData("daily 09:00", "매일 09:00")]
    [InlineData("weekdays 9:05", "평일 09:05")]
    [InlineData("weekends 10:00", "주말 10:00")]
    [InlineData("mon, wed,fri 18:30", "월·수·금 18:30")]
    public void Schedule_IsReadFromItsText(string text, string described)
    {
        Assert.True(AutomationSchedule.TryParse(text, out var schedule, out var error), error);
        Assert.Equal(described, schedule.Describe());
    }

    [Theory]
    [InlineData("every 1m")]        // too often
    [InlineData("daily 25:00")]
    [InlineData("daily 09:60")]
    [InlineData("someday 09:00")]
    [InlineData("at nine")]
    [InlineData("every 30")]
    public void Schedule_ThatCannotBeRead_IsAnError(string text)
    {
        Assert.False(AutomationSchedule.TryParse(text, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Schedule_NextTime_FollowsTheClock()
    {
        Assert.True(AutomationSchedule.TryParse("every 30m", out var every, out _));
        Assert.Equal(Local(2026, 12, 15, 8, 30), every.NextAfter(Local(2026, 12, 15, 8, 0)));

        // 2026-12-15 is a Tuesday.
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));
        Assert.Equal(Local(2026, 12, 15, 9, 0), daily.NextAfter(Local(2026, 12, 15, 8, 0)));
        Assert.Equal(Local(2026, 12, 16, 9, 0), daily.NextAfter(Local(2026, 12, 15, 9, 0)));

        Assert.True(AutomationSchedule.TryParse("weekdays 09:00", out var weekdays, out _));
        Assert.Equal(Local(2026, 12, 21, 9, 0), weekdays.NextAfter(Local(2026, 12, 18, 10, 0))); // Friday 10:00 -> Monday

        Assert.True(AutomationSchedule.TryParse("mon,wed,fri 18:30", out var some, out _));
        Assert.Equal(Local(2026, 12, 16, 18, 30), some.NextAfter(Local(2026, 12, 15, 8, 0)));

        Assert.Null(AutomationSchedule.Manual.NextAfter(Local(2026, 12, 15, 8, 0)));
    }

    // ---- file ----

    private AutomationDefinition Parse(string text, string name = "daily-report") =>
        AutomationFiles.Parse(_root, Path.Combine(_root, name + ".md"), text);

    [Fact]
    public void File_WithHeader_GivesScheduleAndPermissionAndPrompt()
    {
        var d = Parse("---\nschedule: daily 09:00\npermission: read\ntimeout: 5m\nagent: codex\n---\n\n오늘 할 일을 정리해 줘.\n두 줄째.\n");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal("daily-report", d.Name);
        Assert.Equal("매일 09:00", d.Schedule.Describe());
        Assert.Equal(AutomationPermission.Read, d.Permission);
        Assert.Equal(TimeSpan.FromMinutes(5), d.Timeout);
        Assert.Equal("codex", d.Agent);
        Assert.Equal("codex", d.ResolveAgent());
        Assert.True(d.IsStandalone);
        Assert.Equal("오늘 할 일을 정리해 줘.\n두 줄째.", d.Prompt);
    }

    [Fact]
    public void File_WithoutHeader_IsAManualAutomationThatMayEdit()
    {
        var d = Parse("메모를 정리해 줘.");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal(AutomationScheduleKind.Manual, d.Schedule.Kind);
        Assert.Equal(AutomationPermission.Edit, d.Permission);
        Assert.Equal(AutomationFiles.DefaultTimeout, d.Timeout);
        Assert.Equal("claude", d.ResolveAgent());
    }

    [Theory]
    [InlineData("---\nschedule: daily 09:00\n---\n")]                         // no prompt
    [InlineData("---\nshedule: daily 09:00\n---\n할 일")]                      // misspelt key must not mean "never"
    [InlineData("---\nschedule: whenever\n---\n할 일")]
    [InlineData("---\npermission: admin\n---\n할 일")]
    [InlineData("---\ntimeout: 3h\n---\n할 일")]
    [InlineData("---\nagent: unknown-cli\n---\n할 일")]
    [InlineData("---\nworkspace: C:\\src\\app\nbot: C:\\src\\bot\n---\n할 일")] // workspace and bot are mutually exclusive
    [InlineData("---\nschedule: daily 09:00\n할 일")]                          // header never closed
    public void File_ThatCannotBeUsed_SaysWhy(string text)
    {
        var d = Parse(text);
        Assert.False(d.IsValid);
        Assert.NotEmpty(d.Error!);
    }

    [Fact]
    public void File_Name_AllowsKoreanSpacesAndMixedCase_AndBlocksUnsafeNames()
    {
        Assert.True(Parse("할 일", name: "매일 아침 요약").IsValid);
        Assert.True(Parse("할 일", name: "PR Review Check").IsValid);
        Assert.True(Parse("할 일", name: "ok-1_v2").IsValid);

        Assert.False(AutomationFiles.IsValidName(""));
        Assert.False(AutomationFiles.IsValidName("   "));
        Assert.False(AutomationFiles.IsValidName(".hidden"));
        Assert.False(AutomationFiles.IsValidName("trailing."));
        Assert.False(AutomationFiles.IsValidName("CON"));
        Assert.False(AutomationFiles.IsValidName("bad:name"));
        Assert.False(AutomationFiles.IsValidName("bad|name"));
        Assert.False(AutomationFiles.IsValidName(new string('가', AutomationFiles.MaxNameLength + 1)));
    }

    [Fact]
    public void File_Hash_ChangesWithAnyEdit_ButNotWithLineEndings()
    {
        var a = Parse("---\nschedule: daily 09:00\n---\n할 일");
        Assert.Equal(a.Hash, Parse("---\r\nschedule: daily 09:00\r\n---\r\n할 일\r\n").Hash);
        Assert.NotEqual(a.Hash, Parse("---\nschedule: daily 09:00\npermission: full\n---\n할 일").Hash);
        Assert.NotEqual(a.Hash, Parse("---\nschedule: daily 09:00\n---\n다른 일").Hash);
    }

    // ---- command and process ----

    [Fact]
    public void Command_ForClaude_CarriesThePermission_AndNeverThePrompt()
    {
        Assert.Equal(["-p", "--output-format", "text", "--permission-mode", "acceptEdits"],
            AutomationRunner.BuildArguments("claude", AutomationPermission.Edit));
        Assert.Equal(["-p", "--output-format", "text", "--disallowedTools", "Edit", "Write", "NotebookEdit", "Bash", "PowerShell", "Agent", "Task"],
            AutomationRunner.BuildArguments("Claude", AutomationPermission.Read));
        Assert.Equal(["-p", "--output-format", "text", "--dangerously-skip-permissions"],
            AutomationRunner.BuildArguments(null, AutomationPermission.Full));

        Assert.Equal(["exec", "--skip-git-repo-check", "--ephemeral", "--color", "never", "--sandbox", "read-only", "-"],
            AutomationRunner.BuildArguments("codex", AutomationPermission.Read));
        Assert.Equal(["exec", "--skip-git-repo-check", "--ephemeral", "--color", "never", "--sandbox", "workspace-write", "-"],
            AutomationRunner.BuildArguments("Codex", AutomationPermission.Edit));
        Assert.Equal(["exec", "--skip-git-repo-check", "--ephemeral", "--color", "never", "--dangerously-bypass-approvals-and-sandbox", "-"],
            AutomationRunner.BuildArguments("codex", AutomationPermission.Full));

        Assert.Equal(["-p", "--output-format", "text", "--mode", "plan"],
            AutomationRunner.BuildArguments("agy", AutomationPermission.Read));
        Assert.Equal(["-p", "--output-format", "text", "--mode", "accept-edits"],
            AutomationRunner.BuildArguments("antigravity", AutomationPermission.Edit));
        Assert.Equal(["-p", "--output-format", "text", "--dangerously-skip-permissions"],
            AutomationRunner.BuildArguments("agy", AutomationPermission.Full));

        Assert.Null(AutomationRunner.BuildArguments("copilot", AutomationPermission.Edit));
        Assert.Null(AutomationRunner.BuildArguments("shell", AutomationPermission.Edit));

        var prompt = AutomationRunner.BuildPrompt(Parse("할 일 \"따옴표\" & 기호 | 포함"));
        Assert.Contains("daily-report", prompt);
        Assert.EndsWith("할 일 \"따옴표\" & 기호 | 포함", prompt);
    }

    [Fact]
    public async Task Process_GetsThePromptOnStdin_AndItsOutputComesBack()
    {
        var result = await AutomationRunner.RunProcessAsync("cmd.exe", ["/d", "/c", "findstr", "/R", ".*"], _root,
            "first line\nsecond & third | \"quoted\"\n", TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.True(result.Succeeded, result.ResultText + "\n" + result.Output);
        Assert.Contains("first line", result.Output);
        Assert.Contains("second & third | \"quoted\"", result.Output);
    }

    [Fact]
    public async Task Process_DoesNotSeePylonSessionVariables()
    {
        Environment.SetEnvironmentVariable("PYLON_AUTOMATION_TEST", "1");
        try
        {
            var result = await AutomationRunner.RunProcessAsync("cmd.exe", ["/d", "/c", "set", "PYLON_"], _root,
                string.Empty, TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.True(result.Started);
            Assert.DoesNotContain("PYLON_AUTOMATION_TEST", result.Output);
            Assert.NotEqual(0, result.ExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PYLON_AUTOMATION_TEST", null);
        }
    }

    [Fact]
    public async Task Process_ThatRunsTooLong_IsStopped()
    {
        var result = await AutomationRunner.RunProcessAsync("cmd.exe", ["/d", "/c", "ping", "-n", "30", "127.0.0.1"], _root,
            string.Empty, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.True(result.Duration < TimeSpan.FromSeconds(15), result.Duration.ToString());
    }

    [Fact]
    public async Task Process_ThatCannotStart_SaysSo()
    {
        var result = await AutomationRunner.RunProcessAsync(Path.Combine(_root, "no-such-program.exe"), [], _root,
            string.Empty, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(result.Started);
        Assert.NotEmpty(result.Error!);
    }

    // ---- service ----

    private sealed class FakeRunner : IAutomationRunner
    {
        public List<(string Name, string Agent, string ExecDir)> Runs { get; } = [];
        public AutomationRunResult Next { get; set; } = new(true, 0, false, "한 일 요약", TimeSpan.FromSeconds(3), null);

        public Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
        {
            Runs.Add((definition.Name, agent, definition.ExecutionDirectory));
            return Task.FromResult(Next);
        }
    }

    private sealed class Fixture
    {
        public required WorkspaceStateService State { get; init; }
        public required BotAutomationService Service { get; init; }
        public required FakeRunner Runner { get; init; }
        public required ProjectModel Bot { get; init; }
        public required string StoreFile { get; init; }
        public DateTimeOffset Now { get; set; }
        public List<string> Asked { get; } = [];
        public bool Answer { get; set; } = true;

        public string AutomationFile(string name) => Path.Combine(Service.AutomationsRoot, name + ".md");
        public string LegacyBotAutomationFile(string name) => Path.Combine(Bot.RootPath, AutomationFiles.FolderName, name + ".md");

        public void Write(string name, string text)
        {
            Directory.CreateDirectory(Service.AutomationsRoot);
            File.WriteAllText(AutomationFile(name), text);
        }

        public void WriteLegacyInBot(string name, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LegacyBotAutomationFile(name))!);
            File.WriteAllText(LegacyBotAutomationFile(name), text);
        }

        public ProjectModel Current => State.GetProject(Bot.Id)!;
    }

    private async Task<Fixture> CreateAsync(bool pinned = true, bool withConfirm = true, string botAgent = "claude")
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"), agent: botAgent);
        if (pinned)
        {
            ScratchFolder.Pin(folder, "비서");
        }

        var bot = await ScratchWorkspace.RegisterAsync(state, folder);
        var runner = new FakeRunner();
        var storeFile = Path.Combine(_root, "pylon-home", "automations.json");
        Fixture? fixture = null;
        var service = new BotAutomationService(state, new AutomationStore(storeFile), runner, () => fixture!.Now);
        fixture = new Fixture
        {
            State = state, Service = service, Runner = runner, Bot = bot, StoreFile = storeFile,
            Now = Local(2026, 12, 15, 8, 0)
        };
        if (withConfirm)
        {
            service.ConfirmApproval = (_, message) =>
            {
                fixture.Asked.Add(message);
                return fixture.Answer;
            };
        }

        return fixture;
    }

    private const string DailyAtNine = "---\nschedule: daily 09:00\n---\n오늘 할 일을 정리해 줘.";

    [Fact]
    public async Task NothingRuns_UntilTheUserApproved()
    {
        var f = await CreateAsync(withConfirm: false);
        f.Write("daily", DailyAtNine);
        f.Now = Local(2026, 12, 20, 12, 0);

        await f.Service.TickAsync();

        Assert.Empty(f.Runner.Runs);
        Assert.False(Assert.Single(f.Service.ListAll()).IsApproved);
    }

    [Fact]
    public async Task ApprovedAutomation_RunsAtItsTime_Once_AndLeavesARecord()
    {
        var f = await CreateAsync();
        f.Write("매일 요약", $"---\nschedule: daily 09:00\nbot: {f.Bot.RootPath}\n---\n오늘 할 일을 정리해 줘.");

        // 08:00: asked, switched on, but not run: its time is 09:00.
        await f.Service.TickAsync();
        var asked = Assert.Single(f.Asked);
        Assert.Contains("매일 09:00", asked);
        Assert.Contains("오늘 할 일을 정리해 줘.", asked);
        Assert.Empty(f.Runner.Runs);
        var info = Assert.Single(f.Service.ListAll());
        Assert.True(info.IsApproved);
        Assert.Equal(Local(2026, 12, 15, 9, 0), info.NextRunAt);

        f.Now = Local(2026, 12, 15, 8, 59);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 15, 9, 1);
        await f.Service.TickAsync();
        var run = Assert.Single(f.Runner.Runs);
        Assert.Equal(("매일 요약", "claude", f.Bot.RootPath), run);

        // The linked bot shows a finished run nobody has looked at yet.
        Assert.Equal(WorktreeRunStatus.Completed, f.Current.RunStatus);
        Assert.True(f.Current.RunNeedsReview);
        Assert.Equal("review", f.Current.StatusColorKey);

        info = Assert.Single(f.Service.ListAll());
        Assert.Equal("성공", info.LastResult);
        Assert.Equal(Local(2026, 12, 16, 9, 0), info.NextRunAt);
        var record = File.ReadAllText(info.LastRunFile!);
        Assert.Contains("한 일 요약", record);
        Assert.StartsWith(Path.Combine(f.Service.AutomationsRoot, AutomationFiles.RunsFolderName), info.LastRunFile);

        // Later ticks the same day do nothing; nobody is asked twice.
        f.Now = Local(2026, 12, 15, 15, 0);
        await f.Service.TickAsync();
        Assert.Single(f.Runner.Runs);
        Assert.Single(f.Asked);
    }

    [Fact]
    public async Task StandaloneAutomation_RunsWithoutAnyBot_AndInitializesItsOwnMemoryFolder()
    {
        var f = await CreateAsync(pinned: false);
        f.Service.Save(new AutomationDraft(
            "독립 점검",
            AutomationSchedule.Manual,
            AutomationPermission.Edit,
            AutomationFiles.DefaultTimeout,
            Workspace: null,
            Prompt: "상태를 점검해 줘.",
            Agent: "agy"), previousName: null, switchOn: true);

        var result = await f.Service.RunNowAsync("독립 점검");

        Assert.True(result!.Succeeded);
        var (name, agent, execDir) = Assert.Single(f.Runner.Runs);
        Assert.Equal("독립 점검", name);
        Assert.Equal("agy", agent);
        Assert.Equal(AutomationFiles.StandaloneMemoryFolder(f.Service.AutomationsRoot, "독립 점검"), execDir);
        Assert.True(File.Exists(Path.Combine(execDir, "MEMORY.md")));
    }

    [Fact]
    public async Task ATimeMissedWhilePylonWasClosed_IsMadeUpOnce()
    {
        var f = await CreateAsync();
        f.Write("daily", DailyAtNine);
        await f.Service.TickAsync(); // approved on the 15th at 08:00

        f.Now = Local(2026, 12, 18, 14, 0); // three 09:00s passed
        await f.Service.TickAsync();
        await f.Service.TickAsync();

        Assert.Single(f.Runner.Runs);
        Assert.Equal(Local(2026, 12, 19, 9, 0), Assert.Single(f.Service.ListAll()).NextRunAt);
    }

    [Fact]
    public async Task EditingTheFile_StopsIt_UntilApprovedAgain()
    {
        var f = await CreateAsync();
        f.Write("daily", DailyAtNine);
        await f.Service.TickAsync();

        f.Write("daily", "---\nschedule: daily 09:00\npermission: full\n---\n다른 일.");
        f.Answer = false;
        f.Now = Local(2026, 12, 15, 9, 1);
        await f.Service.TickAsync();

        Assert.Empty(f.Runner.Runs);
        Assert.Equal(2, f.Asked.Count);
        Assert.Contains("바뀌었습니다", f.Asked[1]);
        Assert.Contains("전체 허용", f.Asked[1]);
        Assert.False(Assert.Single(f.Service.ListAll()).IsApproved);

        // "No" is remembered for that version: no question on every tick.
        await f.Service.TickAsync();
        Assert.Equal(2, f.Asked.Count);
    }

    [Fact]
    public async Task TheUser_CanRunOneNow_WithoutSwitchingItOn()
    {
        var f = await CreateAsync(withConfirm: false);
        f.Write("report", "오늘 정리.");

        var result = await f.Service.RunNowAsync("report");

        Assert.True(result!.Succeeded);
        Assert.Equal("report", Assert.Single(f.Runner.Runs).Name);
        Assert.False(Assert.Single(f.Service.ListAll()).IsApproved);
        Assert.Null(await f.Service.RunNowAsync("no-such"));
    }

    [Fact]
    public async Task AFailedRun_ShowsAsFailed()
    {
        var f = await CreateAsync();
        f.Write("report", $"---\nbot: {f.Bot.RootPath}\n---\n오늘 정리.");
        f.Runner.Next = new AutomationRunResult(true, 1, false, "에러", TimeSpan.FromSeconds(1), null);

        await f.Service.RunNowAsync("report");

        Assert.Equal(WorktreeRunStatus.Failed, f.Current.RunStatus);
        Assert.Equal("failed", f.Current.StatusColorKey);
        Assert.StartsWith("실패", Assert.Single(f.Service.ListAll()).LastResult);
    }

    [Fact]
    public async Task ARunBesideAnOpenChat_DoesNotHideTheChatsStatus()
    {
        var f = await CreateAsync();
        f.Write("report", $"---\nbot: {f.Bot.RootPath}\n---\n오늘 정리.");
        f.State.ApplyAgentHookToProject(f.Bot.Id, AgentHookFacts.From("notification", "claude", "s1", null, null, f.Now, "terminal-1"));

        await f.Service.RunNowAsync("report");

        Assert.Equal(WorktreeRunStatus.Waiting, f.Current.RunStatus);
    }

    [Fact]
    public async Task AThrowawayPad_IsNotMigratedAsABot()
    {
        var f = await CreateAsync(pinned: false);
        f.WriteLegacyInBot("daily", DailyAtNine);
        f.Now = Local(2026, 12, 20, 12, 0);

        await f.Service.TickAsync();

        Assert.Empty(f.Service.Bots());
        Assert.Empty(f.Service.ListAll());
        Assert.Empty(f.Asked);
        Assert.Empty(f.Runner.Runs);
    }

    [Fact]
    public async Task Approvals_AreKeptOutsideTheBotFolder_AndSurviveARestart()
    {
        var f = await CreateAsync();
        f.Write("daily", DailyAtNine);
        await f.Service.TickAsync();

        Assert.True(File.Exists(f.StoreFile));
        Assert.False(f.StoreFile.StartsWith(f.Bot.RootPath, StringComparison.OrdinalIgnoreCase));

        var again = new BotAutomationService(f.State, new AutomationStore(f.StoreFile), f.Runner, () => f.Now);
        Assert.True(Assert.Single(again.ListAll()).IsApproved);
    }

    // ---- automatic legacy migration ----

    [Fact]
    public async Task AutoMigration_MovesLegacyBotAutomations_PreservingApprovalDeferralHistoryAndHandlingCollisions()
    {
        var f = await CreateAsync(botAgent: "codex");
        var secondDir = ScratchFolder.Create(Path.Combine(_root, "scratch"), f.Now.AddMinutes(1), agent: "agy");
        ScratchFolder.Pin(secondDir, "리뷰봇");
        await ScratchWorkspace.RegisterAsync(f.State, secondDir);

        var wsDir = Directory.CreateDirectory(Path.Combine(_root, "my-workspace")).FullName;
        await f.State.RegisterLocalProjectAsync(wsDir, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);

        // 1) Legacy approved bot-folder automation with deferral and run history in Bot 1 ("비서", agent=codex)
        var legacyBotText = "---\nschedule: daily 09:00\npermission: full\ntimeout: 25m\n---\n아침 요약";
        f.WriteLegacyInBot("daily-brief", legacyBotText);
        var legacyBotDef = Assert.Single(AutomationFiles.Scan(f.Bot.RootPath));

        var legacyRunFolder = AutomationHistoryStore.LegacyRunsFolder(f.Bot.RootPath, "daily-brief");
        Directory.CreateDirectory(legacyRunFolder);
        var legacyLogPath = Path.Combine(legacyRunFolder, "20261214-090000.md");
        File.WriteAllText(legacyLogPath, "# daily-brief · 2026-12-14 09:00:00\n\n- 결과: 성공\n- 걸린 시간: 4초\n\n요약 본문\n");
        AutomationHistoryStore.Append(f.Bot.RootPath, "daily-brief",
            new AutomationRunHistoryEntry(Local(2026, 12, 14, 9, 0), AutomationRunOutcome.Succeeded, "성공", 4, legacyLogPath));

        var store = new AutomationStore(f.StoreFile);
        var deferUntil = Local(2026, 12, 15, 23, 59);
        store.Update(legacyBotDef.Key, _ => new AutomationRecord(
            ApprovedHash: legacyBotDef.Hash,
            EnabledAt: Local(2026, 12, 14, 8, 0),
            LastRunAt: Local(2026, 12, 14, 9, 0),
            LastResult: "성공",
            LastRunFile: legacyLogPath,
            DeferredUntil: deferUntil));

        // 2) Legacy workspace automation in Bot 1 -> should decouple from bot and keep workspace + agent=codex
        var legacyWsText = $"---\nschedule: weekdays 18:00\nworkspace: {wsDir}\n---\nPR 확인";
        f.WriteLegacyInBot("pr-check", legacyWsText);
        var legacyWsDef = AutomationFiles.Scan(f.Bot.RootPath).Single(d => d.Name == "pr-check");
        store.Update(legacyWsDef.Key, _ => new AutomationRecord(
            ApprovedHash: legacyWsDef.Hash,
            EnabledAt: Local(2026, 12, 14, 8, 0)));

        // 3) Name collision: Bot 2 ("리뷰봇", agent=agy) ALSO has an unapproved "daily-brief.md"
        Directory.CreateDirectory(Path.Combine(secondDir, "automations"));
        File.WriteAllText(Path.Combine(secondDir, "automations", "daily-brief.md"), "---\nschedule: daily 10:00\n---\n리뷰봇 요약");

        var migration = f.Service.MigrateLegacyBotAutomations();

        Assert.Equal(3, migration.MigratedCount);
        Assert.Empty(migration.Errors);
        Assert.False(File.Exists(f.LegacyBotAutomationFile("daily-brief")));
        Assert.False(File.Exists(f.LegacyBotAutomationFile("pr-check")));
        Assert.False(File.Exists(Path.Combine(secondDir, "automations", "daily-brief.md")));

        var all = f.Service.ListAll();
        Assert.Equal(3, all.Count);

        // Verify Bot 1's daily-brief preserved approval, deferral, bot link, agent, and history
        var migratedBotAuto = all.Single(a => a.Definition.Name == "daily-brief");
        Assert.True(migratedBotAuto.IsApproved);
        Assert.True(migratedBotAuto.IsDeferred);
        Assert.Equal(Local(2026, 12, 16, 9, 0), migratedBotAuto.NextRunAt);
        Assert.Equal(f.Bot.RootPath, migratedBotAuto.Definition.BotFolder);
        Assert.Equal("codex", migratedBotAuto.Definition.ResolveAgent());
        Assert.Equal(AutomationPermission.Full, migratedBotAuto.Definition.Permission);
        Assert.Equal(TimeSpan.FromMinutes(25), migratedBotAuto.Definition.Timeout);
        Assert.NotNull(migratedBotAuto.LastRunFile);
        Assert.True(File.Exists(migratedBotAuto.LastRunFile));
        Assert.StartsWith(Path.Combine(f.Service.AutomationsRoot, AutomationFiles.RunsFolderName), migratedBotAuto.LastRunFile);

        var migratedHistory = Assert.Single(f.Service.ReadHistory("daily-brief"));
        Assert.True(migratedHistory.HasRunFile);
        Assert.StartsWith(Path.Combine(f.Service.AutomationsRoot, AutomationFiles.RunsFolderName), migratedHistory.RunFilePath!);

        // Verify workspace automation decoupled from bot
        var migratedWsAuto = all.Single(a => a.Definition.Name == "pr-check");
        Assert.True(migratedWsAuto.IsApproved);
        Assert.True(migratedWsAuto.Definition.RunsInWorkspace);
        Assert.Null(migratedWsAuto.Definition.BotFolder);
        Assert.Equal("codex", migratedWsAuto.Definition.ResolveAgent());

        // Verify colliding automation in Bot 2 was renamed cleanly and remained unapproved
        var colliding = all.Single(a => a.Definition.Name == "리뷰봇-daily-brief");
        Assert.False(colliding.IsApproved);
        Assert.Equal(secondDir, colliding.Definition.BotFolder);
        Assert.Equal("agy", colliding.Definition.ResolveAgent());

        // Subsequent TickAsync does NOT re-ask approval for the two already-approved automations,
        // and does NOT run deferred daily-brief at 09:30!
        f.Now = Local(2026, 12, 15, 9, 30);
        await f.Service.TickAsync();
        var singleAsked = Assert.Single(f.Asked);
        Assert.Contains("리뷰봇-daily-brief", singleAsked);
        Assert.Empty(f.Runner.Runs);

        // Second migration pass is a no-op
        var secondPass = f.Service.MigrateLegacyBotAutomations();
        Assert.Equal(0, secondPass.MigratedCount);
    }

    // ---- editor and workspace runs ----

    [Fact]
    public void File_Workspace_IsOptional_MustBeAFullPath_AndIsPartOfWhatIsApproved()
    {
        var plain = Parse("---\nschedule: daily 09:00\n---\n할 일");
        Assert.False(plain.RunsInWorkspace);

        var there = Parse("---\nschedule: daily 09:00\nworkspace: C:\\src\\app\n---\n할 일");
        Assert.True(there.IsValid, there.Error);
        Assert.Equal(@"C:\src\app", there.Workspace);
        Assert.NotEqual(plain.Hash, there.Hash);

        Assert.False(Parse("---\nworkspace: src\\app\n---\n할 일").IsValid);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("every 30m")]
    [InlineData("every 2h")]
    [InlineData("daily 09:00")]
    [InlineData("weekdays 07:30")]
    [InlineData("weekends 10:00")]
    [InlineData("mon,wed,fri 18:30")]
    public void Editor_WritesAFile_ThatReadsBackTheSame(string scheduleText)
    {
        Assert.True(AutomationSchedule.TryParse(scheduleText, out var schedule, out _));
        Assert.Equal(scheduleText, schedule.ToText());

        var draft = new AutomationDraft("주간 리포트", schedule, AutomationPermission.Read, TimeSpan.FromMinutes(20), @"C:\src\app", "첫 줄\r\n둘째 줄", Agent: "codex");
        var d = Parse(AutomationFiles.Compose(draft), name: "주간 리포트");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal(draft with { Prompt = "첫 줄\n둘째 줄" }, AutomationDraft.From(d) with { Schedule = schedule });
        Assert.Equal(schedule.Describe(), d.Schedule.Describe());
    }

    private static AutomationDraft Draft(string name = "report", string? workspace = null, string? botFolder = null, string? agent = null) =>
        new(name, AutomationSchedule.Manual, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, workspace, "오늘 정리해 줘.", BotFolder: botFolder, Agent: agent);

    [Fact]
    public async Task Editor_Save_IsTheApproval_SupportsKoreanNames_PreservesHistoryOnRename_AndRefusesDuplicates()
    {
        var f = await CreateAsync();

        var (saved, error) = f.Service.Save(Draft("매일 보고"), previousName: null, switchOn: true);
        Assert.Null(error);
        Assert.True(File.Exists(f.AutomationFile("매일 보고")));
        Assert.True(Assert.Single(f.Service.ListAll()).IsApproved);

        await f.Service.RunNowAsync("매일 보고");
        Assert.Single(f.Service.ReadHistory("매일 보고"));

        Assert.NotNull(f.Service.Save(Draft("매일 보고"), previousName: null, switchOn: true).Error); // duplicate name
        Assert.NotNull(f.Service.Save(Draft("bad:name"), previousName: null, switchOn: true).Error); // invalid filename char

        // Rename preserves run history!
        Assert.Null(f.Service.Save(Draft("아침 요약"), previousName: "매일 보고", switchOn: false).Error);
        Assert.False(File.Exists(f.AutomationFile("매일 보고")));
        var renamed = Assert.Single(f.Service.ListAll());
        Assert.Equal("아침 요약", renamed.Definition.Name);
        Assert.False(renamed.IsApproved);
        Assert.Single(f.Service.ReadHistory("아침 요약"));

        // Saved switched off: it is not asked about on the next pass either.
        await f.Service.TickAsync();
        Assert.Empty(f.Asked);

        Assert.Null(f.Service.Delete(renamed.Definition));
        Assert.Empty(f.Service.ListAll());
        Assert.NotNull(saved);
    }

    private sealed class FakeTerminal : IAutomationTerminal
    {
        public List<(ProjectModel Project, string Command)> Started { get; } = [];
        public string? Answer { get; set; }

        public Task<string?> StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken)
        {
            Started.Add((project, launchCommand));
            Names.Add(automationName);
            return Task.FromResult(Answer);
        }

        public List<string> Names { get; } = [];
    }

    [Fact]
    public async Task AWorkspaceAutomation_OpensThatWorkspacesTerminal_WithoutRequiringAnyBot()
    {
        var f = await CreateAsync(pinned: false);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "my-app")).FullName;
        var workspace = await f.State.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);
        var terminal = new FakeTerminal();
        f.Service.Terminal = terminal;
        Assert.Contains(f.Service.Workspaces(), p => p.Id == workspace.Id);
        Assert.DoesNotContain(f.Service.Workspaces(), p => p.Id == f.Bot.Id);

        f.Service.Save(Draft("PR 체크", workspace: folder, agent: "claude") with { Prompt = "PR 목록을 확인해 줘. 'quoted'" }, null, switchOn: true);
        var result = await f.Service.RunNowAsync("PR 체크");

        Assert.Empty(f.Runner.Runs);
        var (project, command) = Assert.Single(terminal.Started);
        Assert.Equal(workspace.Id, project.Id);
        Assert.StartsWith("claude --permission-mode acceptEdits '", command);
        Assert.DoesNotContain("PR 목록", command);
        var promptFile = command[(command.IndexOf(": ", StringComparison.Ordinal) + 2)..^1];
        Assert.Contains("PR 목록을 확인해 줘. 'quoted'", File.ReadAllText(promptFile));
        Assert.False(promptFile.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        Assert.True(result!.InTerminal);
        Assert.Equal("작업공간 터미널에서 시작함", Assert.Single(f.Service.ListAll()).LastResult);
    }

    [Fact]
    public async Task AWorkspaceAutomation_ThatCannotStart_SaysWhy()
    {
        var f = await CreateAsync();
        var terminal = new FakeTerminal();
        f.Service.Terminal = terminal;
        f.Service.Save(Draft(workspace: Path.Combine(_root, "not-registered")), null, switchOn: true);

        var result = await f.Service.RunNowAsync("report");

        Assert.False(result!.Started);
        Assert.Empty(terminal.Started);
        Assert.StartsWith("시작하지 못함: 등록된 작업공간이 아닙니다", Assert.Single(f.Service.ListAll()).LastResult);

        var folder = Directory.CreateDirectory(Path.Combine(_root, "busy")).FullName;
        await f.State.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);
        f.Service.Save(Draft("busy", folder), null, switchOn: true);
        terminal.Answer = "새 탭을 열지 못함";
        Assert.False((await f.Service.RunNowAsync("busy"))!.Started);
        Assert.Equal("busy", terminal.Names.Last());
    }

    [Theory]
    [InlineData("claude", AutomationPermission.Read, "claude --permission-mode plan '")]
    [InlineData("claude", AutomationPermission.Full, "claude --dangerously-skip-permissions '")]
    [InlineData("codex", AutomationPermission.Edit, "codex --sandbox workspace-write '")]
    [InlineData("codex", AutomationPermission.Read, "codex --sandbox read-only '")]
    public void TerminalCommand_CarriesThePermission(string agent, AutomationPermission permission, string start)
    {
        Assert.StartsWith(start, AutomationTerminalLaunch.BuildLaunchCommand(agent, permission, @"C:\p\it's.md"));
        Assert.EndsWith(@"C:\p\it''s.md'", AutomationTerminalLaunch.BuildLaunchCommand(agent, permission, @"C:\p\it's.md"));
        Assert.Null(AutomationTerminalLaunch.BuildLaunchCommand("agy", permission, @"C:\p\a.md"));
    }

    [Fact]
    public async Task RunHistory_RecordsJsonl_BackfillsLegacyMarkdown_AndBuildsFourWeekPages()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);
        f.Service.Save(Draft("daily-sync"), previousName: null, switchOn: true);

        // 1) Succeeded run on 2026-12-20
        f.Runner.Next = new AutomationRunResult(true, 0, false, "완료", TimeSpan.FromSeconds(4), null);
        await f.Service.RunNowAsync("daily-sync");

        // 2) Failed run on the same day -> Partial day status
        f.Now = Local(2026, 12, 20, 15, 0);
        f.Runner.Next = new AutomationRunResult(true, 1, false, "오류", TimeSpan.FromSeconds(2), null);
        await f.Service.RunNowAsync("daily-sync");

        // 3) Legacy markdown log from 5 weeks ago (in previous 4-week page) without a history.jsonl entry
        var runsFolder = AutomationHistoryStore.StandaloneRunsFolder(f.Service.AutomationsRoot, "daily-sync");
        Directory.CreateDirectory(runsFolder);
        var legacyPath = Path.Combine(runsFolder, "20261110-090000.md");
        File.WriteAllText(legacyPath, "# daily-sync · 2026-11-10 09:00:00\n\n- 결과: 성공\n- 걸린 시간: 7초\n\n예전 출력\n");

        var entries = f.Service.ReadHistory("daily-sync");
        Assert.Equal(3, entries.Count);
        Assert.True(File.Exists(AutomationHistoryStore.HistoryFilePath(f.Service.AutomationsRoot, "daily-sync")));

        // Current 4-week page anchored on Sunday 2026-12-20 covers 2026-11-23 .. 2026-12-20.
        var today = new DateOnly(2026, 12, 20);
        var currentPage = AutomationHistoryStore.BuildFourWeekPage(entries, today, pageOffset: 0);
        Assert.Equal(28, currentPage.Days.Count);
        Assert.Equal(new DateOnly(2026, 11, 23), currentPage.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 20), currentPage.EndDate);
        Assert.False(currentPage.CanGoNext);
        Assert.Equal(2, currentPage.TotalRuns);
        Assert.Equal(1, currentPage.SucceededCount);
        Assert.Equal(1, currentPage.FailedCount);
        Assert.Equal(1, currentPage.ActiveDaysCount);

        var dec20 = currentPage.Days.Single(d => d.Date == new DateOnly(2026, 12, 20));
        Assert.True(dec20.IsToday);
        Assert.Equal(AutomationDayStatus.Partial, dec20.Status);
        Assert.Equal("1/2", dec20.SummaryBadgeText);

        // Previous 4-week page covers 2026-10-26 .. 2026-11-22 and contains the legacy 2026-11-10 run.
        var prevPage = AutomationHistoryStore.BuildFourWeekPage(entries, today, pageOffset: -1);
        Assert.True(prevPage.CanGoNext);
        Assert.Equal(new DateOnly(2026, 10, 26), prevPage.StartDate);
        Assert.Equal(new DateOnly(2026, 11, 22), prevPage.EndDate);
        Assert.Equal(1, prevPage.TotalRuns);
        Assert.Equal(1, prevPage.SucceededCount);
        var nov10 = prevPage.Days.Single(d => d.Date == new DateOnly(2026, 11, 10));
        Assert.Equal(AutomationDayStatus.Succeeded, nov10.Status);
        Assert.Equal(legacyPath, nov10.LatestRunFilePath);
    }

    [Fact]
    public async Task SidebarAutomationsSection_ShowsStandaloneAutomations_AndClickOpensHistoryTabAndLog()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);
        f.Service.Save(Draft("아침 점검"), previousName: null, switchOn: true);
        f.Runner.Next = new AutomationRunResult(true, 0, false, "아침 점검 완료", TimeSpan.FromSeconds(3), null);
        await f.Service.RunNowAsync("아침 점검");

        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(f.State, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git, f.Service);
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
        var inspector = new RightInspectorViewModel(f.State, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(
            f.State, api, dispatcher, sidebar, workspace, inspector,
            gitService: git, automationService: f.Service);

        sidebar.RefreshForScope(null);

        Assert.False(sidebar.HasNoAutomations);
        var autoItem = Assert.Single(sidebar.Automations);
        Assert.Equal("아침 점검", autoItem.Name);
        Assert.Equal("on", autoItem.StatusDotKey);

        sidebar.SelectAutomationCommand.Execute(autoItem);

        var docContainer = Assert.IsType<DocumentWorkspaceTabViewModel>(workspace.ActiveTab);
        var historyVm = Assert.IsType<AutomationHistoryTabViewModel>(docContainer.Document);
        Assert.Equal("아침 점검", historyVm.AutomationName);
        Assert.Equal(28, historyVm.Days.Count);
        Assert.Equal(autoItem.Key, sidebar.SelectedAutomationKey);
        Assert.Null(sidebar.SelectedProjectId);

        // Navigate back 4 weeks and return.
        historyVm.PreviousFourWeeksCommand.Execute(null);
        Assert.Equal(-1, historyVm.PageOffset);
        Assert.True(historyVm.CanGoNext);
        historyVm.JumpToCurrentCommand.Execute(null);
        Assert.Equal(0, historyVm.PageOffset);
        Assert.False(historyVm.CanGoNext);

        // Opening a run log opens it inside Pylon's workspace tabs.
        var run = Assert.Single(f.Service.ReadHistory("아침 점검"));
        historyVm.OpenRunLogCommand.Execute(run);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!workspace.Tabs.Any(t => t is DocumentWorkspaceTabViewModel d && d.Document is MarkdownViewerTabViewModel) &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Contains(workspace.Tabs, t => t is DocumentWorkspaceTabViewModel d && d.Document is MarkdownViewerTabViewModel);

        shell.Shutdown();
    }

    [Fact]
    public async Task DeferToday_Snooze_SkipNext_AndClearDeferral_ControlScheduledRuns()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));
        f.Service.Save(new AutomationDraft("morning", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "할 일"), null, switchOn: true);

        var initial = Assert.Single(f.Service.ListAll());
        Assert.Equal(Local(2026, 12, 21, 9, 0), initial.NextRunAt);
        Assert.False(initial.IsDeferred);

        var afterDeferToday = f.Service.DeferToday(initial.Definition);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterDeferToday);
        var deferredInfo = Assert.Single(f.Service.ListAll());
        Assert.True(deferredInfo.IsDeferred);
        Assert.StartsWith("미뤄짐 · ", deferredInfo.StatusText);

        f.Now = Local(2026, 12, 21, 8, 30);
        f.Service.ClearDeferral(initial.Definition);
        var clearedBeforeDue = Assert.Single(f.Service.ListAll());
        Assert.False(clearedBeforeDue.IsDeferred);
        Assert.Equal(Local(2026, 12, 21, 9, 0), clearedBeforeDue.NextRunAt);

        f.Service.DeferToday(initial.Definition);
        f.Now = Local(2026, 12, 21, 9, 30);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);
        var afterSkippedPassed = Assert.Single(f.Service.ListAll());
        Assert.False(afterSkippedPassed.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterSkippedPassed.NextRunAt);
        Assert.Equal("다음 실행 12/22 09:00", afterSkippedPassed.StatusText);

        f.Service.ClearDeferral(initial.Definition);
        var clearedAfterDue = Assert.Single(f.Service.ListAll());
        Assert.False(clearedAfterDue.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), clearedAfterDue.NextRunAt);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 21, 8, 0);
        f.Service.Save(new AutomationDraft("snooze-test", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "할 일"), null, switchOn: true);
        var snoozeDef = f.Service.Get("snooze-test")!.Definition;
        f.Now = Local(2026, 12, 21, 9, 30);
        var snoozedAt = f.Service.Snooze(snoozeDef, TimeSpan.FromHours(2));
        Assert.Equal(Local(2026, 12, 21, 11, 30), snoozedAt);
        Assert.True(f.Service.Get("snooze-test")!.IsDeferred);

        f.Now = Local(2026, 12, 21, 11, 0);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 21, 11, 30);
        await f.Service.TickAsync();
        Assert.Single(f.Runner.Runs);
        var afterRun = f.Service.Get("snooze-test")!;
        Assert.False(afterRun.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterRun.NextRunAt);

        var skippedTo = f.Service.SkipNext(snoozeDef);
        Assert.Equal(Local(2026, 12, 23, 9, 0), skippedTo);
    }

    [Fact]
    public async Task Deferral_ExpiresAfterSkippedOccurrencePasses_AndSidebarShowsNextRunDate()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("mon 09:00", out var weeklyMon, out _));
        f.Service.Save(new AutomationDraft("weekly", weeklyMon, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주간 요약"), null, switchOn: true);

        var initial = Assert.Single(f.Service.ListAll());
        Assert.Equal(Local(2026, 12, 21, 9, 0), initial.NextRunAt);
        Assert.Equal("월 09:00", new SidebarAutomationItem(initial).ScheduleText);

        f.Service.DeferToday(initial.Definition);
        var deferred = Assert.Single(f.Service.ListAll());
        Assert.True(deferred.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), deferred.NextRunAt);
        Assert.Equal("12/28 09:00", new SidebarAutomationItem(deferred).ScheduleText);

        var changedCount = 0;
        f.Service.Changed += () => changedCount++;

        f.Now = Local(2026, 12, 22, 10, 0);
        await f.Service.TickAsync();
        Assert.Equal(1, changedCount);
        Assert.Empty(f.Runner.Runs);

        var nextDay = Assert.Single(f.Service.ListAll());
        Assert.False(nextDay.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), nextDay.NextRunAt);
        Assert.Equal("다음 실행 12/28 09:00", nextDay.StatusText);
        Assert.Equal("월 09:00", new SidebarAutomationItem(nextDay).ScheduleText);
        Assert.Null(f.Service.PreviewPullEarlier(initial.Definition));

        f.Now = Local(2026, 12, 23, 10, 0);
        await f.Service.TickAsync();
        var wednesday = Assert.Single(f.Service.ListAll());
        Assert.False(wednesday.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), wednesday.NextRunAt);
    }

    [Fact]
    public async Task PullEarlier_StepsBackDeferredAndSnoozedRuns_WithoutTriggeringPastOccurrences()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("mon 09:00", out var weeklyMon, out _));
        f.Service.Save(new AutomationDraft("weekly", weeklyMon, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주간 요약"), null, switchOn: true);
        var def = Assert.Single(f.Service.ListAll()).Definition;

        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.SkipNext(def));
        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.SkipNext(def));
        Assert.Equal(Local(2027, 1, 11, 9, 0), f.Service.SkipNext(def));

        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.PreviewPullEarlier(def));
        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.PullEarlier(def));
        var afterFirstPull = Assert.Single(f.Service.ListAll());
        Assert.True(afterFirstPull.IsDeferred);
        Assert.Equal("1/4 09:00", new SidebarAutomationItem(afterFirstPull).ScheduleText);

        f.Now = Local(2026, 12, 22, 10, 0);
        var onTuesday = Assert.Single(f.Service.ListAll());
        Assert.True(onTuesday.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.PreviewPullEarlier(def));

        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.PullEarlier(def));
        var pulledToNextMon = Assert.Single(f.Service.ListAll());
        Assert.False(pulledToNextMon.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), pulledToNextMon.NextRunAt);
        Assert.Null(f.Service.PreviewPullEarlier(def));

        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 21, 8, 0);
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));
        f.Service.Save(new AutomationDraft("daily-snooze", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "매일"), null, switchOn: true);
        var dailyDef = f.Service.Get("daily-snooze")!.Definition;
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.Snooze(dailyDef, TimeSpan.FromHours(3)));
        Assert.Equal(Local(2026, 12, 21, 11, 0), f.Service.PullEarlier(dailyDef));
        Assert.Equal(Local(2026, 12, 21, 10, 0), f.Service.PullEarlier(dailyDef));
        Assert.Equal(Local(2026, 12, 21, 9, 0), f.Service.PullEarlier(dailyDef));
        Assert.False(f.Service.Get("daily-snooze")!.IsDeferred);
        Assert.Null(f.Service.PreviewPullEarlier(dailyDef));

        Assert.True(AutomationSchedule.TryParse("every 2h", out var every2h, out _));
        f.Service.Save(new AutomationDraft("interval-job", every2h, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주기"), null, switchOn: true);
        var intervalDef = f.Service.Get("interval-job")!.Definition;
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.SkipNext(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 14, 0), f.Service.SkipNext(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.PullEarlier(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 10, 0), f.Service.PullEarlier(intervalDef));
        Assert.False(f.Service.Get("interval-job")!.IsDeferred);
        Assert.Null(f.Service.PreviewPullEarlier(intervalDef));
    }

    [Fact]
    public async Task SidebarAutomationClick_SwitchesToDedicatedStandaloneArea_AndClosingClearsSelection()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);
        f.Service.Save(Draft("alpha"), previousName: null, switchOn: true);
        f.Service.Save(Draft("beta"), previousName: null, switchOn: true);

        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(f.State, new FakeFolderPickerService(), new BotHarnessService(Path.Combine(_root, "bots")), git, f.Service);
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api, new FileSystemService());
        var inspector = new RightInspectorViewModel(f.State, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(
            f.State, api, dispatcher, sidebar, workspace, inspector,
            gitService: git, automationService: f.Service);

        sidebar.RefreshForScope(null);
        Assert.Equal(2, sidebar.Automations.Count);
        var alpha = sidebar.Automations.Single(a => a.Name == "alpha");
        var beta = sidebar.Automations.Single(a => a.Name == "beta");

        sidebar.SelectAutomationCommand.Execute(alpha);
        Assert.Equal(AutomationHistoryTabViewModel.ScopeProjectId, workspace.ActiveProjectId);
        Assert.Equal(AutomationHistoryTabViewModel.AreaScopeFor("alpha"), workspace.ActiveWorktreeId);
        var alphaCard = Assert.IsType<DocumentWorkspaceTabViewModel>(Assert.Single(workspace.PrimaryTabs));
        Assert.Equal("alpha", Assert.IsType<AutomationHistoryTabViewModel>(alphaCard.Document).AutomationName);

        sidebar.SelectAutomationCommand.Execute(beta);
        Assert.Equal(AutomationHistoryTabViewModel.AreaScopeFor("beta"), workspace.ActiveWorktreeId);
        var betaCard = Assert.IsType<DocumentWorkspaceTabViewModel>(Assert.Single(workspace.PrimaryTabs));
        Assert.Equal("beta", Assert.IsType<AutomationHistoryTabViewModel>(betaCard.Document).AutomationName);

        workspace.CloseTab(betaCard);
        Assert.Null(sidebar.SelectedAutomationKey);

        shell.Shutdown();
    }
}
