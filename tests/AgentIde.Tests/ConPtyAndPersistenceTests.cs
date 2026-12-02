using System.Text;
using System.Text.RegularExpressions;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Notifications;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class ConPtyAndPersistenceTests
{
    [Fact]
    public async Task ConPtySession_SupportsRawInput_Resize_AndRealWorkingDirectoryOutput()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"agentide-conpty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var outputBuffer = new StringBuilder();
            var sync = new object();
            var markerTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var session = new PowerShellSession(new PowerShellSessionOptions(
                tempDir,
                new Dictionary<string, string> { ["AGENTIDE_TEST_KEY"] = "conpty-ok" },
                InitialCols: 100,
                InitialRows: 28));

            session.OutputReceived += (_, chunk) =>
            {
                string plain;
                lock (sync)
                {
                    outputBuffer.Append(chunk);
                    plain = StripAnsi(outputBuffer.ToString());
                }

                if (plain.Contains("CONPTY_MARKER_42", StringComparison.Ordinal) &&
                    plain.Contains("VAL=conpty-ok", StringComparison.Ordinal))
                {
                    markerTcs.TrySetResult(plain);
                }
            };

            session.Start();
            Assert.True(session.IsRunning);

            // Resize pseudo console and verify interactive raw input works after resize.
            session.Resize(132, 36);
            await Task.Delay(500);
            await session.SendInputAsync("Write-Output \"CONPTY_MARKER_42 VAL=$env:AGENTIDE_TEST_KEY\"\r");

            var completed = await Task.WhenAny(markerTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (completed != markerTcs.Task)
            {
                string rawDump;
                lock (sync)
                {
                    rawDump = outputBuffer.ToString();
                }

                Assert.Fail($"ConPTY output timed out. Raw len={rawDump.Length}, JSON={System.Text.Json.JsonSerializer.Serialize(rawDump)}");
            }

            var output = await markerTcs.Task;
            Assert.Contains("CONPTY_MARKER_42", output);
            Assert.Contains("VAL=conpty-ok", output);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppStatePersistence_FirstRunSeeds_ThenRoundTripsBotsGroupsProjectsThemeScopeAndTabs()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-state-rt-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var projDir = Path.Combine(tempRoot, "my-real-proj");
        Directory.CreateDirectory(projDir);

        try
        {
            // === Run 1: First run (no state.json) -> seeds defaults, user mutates state & shuts down ===
            var store1 = new JsonAppStateStore(statePath);
            var harness1 = new BotHarnessService(botsRoot);
            var botSessionStore1 = new BotSessionStore(harness1);
            var git1 = new GitService();
            var state1 = new WorkspaceStateService(git1, seedData: null, harness1, store1);
            var theme1 = new ThemeService();
            var api1 = new FakeLocalApiInfo();
            var dispatcher = new ImmediateUiDispatcher();
            var sessionFactory1 = new FakePowerShellSessionFactory();

            Assert.False(state1.HasLoadedPersistedState);
            Assert.True(File.Exists(statePath));

            var sidebar1 = new LeftSidebarViewModel(state1, new FakeFolderPickerService(), harness1);
            var workspace1 = new WorkspaceTabsViewModel(
                sessionFactory1,
                dispatcher,
                new MarkdownRenderService(),
                api1,
                new FileSystemService(),
                theme1,
                botSessionStore1,
                harness1);
            var inspector1 = new RightInspectorViewModel(state1, git1, new FileSystemService(), new DiffService());
            var notifications1 = new BotNotificationsViewModel(state1, api1, dispatcher);
            var shell1 = new MainShellViewModel(
                state1,
                api1,
                dispatcher,
                sidebar1,
                workspace1,
                inspector1,
                theme1,
                notifications1,
                harness1);

            await shell1.InitializeAsync();

            // Mutate bots, groups, projects, job approval, theme, scope, and open tabs
            var customGroup = state1.AddProjectGroup("연구 프로젝트");
            var customProject = await state1.RegisterLocalProjectAsync(projDir, activeJobId: null, customGroup.Id);
            var customBot = state1.AddBot(
                "영속봇",
                "영속 저장 테스트",
                AgentType.Claude,
                "재기동 후 유지 확인",
                activeJobId: null,
                Path.Combine(botsRoot, "persist-bot"),
                BotRolePreset.Backend,
                scaffoldHarness: true);
            state1.ApproveJob(SampleWorkspaceSeed.Job1Id);

            shell1.ToggleThemeCommand.Execute(null); // Dark -> Light
            await shell1.ApplyScopeAsync(JobScopeOption.All);

            // Open custom bot terminal + emit some output so session.json is written too
            shell1.Sidebar.SelectBotCommand.Execute(customBot);
            var botTab1 = Assert.IsType<TerminalTabViewModel>(shell1.Workspace.ActiveTab);
            var botSession1 = sessionFactory1.CreatedSessions.Last();
            botSession1.EmitOutput("hello from previous bot run\r\n");

            // Open project PowerShell tab
            shell1.Sidebar.SelectProjectCommand.Execute(customProject);
            Assert.Equal(AppThemeMode.Light, theme1.CurrentTheme);

            // Shutdown persists both bot sessions and app state before closing tabs
            shell1.Shutdown();

            // === Run 2: Cold restart reading the same state.json ===
            var store2 = new JsonAppStateStore(statePath);
            var harness2 = new BotHarnessService(botsRoot);
            var botSessionStore2 = new BotSessionStore(harness2);
            var git2 = new GitService();
            var state2 = new WorkspaceStateService(git2, seedData: null, harness2, store2);
            var theme2 = new ThemeService();
            var api2 = new FakeLocalApiInfo();
            var sessionFactory2 = new FakePowerShellSessionFactory();

            Assert.True(state2.HasLoadedPersistedState);

            var sidebar2 = new LeftSidebarViewModel(state2, new FakeFolderPickerService(), harness2);
            var workspace2 = new WorkspaceTabsViewModel(
                sessionFactory2,
                dispatcher,
                new MarkdownRenderService(),
                api2,
                new FileSystemService(),
                theme2,
                botSessionStore2,
                harness2);
            var inspector2 = new RightInspectorViewModel(state2, git2, new FileSystemService(), new DiffService());
            var notifications2 = new BotNotificationsViewModel(state2, api2, dispatcher);
            var shell2 = new MainShellViewModel(
                state2,
                api2,
                dispatcher,
                sidebar2,
                workspace2,
                inspector2,
                theme2,
                notifications2,
                harness2);

            await shell2.InitializeAsync();

            // Verify bots, groups, projects, jobs, theme, scope, and open tabs were restored!
            Assert.Contains(state2.GetAllBots(), b => b.Id == customBot.Id && b.Name == "영속봇");
            Assert.Contains(state2.GetProjectGroups(), g => g.Id == customGroup.Id && g.Name == "연구 프로젝트");
            Assert.Contains(state2.GetAllProjects(), p => p.Id == customProject.Id && p.GroupId == customGroup.Id);
            Assert.False(state2.GetJob(SampleWorkspaceSeed.Job1Id)!.IsApprovalPending);
            Assert.Equal(AppThemeMode.Light, theme2.CurrentTheme);
            Assert.False(shell2.IsDarkTheme);
            Assert.True(shell2.SelectedScope!.IsAll);

            var restoredBotTab = shell2.Workspace.Tabs
                .OfType<TerminalTabViewModel>()
                .FirstOrDefault(t => t.BotId == customBot.Id);
            Assert.NotNull(restoredBotTab);
            var initialReplay = restoredBotTab.AttachRendererAndTakeInitialOutput();
            Assert.Contains("hello from previous bot run", initialReplay);
            Assert.Contains("이전 세션 기록 복원", initialReplay);

            Assert.Contains(
                shell2.Workspace.Tabs.OfType<TerminalTabViewModel>(),
                t => !t.IsAgentTerminal && string.Equals(t.WorkingDirectory, projDir, StringComparison.OrdinalIgnoreCase));

            shell2.Shutdown();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void BotSessionStore_SavesAndRestoresWorkingDirTranscriptAndResumeFlag_WhileReusingLiveTab()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-botsess-{Guid.NewGuid():N}");
        var harnessDir = Path.Combine(tempRoot, "my-bot");
        var customWorkDir = Path.Combine(tempRoot, "work-dir");
        Directory.CreateDirectory(harnessDir);
        Directory.CreateDirectory(customWorkDir);

        try
        {
            var harnessService = new BotHarnessService(tempRoot);
            var sessionStore = new BotSessionStore(harnessService);
            var sessionFactory = new FakePowerShellSessionFactory();
            var workspace = new WorkspaceTabsViewModel(
                sessionFactory,
                new ImmediateUiDispatcher(),
                new MarkdownRenderService(),
                new FakeLocalApiInfo(),
                new FileSystemService(),
                new ThemeService(),
                sessionStore,
                harnessService);

            var bot = new BotModel(
                "bot-resume-1",
                "재개봇",
                "백엔드",
                AgentType.Claude,
                "세션 재개 테스트",
                BotStatus.Idle,
                "대기",
                harnessDir,
                BotRolePreset.Backend);

            // First open: opens in bot's harness folder and launches `claude`
            var tab1 = workspace.OpenOrFocusAgentTerminal(bot, [], tempRoot);
            Assert.Equal(harnessDir, tab1.WorkingDirectory);
            Assert.Equal("claude", sessionFactory.CreatedSessions[0].Options.StartupCommand);

            // Re-clicking same bot while tab is open MUST reuse existing live tab (no new session)
            var tab1Again = workspace.OpenOrFocusAgentTerminal(bot, [], tempRoot);
            Assert.Same(tab1, tab1Again);
            Assert.Single(sessionFactory.CreatedSessions);

            // Emit output including OSC 9;9 working directory update + query sequence that must be sanitized
            sessionFactory.CreatedSessions[0].EmitOutput($"\x1B]9;9;{customWorkDir}\x07\x1B[6nBuild succeeded!\r\n");
            tab1.UpdateAgentSession("sess-abc-999", resumeOnReopen: true);

            // Close tab -> flushes session.json to harness folder
            workspace.CloseTab(tab1);
            var sessionFile = sessionStore.GetSessionFilePath(bot);
            Assert.True(File.Exists(sessionFile));

            var loaded = sessionStore.Load(bot);
            Assert.NotNull(loaded);
            Assert.Equal(customWorkDir, loaded.LastWorkingDirectory);
            Assert.Equal("sess-abc-999", loaded.LastAgentSessionId);
            Assert.True(loaded.ResumeOnReopen);
            Assert.Contains("Build succeeded!", loaded.LastTranscript);
            Assert.DoesNotContain("\x1B[6n", loaded.LastTranscript);

            // Re-open bot -> restores LastWorkingDirectory, transcript, and resume command!
            var tab2 = workspace.OpenOrFocusAgentTerminal(bot, [], tempRoot);
            Assert.Equal(customWorkDir, tab2.WorkingDirectory);
            Assert.Equal("claude --resume sess-abc-999", sessionFactory.CreatedSessions[1].Options.StartupCommand);

            var replay = tab2.AttachRendererAndTakeInitialOutput();
            Assert.Contains("Build succeeded!", replay);
            Assert.Contains("이전 세션 기록 복원", replay);

            workspace.CloseAll();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static string StripAnsi(string input)
    {
        return Regex.Replace(
            input,
            @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
            string.Empty);
    }
}
