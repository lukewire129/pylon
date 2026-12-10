using System.Text;
using System.Text.RegularExpressions;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using Grove.Core.ViewModels.Features.Inspector;
using Grove.Core.ViewModels.Features.Sidebar;
using Grove.Core.ViewModels.Features.Workspace;
using Grove.Core.ViewModels.Shell;

namespace Grove.Tests;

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
            var state1 = new WorkspaceStateService(git1, SampleWorkspaceSeed.Create(botsRootDirectory: harness1.BaseBotsDirectory), harness1, store1);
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
            var shell1 = new MainShellViewModel(
                state1,
                api1,
                dispatcher,
                sidebar1,
                workspace1,
                inspector1,
                theme1,
                harness1);

            await shell1.InitializeAsync();

            // Mutate bots, groups, projects, work approval, theme, scope, and open tabs
            var customGroup = state1.AddProjectGroup("연구 프로젝트");
            var customProject = await state1.RegisterLocalProjectAsync(projDir, activeWorkId: null, customGroup.Id);
            var customBot = state1.AddBot(
                "영속봇",
                "영속 저장 테스트",
                AgentType.Claude,
                "재기동 후 유지 확인",
                activeWorkId: null,
                Path.Combine(botsRoot, "persist-bot"),
                BotRolePreset.Backend,
                scaffoldHarness: true);
            state1.ApproveWork(SampleWorkspaceSeed.Work1Id);

            shell1.ToggleThemeCommand.Execute(null); // Dark -> Light
            await shell1.ApplyScopeAsync(WorkScopeOption.All);

            // Open custom bot terminal + emit some output so session.json is written too
            shell1.Sidebar.SelectBotCommand.Execute(customBot);
            var botTab1 = Assert.IsType<TerminalTabViewModel>(shell1.Workspace.ActiveTab);
            var botSession1 = sessionFactory1.CreatedSessions.Last();
            botSession1.EmitOutput("hello from previous bot run\r\n");

            // Select project and explicitly open its PowerShell tab
            shell1.Sidebar.SelectProjectCommand.Execute(customProject);
            await Task.Delay(50);
            shell1.Inspector.OpenActiveTargetPowerShellCommand.Execute(null);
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
            var shell2 = new MainShellViewModel(
                state2,
                api2,
                dispatcher,
                sidebar2,
                workspace2,
                inspector2,
                theme2,
                harness2);

            await shell2.InitializeAsync();

            // Verify bots, groups, projects, works, theme, scope, and open tabs were restored!
            Assert.Contains(state2.GetAllBots(), b => b.Id == customBot.Id && b.Name == "영속봇");
            Assert.Contains(state2.GetProjectGroups(), g => g.Id == customGroup.Id && g.Name == "연구 프로젝트");
            Assert.Contains(state2.GetAllProjects(), p => p.Id == customProject.Id && p.GroupId == customGroup.Id);
            Assert.False(state2.GetWork(SampleWorkspaceSeed.Work1Id)!.IsApprovalPending);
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

    [Fact]
    public async Task AppStatePersistence_MigratesLegacyJobsSchema_AndSavesAsNewWorkSchema()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-state-mig-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        var botsRoot = Path.Combine(tempRoot, "bots");
        Directory.CreateDirectory(tempRoot);

        try
        {
            const string legacyJson = """
                {
                  "schemaVersion": 1,
                  "savedAt": "2026-12-01T10:00:00+09:00",
                  "bots": [
                    {
                      "id": "bot-arch",
                      "name": "아키텍트봇",
                      "role": "도메인 설계",
                      "agentType": "claude",
                      "description": "기존 봇",
                      "status": "working",
                      "currentActivity": "작업 중",
                      "harnessPath": "",
                      "rolePreset": "orchestrator",
                      "lastWorkingDirectory": ""
                    }
                  ],
                  "projectGroups": [
                    {
                      "id": "grp-company",
                      "name": "회사 프로젝트",
                      "isDefault": true
                    }
                  ],
                  "projects": [
                    {
                      "id": "proj-checkout",
                      "name": "CheckoutPlatform",
                      "rootPath": "C:\\workspaces\\CheckoutPlatform",
                      "defaultBranch": "main",
                      "description": "결제 저장소",
                      "isRealPath": false,
                      "groupId": "grp-company"
                    }
                  ],
                  "worktrees": [
                    {
                      "id": "wt-legacy-1",
                      "projectId": "proj-checkout",
                      "jobId": "job-1",
                      "name": "wt-legacy-1",
                      "branchName": "feat/legacy-branch",
                      "path": "C:\\workspaces\\CheckoutPlatform\\.wt\\legacy-1",
                      "assignedBotId": "bot-arch",
                      "taskSummary": "레거시 워크트리 요약",
                      "status": "inProgress",
                      "durationMinutes": 25,
                      "changedFilesCount": 2,
                      "isRealPath": false,
                      "purpose": "레거시 상태 마이그레이션 보존 확인"
                    }
                  ],
                  "subtasks": [
                    {
                      "id": "sub-legacy-1",
                      "jobId": "job-1",
                      "worktreeId": "wt-legacy-1",
                      "assignedBotId": "bot-arch",
                      "title": "하위 작업 1",
                      "description": "마이그레이션 대상 하위 작업",
                      "status": "inProgress",
                      "durationMinutes": 10
                    }
                  ],
                  "jobs": [
                    {
                      "id": "job-1",
                      "title": "Job #1 · 결제 모듈 리팩토링 & UI 개편",
                      "summary": "기존 저장된 샘플 티켓 데이터",
                      "status": "pendingApproval",
                      "isApprovalPending": true,
                      "pendingApprovalNote": "마이그레이션 승인 대기 항목",
                      "participantBotIds": ["bot-arch"],
                      "relatedProjectIds": ["proj-checkout"],
                      "createdAt": "2026-12-01T09:00:00+09:00"
                    }
                  ],
                  "a2AEvents": [
                    {
                      "id": "a2a-legacy-1",
                      "jobId": "job-1",
                      "fromBotId": "bot-arch",
                      "toBotId": "bot-arch",
                      "message": "레거시 A2A 메시지",
                      "timestamp": "2026-12-01T09:30:00+09:00",
                      "isActive": true
                    }
                  ],
                  "botProposals": [
                    {
                      "id": "prop-legacy-1",
                      "kind": "create",
                      "status": "pending",
                      "createdAt": "2026-12-01T09:45:00+09:00",
                      "requestedBy": "local-api",
                      "reason": "레거시 제안",
                      "targetBotId": null,
                      "botName": "제안봇",
                      "role": "백엔드",
                      "rolePreset": "backend",
                      "agentType": "claude",
                      "description": "설명",
                      "harnessPath": "",
                      "activeJobId": "job-1",
                      "preserveHarnessOnDisk": true
                    }
                  ],
                  "ui": {
                    "themeMode": "light",
                    "lastSelectedJobId": "job-1",
                    "isAllScope": false,
                    "openTabs": [
                      {
                        "tabKey": "graph:job-1",
                        "kind": "jobGraph",
                        "title": "그래프 · Job #1",
                        "jobId": "job-1"
                      }
                    ],
                    "activeTabKey": "graph:job-1"
                  }
                }
                """;

            await File.WriteAllTextAsync(statePath, legacyJson, Encoding.UTF8);

            var store = new JsonAppStateStore(statePath);
            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Single(loaded.Works);
            Assert.Equal("job-1", loaded.Works[0].Id);
            Assert.Equal("Job #1 · 결제 모듈 리팩토링 & UI 개편", loaded.Works[0].Title);
            Assert.Equal("job-1", loaded.Worktrees[0].WorkId);
            Assert.Equal("job-1", loaded.Subtasks[0].WorkId);
            Assert.Equal("job-1", loaded.Ui.LastSelectedWorkId);
            Assert.Single(loaded.Ui.OpenTabs);
            Assert.Equal(PersistedTabKind.WorkGraph, loaded.Ui.OpenTabs[0].Kind);
            Assert.Equal("job-1", loaded.Ui.OpenTabs[0].WorkId);

            // End-to-end startup with migrated state + save in new schema
            var harness = new BotHarnessService(botsRoot);
            var git = new GitService();
            var state = new WorkspaceStateService(git, seedData: null, harness, store);
            var theme = new ThemeService();
            var api = new FakeLocalApiInfo();
            var dispatcher = new ImmediateUiDispatcher();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness);
            var workspace = new WorkspaceTabsViewModel(
                new FakePowerShellSessionFactory(),
                dispatcher,
                new MarkdownRenderService(),
                api,
                new FileSystemService(),
                theme,
                new BotSessionStore(harness),
                harness);
            var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
            var shell = new MainShellViewModel(
                state,
                api,
                dispatcher,
                sidebar,
                workspace,
                inspector,
                theme,
                harness);

            Assert.True(state.HasLoadedPersistedState);
            await shell.InitializeAsync();

            Assert.Equal("job-1", shell.SelectedScope?.WorkId);
            Assert.Equal("Job #1 · 결제 모듈 리팩토링 & UI 개편", shell.SelectedScope?.DisplayName);
            var termTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.NotNull(termTab);
            shell.OpenActiveWorkGraph();

            shell.Shutdown();

            var savedJson = await File.ReadAllTextAsync(statePath, Encoding.UTF8);
            using var savedDoc = System.Text.Json.JsonDocument.Parse(savedJson);
            var root = savedDoc.RootElement;
            Assert.Equal(AppPersistedState.CurrentSchemaVersion, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.TryGetProperty("works", out var worksProp));
            Assert.Equal(1, worksProp.GetArrayLength());
            Assert.False(root.TryGetProperty("jobs", out _));
            Assert.True(root.GetProperty("worktrees")[0].TryGetProperty("workId", out _));
            Assert.False(root.GetProperty("worktrees")[0].TryGetProperty("jobId", out _));
            Assert.True(root.GetProperty("subtasks")[0].TryGetProperty("workId", out _));
            Assert.True(root.GetProperty("ui").TryGetProperty("lastSelectedWorkId", out var selectedWorkProp));
            Assert.Equal("job-1", selectedWorkProp.GetString());
            Assert.False(root.GetProperty("ui").TryGetProperty("lastSelectedJobId", out _));
            var openTabKinds = root.GetProperty("ui").GetProperty("openTabs")
                .EnumerateArray()
                .Select(t => t.GetProperty("kind").GetString())
                .ToList();
            Assert.Contains("workGraph", openTabKinds);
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
    public void AppStatePersistence_MigratesTicketKeysToWork_SavesOnlyWorkKeys_AndBacksUpOnce()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"grove-ticket-migrate-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // A state file written before "ticket" was renamed to "work".
            const string ticketJson = """
                {
                  "schemaVersion": 2,
                  "savedAt": "2026-12-09T10:00:00+09:00",
                  "bots": [],
                  "projectGroups": [],
                  "projects": [],
                  "worktrees": [
                    { "id": "wt-1", "projectId": "p1", "ticketId": "ticket-a", "name": "a", "branchName": "feat/a",
                      "path": "C:\\repo\\a", "assignedBotId": "", "taskSummary": "", "status": "inProgress",
                      "durationMinutes": 1, "changedFilesCount": 0, "isRealPath": false }
                  ],
                  "subtasks": [
                    { "id": "st-1", "ticketId": "ticket-a", "worktreeId": "wt-1", "assignedBotId": "", "title": "t",
                      "description": "", "status": "planned", "durationMinutes": 0 }
                  ],
                  "tickets": [
                    {
                      "id": "ticket-a",
                      "title": "옛 작업",
                      "summary": "",
                      "status": "inProgress",
                      "isApprovalPending": false,
                      "pendingApprovalNote": null,
                      "participantBotIds": [],
                      "relatedProjectIds": [],
                      "createdAt": "2026-12-09T09:00:00+09:00",
                      "activityLog": [
                        { "id": "act-1", "ticketId": "ticket-a", "worktreeId": "wt-1", "source": "s", "title": "t",
                          "body": "b", "createdAt": "2026-12-09T09:30:00+09:00" }
                      ]
                    }
                  ],
                  "ui": {
                    "themeMode": "dark",
                    "lastSelectedTicketId": "ticket-a",
                    "isAllScope": false,
                    "openTabs": [
                      { "tabKey": "graph:ticket-a", "kind": "ticketGraph", "title": "g", "ticketId": "ticket-a" }
                    ],
                    "activeTabKey": null
                  }
                }
                """;
            File.WriteAllText(statePath, ticketJson, Encoding.UTF8);

            var store = new JsonAppStateStore(statePath);
            var loaded = store.Load()!;
            Assert.Equal("ticket-a", Assert.Single(loaded.Works).Id);
            Assert.Equal("ticket-a", loaded.Works[0].SafeActivityLog.Single().WorkId);
            Assert.Equal("ticket-a", loaded.Worktrees.Single().WorkId);
            Assert.Equal("ticket-a", loaded.Subtasks.Single().WorkId);
            Assert.Equal("ticket-a", loaded.Ui.LastSelectedWorkId);
            var tab = loaded.Ui.OpenTabs.Single();
            Assert.Equal(PersistedTabKind.WorkGraph, tab.Kind);
            Assert.Equal("ticket-a", tab.WorkId);

            // The untouched original is kept once, before the first rewrite.
            var backupPath = statePath + ".bak-tickets";
            Assert.Equal(ticketJson, File.ReadAllText(backupPath, Encoding.UTF8));

            store.Save(loaded);
            var saved = File.ReadAllText(statePath, Encoding.UTF8);
            Assert.DoesNotContain("ticketId", saved, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"tickets\"", saved, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ticketGraph", saved, StringComparison.OrdinalIgnoreCase);

            // An older build writing "tickets" again must not overwrite the first backup.
            File.WriteAllText(statePath, ticketJson.Replace("옛 작업", "다시 쓴 작업"), Encoding.UTF8);
            Assert.Equal("다시 쓴 작업", store.Load()!.Works.Single().Title);
            Assert.Equal(ticketJson, File.ReadAllText(backupPath, Encoding.UTF8));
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
    public void AppStatePersistence_PrefersNewWorkKeysOverLegacyKeys_AndSupportsSelectedJobIdFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-state-pref-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            const string mixedJson = """
                {
                  "schemaVersion": 2,
                  "savedAt": "2026-12-02T10:00:00+09:00",
                  "bots": [],
                  "projectGroups": [],
                  "projects": [],
                  "worktrees": [],
                  "subtasks": [],
                  "tickets": [
                    {
                      "id": "ticket-new",
                      "title": "티켓 #1 · 신규 스키마 우선",
                      "summary": "신규 키가 우선 적용됩니다.",
                      "status": "inProgress",
                      "isApprovalPending": false,
                      "pendingApprovalNote": null,
                      "participantBotIds": [],
                      "relatedProjectIds": [],
                      "createdAt": "2026-12-02T09:00:00+09:00"
                    }
                  ],
                  "jobs": [
                    {
                      "id": "job-old",
                      "title": "Old Legacy Entry",
                      "summary": "무시되어야 함",
                      "status": "planned",
                      "isApprovalPending": false,
                      "pendingApprovalNote": null,
                      "participantBotIds": [],
                      "relatedProjectIds": [],
                      "createdAt": "2026-12-01T09:00:00+09:00"
                    }
                  ],
                  "a2AEvents": [],
                  "botProposals": [],
                  "ui": {
                    "themeMode": "dark",
                    "selectedJobId": "ticket-new",
                    "isAllScope": false,
                    "openTabs": [],
                    "activeTabKey": null
                  }
                }
                """;

            File.WriteAllText(statePath, mixedJson, Encoding.UTF8);

            var store = new JsonAppStateStore(statePath);
            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Single(loaded.Works);
            Assert.Equal("ticket-new", loaded.Works[0].Id);
            Assert.Equal("ticket-new", loaded.Ui.LastSelectedWorkId);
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
    public void AppStatePersistence_MigratesV2Worktrees_DropsLegacyParticipantBotIds_AndNormalizesInvalidBotsOnLoad()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-state-v2v3-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            const string v2Json = """
                {
                  "schemaVersion": 2,
                  "savedAt": "2026-12-02T10:00:00+09:00",
                  "bots": [
                    {
                      "id": "bot-arch",
                      "name": "아키텍트봇",
                      "role": "도메인 설계",
                      "agentType": "claude",
                      "description": "기존 봇",
                      "status": "idle",
                      "currentActivity": "대기",
                      "harnessPath": "",
                      "rolePreset": "orchestrator",
                      "lastWorkingDirectory": ""
                    }
                  ],
                  "projectGroups": [
                    {
                      "id": "grp-company",
                      "name": "회사 프로젝트",
                      "isDefault": true
                    }
                  ],
                  "projects": [
                    {
                      "id": "proj-checkout",
                      "name": "CheckoutPlatform",
                      "rootPath": "C:\\workspaces\\CheckoutPlatform",
                      "defaultBranch": "main",
                      "description": "결제 저장소",
                      "isRealPath": false,
                      "groupId": "grp-company"
                    }
                  ],
                  "worktrees": [
                    {
                      "id": "wt-with-bot",
                      "projectId": "proj-checkout",
                      "ticketId": "ticket-1",
                      "name": "wt-with-bot",
                      "branchName": "feat/with-bot",
                      "path": "C:\\workspaces\\CheckoutPlatform\\.wt\\with-bot",
                      "assignedBotId": "bot-arch",
                      "taskSummary": "할당 봇 있음",
                      "status": "inProgress",
                      "durationMinutes": 10,
                      "changedFilesCount": 0,
                      "isRealPath": false,
                      "purpose": "v2 할당 봇 마이그레이션"
                    },
                    {
                      "id": "wt-empty-bot",
                      "projectId": "proj-checkout",
                      "ticketId": "ticket-1",
                      "name": "wt-empty-bot",
                      "branchName": "feat/empty-bot",
                      "path": "C:\\workspaces\\CheckoutPlatform\\.wt\\empty-bot",
                      "assignedBotId": "",
                      "taskSummary": "할당 봇 없음",
                      "status": "planned",
                      "durationMinutes": 5,
                      "changedFilesCount": 0,
                      "isRealPath": false,
                      "purpose": "v2 빈 봇 마이그레이션"
                    },
                    {
                      "id": "wt-stale-bot",
                      "projectId": "proj-checkout",
                      "ticketId": "ticket-1",
                      "name": "wt-stale-bot",
                      "branchName": "feat/stale-bot",
                      "path": "C:\\workspaces\\CheckoutPlatform\\.wt\\stale-bot",
                      "assignedBotId": "bot-deleted-ghost",
                      "taskSummary": "삭제된 봇 잔존",
                      "status": "planned",
                      "durationMinutes": 5,
                      "changedFilesCount": 0,
                      "isRealPath": false,
                      "purpose": "존재하지 않는 봇 정규화 확인"
                    }
                  ],
                  "subtasks": [],
                  "tickets": [
                    {
                      "id": "ticket-1",
                      "title": "티켓 #1",
                      "summary": "마이그레이션 테스트",
                      "status": "inProgress",
                      "isApprovalPending": false,
                      "pendingApprovalNote": null,
                      "participantBotIds": ["bot-arch"],
                      "relatedProjectIds": ["proj-checkout"],
                      "createdAt": "2026-12-02T09:00:00+09:00"
                    }
                  ],
                  "a2AEvents": [],
                  "botProposals": [],
                  "ui": {
                    "themeMode": "dark",
                    "lastSelectedTicketId": "ticket-1",
                    "isAllScope": false,
                    "openTabs": [],
                    "activeTabKey": null
                  }
                }
                """;

            File.WriteAllText(statePath, v2Json, Encoding.UTF8);

            var store = new JsonAppStateStore(statePath);
            var loaded = store.Load();
            Assert.NotNull(loaded);
            Assert.Equal("bot-arch", loaded.Worktrees.First(w => w.Id == "wt-with-bot").AssignedBotId);

            // WorkspaceStateService normalizes away non-existent bot IDs and saves as schema v3
            var state = new WorkspaceStateService(new GitService(), seedData: null, new BotHarnessService(Path.Combine(tempRoot, "bots")), store);
            Assert.Equal("bot-arch", state.GetWorktree("wt-with-bot")!.AssignedBotId);
            Assert.Equal(string.Empty, state.GetWorktree("wt-stale-bot")!.AssignedBotId);

            state.PersistState(loaded.Ui);
            var savedJson = File.ReadAllText(statePath, Encoding.UTF8);
            using var savedDoc = System.Text.Json.JsonDocument.Parse(savedJson);
            Assert.Equal(AppPersistedState.CurrentSchemaVersion, savedDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.False(savedDoc.RootElement.GetProperty("worktrees")[0].TryGetProperty("participantBotIds", out _));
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
