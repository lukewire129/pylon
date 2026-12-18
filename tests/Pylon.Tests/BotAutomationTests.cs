using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Xunit;

namespace Pylon.Tests;

/// <summary>Bot automations: a file in the bot's folder that, once the user approved it, runs the bot unattended on a schedule.</summary>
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
        AutomationFiles.Parse(_root, Path.Combine(_root, "automations", name + ".md"), text);

    [Fact]
    public void File_WithHeader_GivesScheduleAndPermissionAndPrompt()
    {
        var d = Parse("---\nschedule: daily 09:00\npermission: read\ntimeout: 5m\n---\n\n오늘 할 일을 정리해 줘.\n두 줄째.\n");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal("daily-report", d.Name);
        Assert.Equal("매일 09:00", d.Schedule.Describe());
        Assert.Equal(AutomationPermission.Read, d.Permission);
        Assert.Equal(TimeSpan.FromMinutes(5), d.Timeout);
        Assert.Equal("오늘 할 일을 정리해 줘.\n두 줄째.", d.Prompt);
    }

    [Fact]
    public void File_WithoutHeader_IsAManualAutomationThatMayEditTheBotFolder()
    {
        var d = Parse("메모를 정리해 줘.");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal(AutomationScheduleKind.Manual, d.Schedule.Kind);
        Assert.Equal(AutomationPermission.Edit, d.Permission);
        Assert.Equal(AutomationFiles.DefaultTimeout, d.Timeout);
    }

    [Theory]
    [InlineData("---\nschedule: daily 09:00\n---\n")]                         // no prompt
    [InlineData("---\nshedule: daily 09:00\n---\n할 일")]                      // misspelt key must not mean "never"
    [InlineData("---\nschedule: whenever\n---\n할 일")]
    [InlineData("---\npermission: admin\n---\n할 일")]
    [InlineData("---\ntimeout: 3h\n---\n할 일")]
    [InlineData("---\nschedule: daily 09:00\n할 일")]                          // header never closed
    public void File_ThatCannotBeUsed_SaysWhy(string text)
    {
        var d = Parse(text);
        Assert.False(d.IsValid);
        Assert.NotEmpty(d.Error!);
    }

    [Fact]
    public void File_Name_MustBePlain()
    {
        Assert.False(Parse("할 일", name: "내 자동화").IsValid);
        Assert.False(Parse("할 일", name: "Has Space").IsValid);
        Assert.True(Parse("할 일", name: "ok-1").IsValid);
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
            // "set PYLON_" lists variables starting with PYLON_ and fails when there are none.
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
        public List<(string Name, string Agent)> Runs { get; } = [];
        public AutomationRunResult Next { get; set; } = new(true, 0, false, "한 일 요약", TimeSpan.FromSeconds(3), null);

        public Task<AutomationRunResult> RunAsync(AutomationDefinition definition, string agent, CancellationToken cancellationToken)
        {
            Runs.Add((definition.Name, agent));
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

        public string AutomationFile(string name) => Path.Combine(Bot.RootPath, AutomationFiles.FolderName, name + ".md");

        public void Write(string name, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AutomationFile(name))!);
            File.WriteAllText(AutomationFile(name), text);
        }

        public ProjectModel Current => State.GetProject(Bot.Id)!;
    }

    private async Task<Fixture> CreateAsync(bool pinned = true, bool withConfirm = true)
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var folder = ScratchFolder.Create(Path.Combine(_root, "scratch"));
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
        Assert.False(Assert.Single(f.Service.List(f.Bot.RootPath)).IsApproved);
    }

    [Fact]
    public async Task ApprovedAutomation_RunsAtItsTime_Once_AndLeavesARecord()
    {
        var f = await CreateAsync();
        f.Write("daily", DailyAtNine);

        // 08:00: asked, switched on, but not run: its time is 09:00.
        await f.Service.TickAsync();
        var asked = Assert.Single(f.Asked);
        Assert.Contains("매일 09:00", asked);
        Assert.Contains("오늘 할 일을 정리해 줘.", asked);
        Assert.Empty(f.Runner.Runs);
        var info = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(info.IsApproved);
        Assert.Equal(Local(2026, 12, 15, 9, 0), info.NextRunAt);

        f.Now = Local(2026, 12, 15, 8, 59);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 15, 9, 1);
        await f.Service.TickAsync();
        Assert.Equal([("daily", "claude")], f.Runner.Runs);

        // The bot shows a finished run nobody has looked at yet.
        Assert.Equal(WorktreeRunStatus.Completed, f.Current.RunStatus);
        Assert.True(f.Current.RunNeedsReview);
        Assert.Equal("review", f.Current.StatusColorKey);

        info = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.Equal("성공", info.LastResult);
        Assert.Equal(Local(2026, 12, 16, 9, 0), info.NextRunAt);
        var record = File.ReadAllText(info.LastRunFile!);
        Assert.Contains("한 일 요약", record);
        Assert.StartsWith(Path.Combine(f.Bot.RootPath, ".memory"), info.LastRunFile);

        // Later ticks the same day do nothing; nobody is asked twice.
        f.Now = Local(2026, 12, 15, 15, 0);
        await f.Service.TickAsync();
        Assert.Single(f.Runner.Runs);
        Assert.Single(f.Asked);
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
        Assert.Equal(Local(2026, 12, 19, 9, 0), Assert.Single(f.Service.List(f.Bot.RootPath)).NextRunAt);
    }

    [Fact]
    public async Task EditingTheFile_StopsIt_UntilApprovedAgain()
    {
        var f = await CreateAsync();
        f.Write("daily", DailyAtNine);
        await f.Service.TickAsync();

        // e.g. the agent rewrote its own automation to ask for everything.
        f.Write("daily", "---\nschedule: daily 09:00\npermission: full\n---\n다른 일.");
        f.Answer = false;
        f.Now = Local(2026, 12, 15, 9, 1);
        await f.Service.TickAsync();

        Assert.Empty(f.Runner.Runs);
        Assert.Equal(2, f.Asked.Count);
        Assert.Contains("바뀌었습니다", f.Asked[1]);
        Assert.Contains("전체 허용", f.Asked[1]);
        Assert.False(Assert.Single(f.Service.List(f.Bot.RootPath)).IsApproved);

        // "No" is remembered for that version: no question on every tick.
        await f.Service.TickAsync();
        Assert.Equal(2, f.Asked.Count);
    }

    [Fact]
    public async Task TheUser_CanRunOneNow_WithoutSwitchingItOn()
    {
        var f = await CreateAsync(withConfirm: false);
        f.Write("report", "오늘 정리.");

        var result = await f.Service.RunNowAsync(f.Bot, "report");

        Assert.True(result!.Succeeded);
        Assert.Equal([("report", "claude")], f.Runner.Runs);
        Assert.False(Assert.Single(f.Service.List(f.Bot.RootPath)).IsApproved);
        Assert.Null(await f.Service.RunNowAsync(f.Bot, "no-such"));
    }

    [Fact]
    public async Task AFailedRun_ShowsAsFailed()
    {
        var f = await CreateAsync();
        f.Write("report", "오늘 정리.");
        f.Runner.Next = new AutomationRunResult(true, 1, false, "에러", TimeSpan.FromSeconds(1), null);

        await f.Service.RunNowAsync(f.Bot, "report");

        Assert.Equal(WorktreeRunStatus.Failed, f.Current.RunStatus);
        Assert.Equal("failed", f.Current.StatusColorKey);
        Assert.StartsWith("실패", Assert.Single(f.Service.List(f.Bot.RootPath)).LastResult);
    }

    [Fact]
    public async Task ARunBesideAnOpenChat_DoesNotHideTheChatsStatus()
    {
        var f = await CreateAsync();
        f.Write("report", "오늘 정리.");
        // The user is talking to the bot in a terminal and it is waiting for an answer.
        f.State.ApplyAgentHookToProject(f.Bot.Id, AgentHookFacts.From("notification", "claude", "s1", null, null, f.Now, "terminal-1"));

        await f.Service.RunNowAsync(f.Bot, "report");

        Assert.Equal(WorktreeRunStatus.Waiting, f.Current.RunStatus);
    }

    [Fact]
    public async Task AThrowawayPad_IsNotABot()
    {
        var f = await CreateAsync(pinned: false);
        f.Write("daily", DailyAtNine);
        f.Now = Local(2026, 12, 20, 12, 0);

        await f.Service.TickAsync();

        Assert.Empty(f.Service.Bots());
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
        Assert.True(Assert.Single(again.List(f.Bot.RootPath)).IsApproved);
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

        var draft = new AutomationDraft("report", schedule, AutomationPermission.Read, TimeSpan.FromMinutes(20), @"C:\src\app", "첫 줄\r\n둘째 줄");
        var d = Parse(AutomationFiles.Compose(draft), name: "report");

        Assert.True(d.IsValid, d.Error);
        Assert.Equal(draft with { Prompt = "첫 줄\n둘째 줄" }, AutomationDraft.From(d) with { Schedule = schedule });
        Assert.Equal(schedule.Describe(), d.Schedule.Describe());
    }

    private static AutomationDraft Draft(string name = "report", string? workspace = null) =>
        new(name, AutomationSchedule.Manual, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, workspace, "오늘 정리해 줘.");

    [Fact]
    public async Task Editor_Save_IsTheApproval_AndRenamesAndRefusesDuplicates()
    {
        var f = await CreateAsync();

        var (saved, error) = f.Service.Save(f.Bot, Draft(), previousName: null, switchOn: true);
        Assert.Null(error);
        Assert.True(File.Exists(f.AutomationFile("report")));
        Assert.True(Assert.Single(f.Service.List(f.Bot.RootPath)).IsApproved);

        Assert.NotNull(f.Service.Save(f.Bot, Draft(), previousName: null, switchOn: true).Error); // same name again
        Assert.NotNull(f.Service.Save(f.Bot, Draft("Bad Name"), previousName: null, switchOn: true).Error);

        Assert.Null(f.Service.Save(f.Bot, Draft("summary"), previousName: "report", switchOn: false).Error);
        Assert.False(File.Exists(f.AutomationFile("report")));
        var renamed = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.Equal("summary", renamed.Definition.Name);
        Assert.False(renamed.IsApproved);

        // Saved switched off: it is not asked about on the next pass either.
        await f.Service.TickAsync();
        Assert.Empty(f.Asked);

        Assert.Null(f.Service.Delete(renamed.Definition));
        Assert.Empty(f.Service.List(f.Bot.RootPath));
        Assert.NotNull(saved);
    }

    private sealed class FakeTerminal : IAutomationTerminal
    {
        public List<(ProjectModel Project, string Command)> Started { get; } = [];
        public string? Answer { get; set; }

        public Task<string?> StartAsync(ProjectModel project, string launchCommand, CancellationToken cancellationToken)
        {
            Started.Add((project, launchCommand));
            return Task.FromResult(Answer);
        }
    }

    [Fact]
    public async Task AWorkspaceAutomation_OpensThatWorkspacesTerminal_AndOnlyStartsTheAgent()
    {
        var f = await CreateAsync();
        var folder = Directory.CreateDirectory(Path.Combine(_root, "my-app")).FullName;
        var workspace = await f.State.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);
        var terminal = new FakeTerminal();
        f.Service.Terminal = terminal;
        Assert.Contains(f.Service.Workspaces(), p => p.Id == workspace.Id);
        Assert.DoesNotContain(f.Service.Workspaces(), p => p.Id == f.Bot.Id); // a bot is not a place to run in

        f.Service.Save(f.Bot, Draft(workspace: folder) with { Prompt = "PR 목록을 확인해 줘. 'quoted'" }, null, switchOn: true);
        var result = await f.Service.RunNowAsync(f.Bot, "report");

        Assert.Empty(f.Runner.Runs); // nothing ran unattended
        var (project, command) = Assert.Single(terminal.Started);
        Assert.Equal(workspace.Id, project.Id);
        Assert.StartsWith("claude --permission-mode acceptEdits '", command);
        Assert.DoesNotContain("PR 목록", command); // the text goes in a file, never through the shell
        var promptFile = command[(command.IndexOf(": ", StringComparison.Ordinal) + 2)..^1];
        Assert.Contains("PR 목록을 확인해 줘. 'quoted'", File.ReadAllText(promptFile));
        Assert.False(promptFile.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        Assert.True(result!.InTerminal);
        Assert.Equal("작업공간 터미널에서 시작함", Assert.Single(f.Service.List(f.Bot.RootPath)).LastResult);
    }

    [Fact]
    public async Task AWorkspaceAutomation_ThatCannotStart_SaysWhy()
    {
        var f = await CreateAsync();
        var terminal = new FakeTerminal();
        f.Service.Terminal = terminal;
        f.Service.Save(f.Bot, Draft(workspace: Path.Combine(_root, "not-registered")), null, switchOn: true);

        var result = await f.Service.RunNowAsync(f.Bot, "report");

        Assert.False(result!.Started);
        Assert.Empty(terminal.Started);
        Assert.StartsWith("시작하지 못함: 등록된 작업공간이 아닙니다", Assert.Single(f.Service.List(f.Bot.RootPath)).LastResult);

        // A terminal that is already open in the workspace: the window says no, and the run records it.
        var folder = Directory.CreateDirectory(Path.Combine(_root, "busy")).FullName;
        await f.State.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);
        f.Service.Save(f.Bot, Draft("busy", folder), null, switchOn: true);
        terminal.Answer = "터미널이 이미 열려 있음";
        Assert.False((await f.Service.RunNowAsync(f.Bot, "busy"))!.Started);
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
}
