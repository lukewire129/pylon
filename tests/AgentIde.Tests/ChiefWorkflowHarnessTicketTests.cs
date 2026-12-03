using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Features.Notifications;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class ChiefWorkflowHarnessTicketTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [Fact]
    public async Task ChiefBot_MigratesFromV3ToV4_ScaffoldsHarness_IsEditable_IsProtectedFromDelete_AndOpensAsDefaultEntry()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-chief-v4-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var customChiefHarness = Path.Combine(tempRoot, "custom-chief");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(customChiefHarness);

        try
        {
            // Write a legacy v3 state.json WITHOUT Chief bot and WITHOUT workflowRules
            const string v3Json = """
            {
              "schemaVersion": 3,
              "savedAt": "2026-12-01T09:00:00+09:00",
              "bots": [
                {
                  "id": "bot-backend",
                  "name": "백엔드봇",
                  "role": "API 개발",
                  "agentType": "claude",
                  "description": "기존 v3 전문 봇",
                  "status": "idle",
                  "currentActivity": "대기",
                  "harnessPath": "",
                  "rolePreset": "backend",
                  "lastWorkingDirectory": ""
                }
              ],
              "projectGroups": [
                { "id": "grp-personal", "name": "개인 프로젝트", "isDefault": true }
              ],
              "projects": [
                {
                  "id": "proj-demo",
                  "name": "DemoApp",
                  "rootPath": "C:\\nonexistent\\DemoApp",
                  "defaultBranch": "main",
                  "description": "샘플",
                  "isRealPath": false,
                  "groupId": "grp-personal"
                }
              ],
              "worktrees": [],
              "subtasks": [],
              "tickets": [
                {
                  "id": "ticket-1",
                  "title": "티켓 #1",
                  "summary": "기존 티켓",
                  "status": "inProgress",
                  "isApprovalPending": false,
                  "pendingApprovalNote": null,
                  "participantBotIds": ["bot-backend"],
                  "relatedProjectIds": ["proj-demo"],
                  "createdAt": "2026-12-01T09:00:00+09:00"
                }
              ],
              "a2AEvents": [],
              "botProposals": [],
              "ui": {
                "themeMode": "dark",
                "lastSelectedTicketId": null,
                "isAllScope": true,
                "openTabs": [],
                "activeTabKey": null
              }
            }
            """;
            await File.WriteAllTextAsync(statePath, v3Json, Encoding.UTF8);

            var store = new JsonAppStateStore(statePath);
            var harness = new BotHarnessService(botsRoot);
            var git = new FakeGitService();
            var state = new WorkspaceStateService(git, seedData: null, harness, store);

            // 1. Auto-migrated to v4 with Chief bot pinned at index 0 + existing specialist preserved losslessly
            Assert.True(state.HasLoadedPersistedState);
            var allBots = state.GetAllBots();
            Assert.Equal(2, allBots.Count);
            Assert.True(allBots[0].IsChief);
            Assert.Equal(DefaultBotIds.Chief, allBots[0].Id);
            Assert.Contains(allBots, b => b.Id == "bot-backend" && !b.IsChief);

            // Chief harness scaffolded including WORKFLOW.md
            var chief = state.GetChiefBot();
            Assert.True(Directory.Exists(chief.HarnessPath));
            Assert.True(File.Exists(Path.Combine(chief.HarnessPath, BotHarnessService.BotConfigFileName)));
            Assert.True(File.Exists(Path.Combine(chief.HarnessPath, BotHarnessService.SoulFileName)));
            Assert.True(File.Exists(Path.Combine(chief.HarnessPath, BotHarnessService.MemoryFileName)));
            Assert.True(File.Exists(Path.Combine(chief.HarnessPath, BotHarnessService.AgentsFileName)));
            Assert.True(File.Exists(Path.Combine(chief.HarnessPath, BotHarnessService.WorkflowFileName)));

            // Saved state.json upgraded to schemaVersion 4
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(statePath, Encoding.UTF8)))
            {
                Assert.Equal(4, doc.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.True(doc.RootElement.TryGetProperty("workflowRules", out _));
            }

            // 2. Chief is protected from deletion both in service and in Kestrel API (409 Conflict)
            Assert.Null(state.SubmitDeleteBotProposal(chief.Id, "삭제 시도"));

            var apiHost = new LocalApiHostService(state);
            using var cts = new CancellationTokenSource();
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            apiHost.Ready += (_, _) => readyTcs.TrySetResult();
            await apiHost.StartAsync(cts.Token);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            try
            {
                using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
                http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);
                var deleteResp = await http.DeleteAsync($"/api/bots/{chief.Id}/proposals");
                Assert.Equal(HttpStatusCode.Conflict, deleteResp.StatusCode);
            }
            finally
            {
                await apiHost.StopAsync(CancellationToken.None);
            }

            // 3. Chief settings are editable while preserving IsChief == true
            var editedChief = state.UpdateBot(
                chief.Id,
                new BotUpdateRequest(
                    Name: "수석 비서",
                    AgentType: AgentType.Codex,
                    Description: "편집된 메인 비서 설명",
                    HarnessPath: customChiefHarness));
            Assert.NotNull(editedChief);
            Assert.True(editedChief.IsChief);
            Assert.Equal("수석 비서", editedChief.Name);
            Assert.Equal(AgentType.Codex, editedChief.AgentType);
            Assert.True(File.Exists(Path.Combine(customChiefHarness, BotHarnessService.WorkflowFileName)));

            // 4. Cold start in All scope opens Chief terminal as default entry point
            var sessionFactory = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness, git);
            var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), apiInfo, botHarnessService: harness);
            var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService(), harness);
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, botHarnessService: harness);

            await shell.InitializeAsync();
            Assert.True(shell.SelectedScope!.IsAll);
            var activeTerminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal(chief.Id, activeTerminal.BotId);
            Assert.Equal(editedChief.Name, sidebar.ChiefBot?.Name);
            Assert.Single(sidebar.Bots); // Specialist bot only; Chief not duplicated

            // Owner can still directly talk to any specialist bot freely
            var specialist = state.GetBot("bot-backend")!;
            sidebar.SelectBotCommand.Execute(specialist);
            var specialistTerminal = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
            Assert.Equal("bot-backend", specialistTerminal.BotId);

            shell.Shutdown();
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
    public async Task WorkflowProcess_CrudReorderToggle_SyncsWorkflowMd_AndSupportsKestrelApiEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-wf-e2e-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        var botsRoot = Path.Combine(tempRoot, "bots");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var store = new JsonAppStateStore(statePath);
            var harness = new BotHarnessService(botsRoot);
            var git = new FakeGitService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(botsRootDirectory: harness.BaseBotsDirectory), harness, store);

            var apiHost = new LocalApiHostService(state);
            using var cts = new CancellationTokenSource();
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            apiHost.Ready += (_, _) => readyTcs.TrySetResult();
            await apiHost.StartAsync(cts.Token);
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            try
            {
                var dispatcher = new ImmediateUiDispatcher();
                var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness, git);
                var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiHost, botHarnessService: harness);
                var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService(), harness);
                var shell = new MainShellViewModel(state, apiHost, dispatcher, sidebar, workspace, inspector, botHarnessService: harness);

                await shell.ApplyScopeAsync(TicketScopeOption.All);
                shell.OpenWorkflowProcessCommand.Execute(null);
                var wfTab = Assert.IsType<WorkflowProcessTabViewModel>(shell.Workspace.ActiveTab);
                var initialCount = wfTab.TotalRuleCount;
                Assert.True(initialCount >= 3);

                // 1. Create rule via WorkflowProcessTabViewModel (validates empty condition first)
                wfTab.BeginCreateRuleCommand.Execute(null);
                Assert.True(wfTab.IsEditing);
                wfTab.DraftCondition = "   ";
                wfTab.SaveRuleCommand.Execute(null);
                Assert.False(string.IsNullOrWhiteSpace(wfTab.ValidationError));

                wfTab.DraftCondition = "DB 스키마 마이그레이션 요청";
                wfTab.DraftSteps[0].SelectedBot = state.GetBot("bot-arch");
                wfTab.DraftSteps[0].ActionNote = "마이그레이션 설계";
                wfTab.AddDraftStepCommand.Execute(null);
                wfTab.DraftSteps[1].SelectedBot = state.GetBot("bot-qa");
                wfTab.DraftSteps[1].ActionNote = "무손실 롤백 검증";
                wfTab.DraftGuidance = "운영 데이터 백업 절차를 반드시 명시합니다.";
                wfTab.SaveRuleCommand.Execute(null);

                Assert.False(wfTab.IsEditing);
                Assert.Equal(initialCount + 1, wfTab.TotalRuleCount);

                var createdItem = wfTab.Rules.First(r => r.Condition == "DB 스키마 마이그레이션 요청");
                Assert.Contains("아키텍트봇", createdItem.RouteSummaryText);
                Assert.Contains("검증봇", createdItem.RouteSummaryText);

                // WORKFLOW.md in Chief's harness synced immediately
                var chief = state.GetChiefBot();
                var workflowMdPath = Path.Combine(chief.HarnessPath, BotHarnessService.WorkflowFileName);
                Assert.True(File.Exists(workflowMdPath));
                var mdAfterCreate = await File.ReadAllTextAsync(workflowMdPath, Encoding.UTF8);
                Assert.Contains("DB 스키마 마이그레이션 요청", mdAfterCreate);
                Assert.Contains("마이그레이션 설계", mdAfterCreate);

                // 2. Toggle enabled & reorder up
                wfTab.ToggleRuleEnabledCommand.Execute(createdItem);
                Assert.False(state.GetWorkflowRule(createdItem.Id)!.IsEnabled);

                var orderBeforeMove = state.GetWorkflowRule(createdItem.Id)!.Order;
                wfTab.MoveRuleUpCommand.Execute(wfTab.Rules.First(r => r.Id == createdItem.Id));
                Assert.Equal(orderBeforeMove - 1, state.GetWorkflowRule(createdItem.Id)!.Order);

                // 3. Kestrel API GET/POST/PUT/DELETE /api/workflows syncs both UI and WORKFLOW.md
                using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
                http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);

                var badPost = await http.PostAsJsonAsync(
                    "/api/workflows",
                    new WorkflowRuleCreateRequest(Condition: "", Steps: []),
                    ApiJsonOptions);
                Assert.Equal(HttpStatusCode.BadRequest, badPost.StatusCode);

                var postResp = await http.PostAsJsonAsync(
                    "/api/workflows",
                    new WorkflowRuleCreateRequest(
                        Condition: "긴급 장애 핫픽스 요청",
                        Steps: [new WorkflowStepModel("bot-sec", "원인 격리"), new WorkflowStepModel("bot-ci", "즉시 빌드")],
                        Guidance: "핫픽스 브랜치에서 최소 패치 후 즉시 회귀 점검"),
                    ApiJsonOptions);
                Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
                var apiRule = await postResp.Content.ReadFromJsonAsync<WorkflowRuleModel>(ApiJsonOptions);
                Assert.NotNull(apiRule);
                Assert.Contains(wfTab.Rules, r => r.Id == apiRule.Id && r.Condition == "긴급 장애 핫픽스 요청");

                var putResp = await http.PutAsJsonAsync(
                    $"/api/workflows/{apiRule.Id}",
                    new WorkflowRuleUpdateRequest(Condition: "긴급 장애 핫픽스 (v2)", IsEnabled: false),
                    ApiJsonOptions);
                Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
                var mdAfterPut = await File.ReadAllTextAsync(workflowMdPath, Encoding.UTF8);
                Assert.Contains("긴급 장애 핫픽스 (v2)", mdAfterPut);
                Assert.Contains("[비활성] 긴급 장애 핫픽스 (v2)", mdAfterPut);

                var getList = await http.GetFromJsonAsync<List<WorkflowRuleModel>>("/api/workflows", ApiJsonOptions);
                Assert.NotNull(getList);
                Assert.Contains(getList, r => r.Id == apiRule.Id && !r.IsEnabled);

                var delResp = await http.DeleteAsync($"/api/workflows/{apiRule.Id}");
                Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
                Assert.DoesNotContain(wfTab.Rules, r => r.Id == apiRule.Id);

                var mdAfterDelete = await File.ReadAllTextAsync(workflowMdPath, Encoding.UTF8);
                Assert.DoesNotContain("긴급 장애 핫픽스 (v2)", mdAfterDelete);

                // 4. Cold reload persists workflow rules cleanly
                shell.Shutdown();
                var reloadedState = new WorkspaceStateService(git, seedData: null, harness, new JsonAppStateStore(statePath));
                Assert.Contains(reloadedState.GetWorkflowRules(), r => r.Condition == "DB 스키마 마이그레이션 요청" && !r.IsEnabled);
            }
            finally
            {
                await apiHost.StopAsync(CancellationToken.None);
            }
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
    public async Task HarnessTree_ExploresRecursively_FiltersSystemFiles_CreatesEntries_BlocksPathTraversal_AndSavesInCodeAndMarkdownEditors()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-htree-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var missingHarnessDir = Path.Combine(tempRoot, "missing-harness");
        var emptyHarnessDir = Path.Combine(tempRoot, "empty-harness");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(emptyHarnessDir);

        try
        {
            var harness = new BotHarnessService(botsRoot);
            var git = new FakeGitService();
            var fs = new FileSystemService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(tempRoot), harness);
            var bot = state.AddBot(
                "트리봇",
                "하네스 트리 검증",
                AgentType.Claude,
                "재귀 폴더 트리 테스트",
                activeTicketId: null,
                harnessPath: null,
                rolePreset: BotRolePreset.Custom,
                scaffoldHarness: true);

            // Add nested structure + session.json
            var mapsDir = Path.Combine(bot.HarnessPath, "memory", "maps");
            Directory.CreateDirectory(mapsDir);
            await File.WriteAllTextAsync(Path.Combine(mapsDir, "ProjectMap.md"), "# Project Map\n\n내용");
            await File.WriteAllTextAsync(Path.Combine(bot.HarnessPath, "session.json"), "{\"botId\":\"test\"}");

            // 1. Recursive load + system file filter
            var fullTree = await harness.LoadHarnessTreeAsync(bot.HarnessPath, includeSystemFiles: true);
            Assert.Equal(HarnessTreeLoadState.Loaded, fullTree.State);
            Assert.Contains(fullTree.Nodes, n => n.Name == "bot.json" && n.IsSystemFile);
            Assert.Contains(fullTree.Nodes, n => n.Name == "session.json" && n.IsSystemFile);
            var memoryNode = fullTree.Nodes.First(n => n.IsDirectory && n.Name == "memory");
            var mapsNode = memoryNode.Children.First(n => n.IsDirectory && n.Name == "maps");
            Assert.Contains(mapsNode.Children, f => f.Name == "ProjectMap.md" && f.RelativePath == "memory/maps/ProjectMap.md");

            var filteredTree = await harness.LoadHarnessTreeAsync(bot.HarnessPath, includeSystemFiles: false);
            Assert.DoesNotContain(filteredTree.Nodes, n => n.IsSystemFile);
            Assert.Contains(filteredTree.Nodes, n => n.Name == "SOUL.md");

            // 2. 4-State checks: NotConfigured, FolderNotFound, Empty
            Assert.Equal(HarnessTreeLoadState.NotConfigured, (await harness.LoadHarnessTreeAsync("")).State);
            Assert.Equal(HarnessTreeLoadState.FolderNotFound, (await harness.LoadHarnessTreeAsync(missingHarnessDir)).State);
            Assert.Equal(HarnessTreeLoadState.Empty, (await harness.LoadHarnessTreeAsync(emptyHarnessDir)).State);

            // 3. Path traversal defense
            Assert.False(harness.CreateHarnessFile(bot.HarnessPath, null, "../outside.md").Succeeded);
            Assert.False(harness.CreateHarnessFile(bot.HarnessPath, "skills", "../../outside.txt").Succeeded);
            Assert.False(harness.CreateHarnessFile(bot.HarnessPath, null, Path.Combine(tempRoot, "abs.txt")).Succeeded);
            Assert.False(harness.CreateHarnessDirectory(bot.HarnessPath, null, "../escape-dir").Succeeded);
            Assert.False(File.Exists(Path.Combine(botsRoot, "outside.md")));
            Assert.False(File.Exists(Path.Combine(tempRoot, "abs.txt")));

            // 4. Safe file & directory creation + RightInspector integration + Editable CodeViewer & Markdown save
            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness, git);
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiInfo, fs, botHarnessService: harness);
            var inspector = new RightInspectorViewModel(state, git, fs, new DiffService(), harness);
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, botHarnessService: harness, fileSystem: fs);

            await shell.ApplyScopeAsync(TicketScopeOption.All);
            await inspector.LoadBotAsync(bot);
            Assert.True(inspector.ShowHarnessTreeLoaded);

            // Select 'skills' folder then create subfolder & config file inside it
            var skillsNode = inspector.HarnessTree.First(n => n.IsDirectory && n.Name == "skills");
            await inspector.HandleHarnessTreeNodeSelectedAsync(skillsNode);
            Assert.Equal("skills", inspector.SelectedHarnessDirectoryRelativePath);

            inspector.BeginCreateHarnessDirectoryCommand.Execute(null);
            inspector.NewHarnessEntryName = "review";
            await inspector.ConfirmCreateHarnessEntryAsync();
            Assert.True(Directory.Exists(Path.Combine(bot.HarnessPath, "skills", "review")));
            Assert.Equal("skills/review", inspector.SelectedHarnessDirectoryRelativePath);

            // Create JSON text file inside skills/review -> auto-opens editable CodeViewerTabViewModel and saves!
            inspector.BeginCreateHarnessFileCommand.Execute(null);
            inspector.NewHarnessEntryName = "config.json";
            await inspector.ConfirmCreateHarnessEntryAsync();

            var codeTab = Assert.IsType<CodeViewerTabViewModel>(workspace.ActiveTab);
            Assert.False(codeTab.IsReadOnly);
            codeTab.Content = "{\"strict\":true}";
            Assert.True(codeTab.IsDirty);
            Assert.True(codeTab.CanSave);
            await codeTab.SaveAsync();
            Assert.False(codeTab.IsDirty);
            Assert.Equal("{\"strict\":true}", await File.ReadAllTextAsync(Path.Combine(bot.HarnessPath, "skills", "review", "config.json")));

            // Create Markdown file -> auto-opens MarkdownViewerTabViewModel (3 modes) and saves!
            inspector.BeginCreateHarnessFileCommand.Execute(null);
            inspector.NewHarnessEntryName = "SKILL.md";
            await inspector.ConfirmCreateHarnessEntryAsync();

            var mdTab = Assert.IsType<MarkdownViewerTabViewModel>(workspace.ActiveTab);
            mdTab.MarkdownContent = "# Review Skill\n\n규칙 본문";
            await mdTab.SaveAsync();
            Assert.Contains("규칙 본문", await File.ReadAllTextAsync(Path.Combine(bot.HarnessPath, "skills", "review", "SKILL.md")));

            // Missing folder bot -> ScaffoldActiveBotHarnessCommand recovers cleanly
            var missingBot = state.AddBot(
                "미초기화봇",
                "테스트",
                AgentType.ScriptOnly,
                "폴더 없음 테스트",
                activeTicketId: null,
                harnessPath: missingHarnessDir,
                rolePreset: BotRolePreset.Custom,
                scaffoldHarness: false);
            await inspector.LoadBotAsync(missingBot);
            Assert.True(inspector.ShowHarnessTreeMissingFolder);

            await inspector.ScaffoldActiveBotHarnessAsync();
            Assert.True(inspector.ShowHarnessTreeLoaded);
            Assert.True(File.Exists(Path.Combine(missingHarnessDir, BotHarnessService.SoulFileName)));

            shell.Shutdown();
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
    public async Task TicketScopeSwitch_ProjectsOpenProjectsAcrossSidebarShellInspectorAndGraph_AndSupportsInlineAttach()
    {
        var git = new FakeGitService();
        var seed = SampleWorkspaceSeed.Create("C:\\nonexistent");
        var emptyTicket = new TicketModel(
            "ticket-empty",
            "티켓 #4 · 신규 프로젝트 연결 전",
            "아직 프로젝트가 열리지 않은 티켓",
            WorkStatus.Planned,
            IsApprovalPending: false,
            PendingApprovalNote: null,
            ParticipantBotIds: [],
            RelatedProjectIds: [],
            CreatedAt: DateTimeOffset.Now);
        seed.Tickets.Add(emptyTicket);

        var state = new WorkspaceStateService(git, seed);
        var dispatcher = new ImmediateUiDispatcher();
        var apiInfo = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: git);
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiInfo);
        var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector);

        // Start in All scope and intentionally collapse all project groups
        await shell.ApplyScopeAsync(TicketScopeOption.All);
        Assert.False(shell.IsTicketScopeActive);
        Assert.Empty(shell.ActiveTicketOpenProjects);
        foreach (var group in sidebar.GroupedProjects)
        {
            group.IsExpanded = false;
        }

        // Switch All -> Ticket #1: open projects must project clearly and auto-expand groups
        var ticket1Scope = shell.ScopeOptions.First(s => s.TicketId == SampleWorkspaceSeed.Ticket1Id);
        await shell.ApplyScopeAsync(ticket1Scope);

        Assert.True(shell.IsTicketScopeActive);
        Assert.Equal(2, shell.ActiveTicketOpenProjects.Count);
        Assert.Contains(shell.ActiveTicketOpenProjects, p => p.ProjectId == "proj-checkout" && p.OpenWorktreeCount == 3);
        Assert.Contains(shell.ActiveTicketOpenProjects, p => p.ProjectId == "proj-agentide" && p.OpenWorktreeCount == 1);

        Assert.Equal(2, sidebar.OpenTicketProjectCount);
        Assert.Equal(4, sidebar.OpenTicketWorktreeCount);
        Assert.All(sidebar.GroupedProjects, g => Assert.True(g.IsExpanded));

        Assert.True(inspector.HasActiveTicketOpenProjects);
        Assert.Equal(2, inspector.ActiveTicketOpenProjects.Count);

        // TicketGraph snapshot also carries OpenProjects
        var graphTab = Assert.IsType<TicketGraphTabViewModel>(workspace.ActiveTab);
        Assert.NotNull(graphTab.Snapshot.OpenProjects);
        Assert.Equal(2, graphTab.Snapshot.OpenProjects.Count);

        // Clicking an open project chip focuses that project's worktree
        var ideSummary = shell.ActiveTicketOpenProjects.First(p => p.ProjectId == "proj-agentide");
        shell.SelectTicketOpenProjectCommand.Execute(ideSummary);
        await Task.Delay(40);
        Assert.Equal("wt-ide-main", sidebar.SelectedWorktreeId);
        Assert.Equal("agentide-main", inspector.ActiveTargetName);

        // Switch to empty ticket -> shows empty-projects guidance & unattached project picker
        var emptyScope = shell.ScopeOptions.First(s => s.TicketId == emptyTicket.Id);
        await shell.ApplyScopeAsync(emptyScope);

        Assert.True(shell.IsTicketScopeActive);
        Assert.True(shell.HasNoActiveTicketOpenProjects);
        Assert.True(sidebar.HasNoOpenTicketProjects);
        Assert.True(sidebar.HasUnattachedProjectsForTicket);

        // Attach a project inline -> immediately reflects across Sidebar, Shell, Inspector, and Graph!
        sidebar.SelectedProjectToAttachToTicket = sidebar.UnattachedProjectsForTicket.First(p => p.Id == "proj-auth");
        sidebar.AttachSelectedProjectToTicketCommand.Execute(null);

        Assert.False(sidebar.HasNoOpenTicketProjects);
        Assert.Single(shell.ActiveTicketOpenProjects);
        Assert.Equal("proj-auth", shell.ActiveTicketOpenProjects[0].ProjectId);
        Assert.Single(inspector.ActiveTicketOpenProjects);
        var updatedGraph = Assert.IsType<TicketGraphTabViewModel>(workspace.ActiveTab);
        Assert.Single(updatedGraph.Snapshot.OpenProjects!);
        Assert.Equal("AuthGateway", updatedGraph.Snapshot.OpenProjects![0].ProjectName);

        shell.Shutdown();
    }

    [Fact]
    public async Task LargeAndBinaryFiles_OpenAsForcedReadOnly_AndBlockSaveFromOverwritingOriginalContent()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-readonly-guard-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var harness = new BotHarnessService(botsRoot);
            var git = new FakeGitService();
            var fs = new FileSystemService();
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(tempRoot, botsRoot), harness);
            var chief = state.GetChiefBot();

            var largeTxtPath = Path.Combine(chief.HarnessPath, "large-log.txt");
            var largeOriginal = new string('A', 600 * 1024);
            await File.WriteAllTextAsync(largeTxtPath, largeOriginal, Encoding.UTF8);
            var largeOriginalByteLength = new FileInfo(largeTxtPath).Length;

            var largeMdPath = Path.Combine(chief.HarnessPath, "large-doc.md");
            var largeMdOriginal = "# Heading\n" + new string('B', 600 * 1024);
            await File.WriteAllTextAsync(largeMdPath, largeMdOriginal, Encoding.UTF8);

            var binaryPath = Path.Combine(chief.HarnessPath, "snapshot.bin");
            var binaryOriginal = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02, 0x03 };
            await File.WriteAllBytesAsync(binaryPath, binaryOriginal);

            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness, git);
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiInfo, fs, botHarnessService: harness);
            var inspector = new RightInspectorViewModel(state, git, fs, new DiffService(), harness);
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, botHarnessService: harness, fileSystem: fs);

            await shell.ApplyScopeAsync(TicketScopeOption.All);
            await inspector.LoadBotAsync(chief);

            // 1. >512KB text file opens read-only and blocks SaveAsync from overwriting original
            var largeTxtNode = inspector.HarnessTree.First(n => n.Name == "large-log.txt");
            await inspector.OpenHarnessFileNodeAsync(largeTxtNode);
            var largeCodeTab = Assert.IsType<CodeViewerTabViewModel>(workspace.ActiveTab);
            Assert.True(largeCodeTab.IsReadOnly);
            Assert.True(largeCodeTab.HasReadOnlyReason);
            Assert.False(largeCodeTab.CanSave);
            largeCodeTab.Content = "corrupted overwrite attempt";
            Assert.False(largeCodeTab.IsDirty);
            await largeCodeTab.SaveAsync();
            Assert.Equal(largeOriginalByteLength, new FileInfo(largeTxtPath).Length);
            Assert.Equal(largeOriginal, await File.ReadAllTextAsync(largeTxtPath, Encoding.UTF8));

            // 2. Binary file opens read-only and blocks SaveAsync from overwriting original bytes
            var binNode = inspector.HarnessTree.First(n => n.Name == "snapshot.bin");
            await inspector.OpenHarnessFileNodeAsync(binNode);
            var binTab = Assert.IsType<CodeViewerTabViewModel>(workspace.ActiveTab);
            Assert.True(binTab.IsReadOnly);
            Assert.True(binTab.HasReadOnlyReason);
            binTab.Content = "overwrite binary";
            await binTab.SaveAsync();
            Assert.Equal(binaryOriginal, await File.ReadAllBytesAsync(binaryPath));

            // 3. >512KB Markdown file also opens read-only with reason banner and blocks SaveAsync
            var largeMdNode = inspector.HarnessTree.First(n => n.Name == "large-doc.md");
            await inspector.OpenHarnessFileNodeAsync(largeMdNode);
            var largeMdTab = Assert.IsType<MarkdownViewerTabViewModel>(workspace.ActiveTab);
            Assert.True(largeMdTab.IsReadOnly);
            Assert.True(largeMdTab.HasReadOnlyReason);
            Assert.False(string.IsNullOrWhiteSpace(largeMdTab.ReadOnlyReason));
            Assert.False(largeMdTab.CanSave);
            largeMdTab.MarkdownContent = "overwrite md";
            Assert.False(largeMdTab.IsDirty);
            await largeMdTab.SaveAsync();
            Assert.Equal(largeMdOriginal, await File.ReadAllTextAsync(largeMdPath, Encoding.UTF8));

            shell.Shutdown();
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
    public async Task SidebarEmptyHintAndSubtitles_RolePresetFiltering_AndBotDeleteWorkflowSync_BehaveCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-ux-reg-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var harness = new BotHarnessService(botsRoot);
            var store = new JsonAppStateStore(statePath);
            var git = new FakeGitService();
            var seed = SampleWorkspaceSeed.Create(tempRoot, botsRoot);
            seed.Tickets.Add(new TicketModel(
                "ticket-empty-check",
                "티켓 #5 · 빈 티켓",
                "프로젝트 미연결 티켓",
                WorkStatus.Planned,
                false,
                null,
                [],
                [],
                DateTimeOffset.Now));
            var state = new WorkspaceStateService(git, seed, harness, store);

            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harness, git);
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiInfo, botHarnessService: harness);
            var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService(), harness);
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, botHarnessService: harness);

            // 1. All scope subtitle must NOT repeat "전문 봇"
            await shell.ApplyScopeAsync(TicketScopeOption.All);
            Assert.Equal("전체", sidebar.BotsSectionSubtitle);
            Assert.False(sidebar.ShowAllScopeEmptyProjectsHint);

            // 2. Empty ticket scope must NOT show All-scope empty projects hint (prevents overlap)
            var emptyScope = shell.ScopeOptions.First(s => s.TicketId == "ticket-empty-check");
            await shell.ApplyScopeAsync(emptyScope);
            Assert.True(sidebar.HasNoOpenTicketProjects);
            Assert.False(sidebar.ShowAllScopeEmptyProjectsHint);

            // 3. Role presets hide BotRolePreset.Chief for specialist bots and include it for Chief
            var specialist = state.GetBot("bot-arch")!;
            await inspector.LoadBotAsync(specialist);
            Assert.DoesNotContain(BotRolePreset.Chief, inspector.AvailableBotRolePresets);

            var chief = state.GetChiefBot();
            await inspector.LoadBotAsync(chief);
            Assert.Contains(BotRolePreset.Chief, inspector.AvailableBotRolePresets);

            // 4. Approving a specialist bot deletion immediately re-syncs WORKFLOW.md
            var removableBot = state.AddBot(
                "임시전문봇",
                "임시 테스트",
                AgentType.Codex,
                "삭제 후 WORKFLOW.md 동기화 테스트",
                activeTicketId: null,
                harnessPath: null,
                rolePreset: BotRolePreset.Custom,
                scaffoldHarness: true);
            state.AddWorkflowRule(new WorkflowRuleCreateRequest(
                "임시 전문 봇 위임 규칙",
                [new WorkflowStepModel(removableBot.Id, "임시 실행")]));

            var workflowMdPath = Path.Combine(chief.HarnessPath, BotHarnessService.WorkflowFileName);
            Assert.Contains("임시전문봇", await File.ReadAllTextAsync(workflowMdPath, Encoding.UTF8));

            var deleteProposal = state.SubmitDeleteBotProposal(removableBot.Id, "정리 테스트");
            Assert.NotNull(deleteProposal);
            var decision = state.ApproveBotProposal(deleteProposal.Id, preserveHarnessOnDiskOverride: true);
            Assert.True(decision.Succeeded);

            var syncedMd = await File.ReadAllTextAsync(workflowMdPath, Encoding.UTF8);
            Assert.DoesNotContain("임시전문봇", syncedMd);

            shell.Shutdown();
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
    public void FirstRun_WithNullSeedAndEmptyStore_InitializesCleanWorkspaceWithChiefAndDefaultGroupsOnly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-clean-init-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        var botsRoot = Path.Combine(tempRoot, "bots");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var store = new JsonAppStateStore(statePath);
            Assert.Null(store.Load());

            var harness = new BotHarnessService(botsRoot);
            var state = new WorkspaceStateService(new FakeGitService(), seedData: null, harness, store);

            Assert.False(state.HasLoadedPersistedState);

            var bots = state.GetAllBots();
            var chief = Assert.Single(bots);
            Assert.True(chief.IsChief);
            Assert.Equal(DefaultBotIds.Chief, chief.Id);

            var groups = state.GetProjectGroups();
            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, g => g.Id == DefaultProjectGroupIds.Company);
            Assert.Contains(groups, g => g.Id == DefaultProjectGroupIds.Personal);

            Assert.Empty(state.GetAllProjects());
            Assert.Empty(state.GetTickets());
            Assert.Empty(state.GetAllWorktrees());
            Assert.Empty(state.GetWorkflowRules());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
