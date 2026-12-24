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

        public Task<string?> StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken)
        {
            Started.Add((project, launchCommand));
            Names.Add(automationName);
            return Task.FromResult(Answer);
        }

        public List<string> Names { get; } = [];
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

        // A workspace automation still starts even when the window already has a terminal there:
        // the opener is asked to start a new tab, and a refusal is recorded as the run result.
        var folder = Directory.CreateDirectory(Path.Combine(_root, "busy")).FullName;
        await f.State.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Uncategorized);
        f.Service.Save(f.Bot, Draft("busy", folder), null, switchOn: true);
        terminal.Answer = "새 탭을 열지 못함";
        Assert.False((await f.Service.RunNowAsync(f.Bot, "busy"))!.Started);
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
        f.Service.Save(f.Bot, Draft("daily-sync"), previousName: null, switchOn: true);

        // 1) Succeeded run on 2026-12-20
        f.Runner.Next = new AutomationRunResult(true, 0, false, "완료", TimeSpan.FromSeconds(4), null);
        await f.Service.RunNowAsync(f.Bot, "daily-sync");

        // 2) Failed run on the same day -> Partial day status
        f.Now = Local(2026, 12, 20, 15, 0);
        f.Runner.Next = new AutomationRunResult(true, 1, false, "오류", TimeSpan.FromSeconds(2), null);
        await f.Service.RunNowAsync(f.Bot, "daily-sync");

        // 3) Legacy markdown log from 5 weeks ago (in previous 4-week page) without a history.jsonl entry
        var legacyFolder = AutomationHistoryStore.RunsFolder(f.Bot.RootPath, "daily-sync");
        Directory.CreateDirectory(legacyFolder);
        var legacyPath = Path.Combine(legacyFolder, "20261110-090000.md");
        File.WriteAllText(legacyPath, "# daily-sync · 2026-11-10 09:00:00\n\n- 결과: 성공\n- 걸린 시간: 7초\n\n예전 출력\n");

        var entries = f.Service.ReadHistory(f.Bot.RootPath, "daily-sync");
        Assert.Equal(3, entries.Count);
        Assert.True(File.Exists(AutomationHistoryStore.HistoryFilePath(f.Bot.RootPath, "daily-sync")));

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
    public async Task SidebarSubtree_ShowsPinnedBotAutomations_AndClickOpensHistoryTabAndLog()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);
        f.Service.Save(f.Bot, Draft("morning-check"), previousName: null, switchOn: true);
        f.Runner.Next = new AutomationRunResult(true, 0, false, "아침 점검 완료", TimeSpan.FromSeconds(3), null);
        await f.Service.RunNowAsync(f.Bot, "morning-check");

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

        var padItem = Assert.Single(sidebar.ScratchPads);
        Assert.True(padItem.HasAutomations);
        var autoItem = Assert.Single(padItem.AutomationItems);
        Assert.Equal("morning-check", autoItem.Name);
        Assert.Equal("on", autoItem.StatusDotKey);

        sidebar.SelectAutomationCommand.Execute(autoItem);

        var docContainer = Assert.IsType<DocumentWorkspaceTabViewModel>(workspace.ActiveTab);
        var historyVm = Assert.IsType<AutomationHistoryTabViewModel>(docContainer.Document);
        Assert.Equal("morning-check", historyVm.AutomationName);
        Assert.Equal(28, historyVm.Days.Count);
        Assert.Equal(autoItem.Key, sidebar.SelectedAutomationKey);

        // Navigate back 4 weeks and return.
        historyVm.PreviousFourWeeksCommand.Execute(null);
        Assert.Equal(-1, historyVm.PageOffset);
        Assert.True(historyVm.CanGoNext);
        historyVm.JumpToCurrentCommand.Execute(null);
        Assert.Equal(0, historyVm.PageOffset);
        Assert.False(historyVm.CanGoNext);

        // Opening a run log opens it inside Pylon's workspace tabs.
        var run = Assert.Single(f.Service.ReadHistory(f.Bot.RootPath, "morning-check"));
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
    public async Task Move_MigratesDefinitionHistoryAndApprovalToAnotherPinnedBot()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);

        var targetDir = ScratchFolder.Create(Path.Combine(_root, "scratch"), f.Now.AddMinutes(1));
        ScratchFolder.Pin(targetDir, "대상봇");
        var targetBot = await ScratchWorkspace.RegisterAsync(f.State, targetDir);

        var unpinnedDir = ScratchFolder.Create(Path.Combine(_root, "scratch"), f.Now.AddMinutes(2));
        var unpinnedBot = await ScratchWorkspace.RegisterAsync(f.State, unpinnedDir);

        f.Service.Save(f.Bot, Draft("weekly-digest"), previousName: null, switchOn: true);
        f.Runner.Next = new AutomationRunResult(true, 0, false, "요약 완료", TimeSpan.FromSeconds(5), null);
        await f.Service.RunNowAsync(f.Bot, "weekly-digest");

        var original = Assert.Single(f.Service.List(f.Bot.RootPath));

        // Unpinned target is refused.
        var (_, unpinnedErr) = f.Service.Move(f.Bot, original.Definition, unpinnedBot);
        Assert.NotNull(unpinnedErr);

        // Self target is refused.
        var (_, selfErr) = f.Service.Move(f.Bot, original.Definition, f.Bot);
        Assert.NotNull(selfErr);

        // Pinned target succeeds and carries file, approval, and history with remapped log path.
        var (moved, err) = f.Service.Move(f.Bot, original.Definition, targetBot);
        Assert.Null(err);
        Assert.NotNull(moved);
        Assert.Empty(f.Service.List(f.Bot.RootPath));

        var targetInfo = Assert.Single(f.Service.List(targetBot.RootPath));
        Assert.Equal("weekly-digest", targetInfo.Definition.Name);
        Assert.True(targetInfo.IsApproved);
        Assert.Equal("성공", targetInfo.LastResult);
        Assert.NotNull(targetInfo.LastRunFile);
        Assert.True(File.Exists(targetInfo.LastRunFile));
        Assert.StartsWith(targetBot.RootPath, targetInfo.LastRunFile, StringComparison.OrdinalIgnoreCase);

        var migratedHistory = f.Service.ReadHistory(targetBot.RootPath, "weekly-digest");
        var entry = Assert.Single(migratedHistory);
        Assert.True(entry.HasRunFile);
        Assert.StartsWith(targetBot.RootPath, entry.RunFilePath!, StringComparison.OrdinalIgnoreCase);

        // Duplicate name collision on target is refused.
        f.Service.Save(f.Bot, Draft("weekly-digest"), previousName: null, switchOn: true);
        var dup = Assert.Single(f.Service.List(f.Bot.RootPath));
        var (_, dupErr) = f.Service.Move(f.Bot, dup.Definition, targetBot);
        Assert.NotNull(dupErr);
    }

    [Fact]
    public async Task DeferToday_Snooze_SkipNext_AndClearDeferral_ControlScheduledRuns()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));
        f.Service.Save(f.Bot, new AutomationDraft("morning", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "할 일"), null, switchOn: true);

        var initial = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.Equal(Local(2026, 12, 21, 9, 0), initial.NextRunAt);
        Assert.False(initial.IsDeferred);

        // Defer today -> skips 12/21 09:00 and moves to 12/22 09:00.
        var afterDeferToday = f.Service.DeferToday(initial.Definition);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterDeferToday);
        var deferredInfo = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(deferredInfo.IsDeferred);
        Assert.StartsWith("미뤄짐 · ", deferredInfo.StatusText);

        // Clear deferral before 09:00 -> returns to 12/21 09:00.
        f.Now = Local(2026, 12, 21, 8, 30);
        f.Service.ClearDeferral(initial.Definition);
        var clearedBeforeDue = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(clearedBeforeDue.IsDeferred);
        Assert.Equal(Local(2026, 12, 21, 9, 0), clearedBeforeDue.NextRunAt);

        // Defer today again; at 09:30 today, TickAsync does NOT run it and the skipped occurrence has already passed.
        f.Service.DeferToday(initial.Definition);
        f.Now = Local(2026, 12, 21, 9, 30);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);
        var afterSkippedPassed = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(afterSkippedPassed.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterSkippedPassed.NextRunAt);
        Assert.Equal("다음 실행 12/22 09:00", afterSkippedPassed.StatusText);

        // Clear deferral after 09:00 -> does NOT fire the already-passed 12/21 09:00 run.
        f.Service.ClearDeferral(initial.Definition);
        var clearedAfterDue = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(clearedAfterDue.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), clearedAfterDue.NextRunAt);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        // Snooze 2 hours from 12/22 09:00 (or from now if due) -> at 12/21 09:30, next is 12/22 09:00 -> snoozed to 12/22 11:00.
        // Test snoozing a due run on a fresh automation at 09:30.
        f.Now = Local(2026, 12, 21, 8, 0);
        f.Service.Save(f.Bot, new AutomationDraft("snooze-test", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "할 일"), null, switchOn: true);
        var snoozeDef = f.Service.Get(f.Bot.RootPath, "snooze-test")!.Definition;
        f.Now = Local(2026, 12, 21, 9, 30);
        var snoozedAt = f.Service.Snooze(snoozeDef, TimeSpan.FromHours(2));
        Assert.Equal(Local(2026, 12, 21, 11, 30), snoozedAt);
        Assert.True(f.Service.Get(f.Bot.RootPath, "snooze-test")!.IsDeferred);

        // Still not due at 11:00; runs at 11:30 and clears deferral.
        f.Now = Local(2026, 12, 21, 11, 0);
        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        f.Now = Local(2026, 12, 21, 11, 30);
        await f.Service.TickAsync();
        Assert.Single(f.Runner.Runs);
        var afterRun = f.Service.Get(f.Bot.RootPath, "snooze-test")!;
        Assert.False(afterRun.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), afterRun.NextRunAt);

        // SkipNext moves 12/22 09:00 -> 12/23 09:00.
        var skippedTo = f.Service.SkipNext(snoozeDef);
        Assert.Equal(Local(2026, 12, 23, 9, 0), skippedTo);
    }

    [Fact]
    public async Task Deferral_ExpiresAfterSkippedOccurrencePasses_AndSidebarShowsNextRunDate()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("mon 09:00", out var weeklyMon, out _));
        f.Service.Save(f.Bot, new AutomationDraft("weekly", weeklyMon, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주간 요약"), null, switchOn: true);

        var initial = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.Equal(Local(2026, 12, 21, 9, 0), initial.NextRunAt);
        Assert.Equal("월 09:00", new SidebarAutomationItem(f.Bot, initial).ScheduleText);

        // Defer today -> pushed to next Monday (12/28 09:00); sidebar shows next run date instead of "미뤄짐".
        f.Service.DeferToday(initial.Definition);
        var deferred = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(deferred.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), deferred.NextRunAt);
        Assert.Equal("12/28 09:00", new SidebarAutomationItem(f.Bot, deferred).ScheduleText);

        var changedCount = 0;
        f.Service.Changed += () => changedCount++;

        // Next day (Tuesday 12/22): deferral has expired, TickAsync fires Changed, NextRunAt stays 12/28 09:00 (not pushed further).
        f.Now = Local(2026, 12, 22, 10, 0);
        await f.Service.TickAsync();
        Assert.Equal(1, changedCount);
        Assert.Empty(f.Runner.Runs);

        var nextDay = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(nextDay.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), nextDay.NextRunAt);
        Assert.Equal("다음 실행 12/28 09:00", nextDay.StatusText);
        Assert.Equal("월 09:00", new SidebarAutomationItem(f.Bot, nextDay).ScheduleText);
        Assert.Null(f.Service.PreviewPullEarlier(initial.Definition));

        // Another day passes (Wednesday 12/23): still stays fixed at 12/28 09:00.
        f.Now = Local(2026, 12, 23, 10, 0);
        await f.Service.TickAsync();
        var wednesday = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(wednesday.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), wednesday.NextRunAt);
    }

    [Fact]
    public async Task PullEarlier_StepsBackDeferredAndSnoozedRuns_WithoutTriggeringPastOccurrences()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0); // Monday 08:00
        Assert.True(AutomationSchedule.TryParse("mon 09:00", out var weeklyMon, out _));
        f.Service.Save(f.Bot, new AutomationDraft("weekly", weeklyMon, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주간 요약"), null, switchOn: true);
        var def = Assert.Single(f.Service.List(f.Bot.RootPath)).Definition;

        // Accidentally skip 3 times: 12/21 -> 12/28 -> 1/4 -> 1/11.
        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.SkipNext(def));
        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.SkipNext(def));
        Assert.Equal(Local(2027, 1, 11, 9, 0), f.Service.SkipNext(def));

        // Pull earlier once on Mon 08:00 -> 1/4 09:00.
        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.PreviewPullEarlier(def));
        Assert.Equal(Local(2027, 1, 4, 9, 0), f.Service.PullEarlier(def));
        var afterFirstPull = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(afterFirstPull.IsDeferred);
        Assert.Equal("1/4 09:00", new SidebarAutomationItem(f.Bot, afterFirstPull).ScheduleText);

        // Next day (Tue 12/22 10:00): still deferred because 12/28 09:00 (future) is still skipped.
        f.Now = Local(2026, 12, 22, 10, 0);
        var onTuesday = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(onTuesday.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.PreviewPullEarlier(def));

        // Pull earlier on Tue 12/22 -> lands on 12/28 09:00 (not past 12/21 09:00!) and clears IsDeferred.
        Assert.Equal(Local(2026, 12, 28, 9, 0), f.Service.PullEarlier(def));
        var pulledToNextMon = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.False(pulledToNextMon.IsDeferred);
        Assert.Equal(Local(2026, 12, 28, 9, 0), pulledToNextMon.NextRunAt);
        Assert.Null(f.Service.PreviewPullEarlier(def));

        await f.Service.TickAsync();
        Assert.Empty(f.Runner.Runs);

        // Snooze pull-earlier steps back 1 hour at a time back to regular scheduled time.
        f.Now = Local(2026, 12, 21, 8, 0);
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));
        f.Service.Save(f.Bot, new AutomationDraft("daily-snooze", daily, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "매일"), null, switchOn: true);
        var dailyDef = f.Service.Get(f.Bot.RootPath, "daily-snooze")!.Definition;
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.Snooze(dailyDef, TimeSpan.FromHours(3)));
        Assert.Equal(Local(2026, 12, 21, 11, 0), f.Service.PullEarlier(dailyDef));
        Assert.Equal(Local(2026, 12, 21, 10, 0), f.Service.PullEarlier(dailyDef));
        Assert.Equal(Local(2026, 12, 21, 9, 0), f.Service.PullEarlier(dailyDef));
        Assert.False(f.Service.Get(f.Bot.RootPath, "daily-snooze")!.IsDeferred);
        Assert.Null(f.Service.PreviewPullEarlier(dailyDef));

        // Interval schedule pull-earlier steps back by interval.
        Assert.True(AutomationSchedule.TryParse("every 2h", out var every2h, out _));
        f.Service.Save(f.Bot, new AutomationDraft("interval-job", every2h, AutomationPermission.Edit, AutomationFiles.DefaultTimeout, null, "주기"), null, switchOn: true);
        var intervalDef = f.Service.Get(f.Bot.RootPath, "interval-job")!.Definition;
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.SkipNext(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 14, 0), f.Service.SkipNext(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 12, 0), f.Service.PullEarlier(intervalDef));
        Assert.Equal(Local(2026, 12, 21, 10, 0), f.Service.PullEarlier(intervalDef));
        Assert.False(f.Service.Get(f.Bot.RootPath, "interval-job")!.IsDeferred);
        Assert.Null(f.Service.PreviewPullEarlier(intervalDef));
    }

    [Fact]
    public async Task Move_PreservesApprovalAndDeferral_AndTickDoesNotReaskOrReset()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 21, 8, 0);
        Assert.True(AutomationSchedule.TryParse("daily 09:00", out var daily, out _));

        var targetDir = ScratchFolder.Create(Path.Combine(_root, "scratch"), f.Now.AddMinutes(1));
        ScratchFolder.Pin(targetDir, "대상봇");
        var targetBot = await ScratchWorkspace.RegisterAsync(f.State, targetDir);

        f.Service.Save(f.Bot, new AutomationDraft("morning-brief", daily, AutomationPermission.Full, TimeSpan.FromMinutes(25), null, "아침 요약"), null, switchOn: true);
        var original = Assert.Single(f.Service.List(f.Bot.RootPath));
        f.Service.DeferToday(original.Definition);
        var deferredOriginal = Assert.Single(f.Service.List(f.Bot.RootPath));
        Assert.True(deferredOriginal.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), deferredOriginal.NextRunAt);

        var (moved, err) = f.Service.Move(f.Bot, deferredOriginal.Definition, targetBot);
        Assert.Null(err);
        Assert.NotNull(moved);

        var migrated = Assert.Single(f.Service.List(targetBot.RootPath));
        Assert.True(migrated.IsApproved);
        Assert.True(migrated.IsDeferred);
        Assert.Equal(Local(2026, 12, 22, 9, 0), migrated.NextRunAt);
        Assert.Equal(AutomationPermission.Full, migrated.Definition.Permission);
        Assert.Equal(TimeSpan.FromMinutes(25), migrated.Definition.Timeout);
        Assert.Equal("daily 09:00", migrated.Definition.Schedule.ToText());

        // Subsequent TickAsync at 09:30 today neither re-asks approval nor runs (deferral preserved).
        f.Now = Local(2026, 12, 21, 9, 30);
        await f.Service.TickAsync();
        Assert.Empty(f.Asked);
        Assert.Empty(f.Runner.Runs);
    }

    [Fact]
    public async Task SidebarAutomationClick_SwitchesToDedicatedArea_AndClosingReturnsToParentBot()
    {
        var f = await CreateAsync();
        f.Now = Local(2026, 12, 20, 9, 0);
        f.Service.Save(f.Bot, Draft("alpha"), previousName: null, switchOn: true);
        f.Service.Save(f.Bot, Draft("beta"), previousName: null, switchOn: true);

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
        var pad = Assert.Single(sidebar.ScratchPads);
        Assert.Equal(2, pad.AutomationItems.Count);
        var alpha = pad.AutomationItems.Single(a => a.Name == "alpha");
        var beta = pad.AutomationItems.Single(a => a.Name == "beta");

        // Open a terminal in the parent bot's main area (worktreeId = null).
        workspace.SwitchProjectScope(f.Bot.Id);
        workspace.OpenOrFocusPowerShell(f.Bot.RootPath, f.Bot.Name, projectId: f.Bot.Id);
        Assert.Single(workspace.PrimaryTabs);

        // Clicking 'alpha' switches to its dedicated area (1 tab visible, not added beside the bot's terminal).
        sidebar.SelectAutomationCommand.Execute(alpha);
        Assert.Equal(f.Bot.Id, workspace.ActiveProjectId);
        Assert.Equal(AutomationHistoryTabViewModel.AreaScopeFor("alpha"), workspace.ActiveWorktreeId);
        var alphaCard = Assert.IsType<DocumentWorkspaceTabViewModel>(Assert.Single(workspace.PrimaryTabs));
        Assert.Equal("alpha", Assert.IsType<AutomationHistoryTabViewModel>(alphaCard.Document).AutomationName);

        // Clicking 'beta' switches directly to 'beta's own area (still 1 tab visible).
        sidebar.SelectAutomationCommand.Execute(beta);
        Assert.Equal(AutomationHistoryTabViewModel.AreaScopeFor("beta"), workspace.ActiveWorktreeId);
        var betaCard = Assert.IsType<DocumentWorkspaceTabViewModel>(Assert.Single(workspace.PrimaryTabs));
        Assert.Equal("beta", Assert.IsType<AutomationHistoryTabViewModel>(betaCard.Document).AutomationName);

        // Closing the active automation history card returns cleanly to the parent bot's main area.
        workspace.CloseTab(betaCard);
        Assert.Equal(f.Bot.Id, workspace.ActiveProjectId);
        Assert.Null(workspace.ActiveWorktreeId);
        Assert.Null(sidebar.SelectedAutomationKey);
        Assert.Single(workspace.PrimaryTabs);
        Assert.IsType<TerminalTabViewModel>(workspace.PrimaryTabs[0]);

        shell.Shutdown();
    }
}
