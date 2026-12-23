using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class MainShellScopeAndTabTests
{
    private static (
        MainShellViewModel Shell,
        WorkspaceStateService State,
        FakePowerShellSessionFactory SessionFactory) CreateShell()
    {
        var gitService = new GitService();
        var fileSystem = new FileSystemService();
        var diffService = new DiffService();
        var markdownService = new MarkdownRenderService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var sessionFactory = new FakePowerShellSessionFactory();
        var folderPicker = new FakeFolderPickerService();
        var apiInfo = new FakeLocalApiInfo();
        var dispatcher = new ImmediateUiDispatcher();

        var sidebar = new LeftSidebarViewModel(state, folderPicker);
        var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, markdownService, apiInfo);
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector);

        return (shell, state, sessionFactory);
    }

    [Fact]
    public async Task AllScope_HidesWorktrees_ShowsAllBotsAndProjects_AndDefaultsToWorkStatus()
    {
        var (shell, state, _) = CreateShell();

        await shell.ApplyScopeAsync(WorkScopeOption.All);

        Assert.True(shell.Sidebar.IsAllScope);
        Assert.NotNull(shell.Sidebar.ChiefBot);
        Assert.True(shell.Sidebar.ChiefBot.IsChief);
        Assert.Equal(state.GetSpecialistBots().Count, shell.Sidebar.Bots.Count);
        Assert.Equal(state.GetAllBots().Count, shell.Sidebar.Bots.Count + 1);
        Assert.Equal(state.GetAllProjects().Count, shell.Sidebar.ProjectGroups.Count);
        Assert.All(shell.Sidebar.ProjectGroups, group =>
        {
            Assert.Equal(group.Worktrees.Count > 0, group.ShowWorktrees);
        });

        Assert.True(shell.Inspector.IsAllScope);
        Assert.True(shell.Inspector.ShowAllScopeWorkStatus);
        Assert.Equal(state.GetWorks().Count, shell.Inspector.Works.Count);

        // Clicking a worktree in All scope jumps straight to its work scope and opens its terminal
        var sampleWt = shell.Sidebar.ProjectGroups.SelectMany(g => g.Worktrees).First(w => !string.IsNullOrWhiteSpace(w.WorkId));
        shell.Sidebar.SelectWorktreeCommand.Execute(sampleWt);
        await WaitForActiveTerminalAsync(shell);
        Assert.Equal(sampleWt.WorkId, shell.SelectedScope?.WorkId);
        Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
    }

    [Fact]
    public async Task WorkScope_FiltersParticipants_ShowsMultipleWorktreesUnderSameProject_AndOpensWorkGraph()
    {
        var (shell, _, _) = CreateShell();

        await shell.InitializeAsync(SampleWorkspaceSeed.Work1Id);

        Assert.False(shell.Sidebar.IsAllScope);
        Assert.Equal(3, shell.Sidebar.Bots.Count);

        var checkoutGroup = shell.Sidebar.ProjectGroups.First(g => g.Project.Id == "proj-checkout");
        Assert.True(checkoutGroup.ShowWorktrees);
        Assert.True(checkoutGroup.Worktrees.Count >= 2);

        var activeTerm = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(activeTerm.IsAgentTerminal); // no conversation to resume yet: a plain terminal

        shell.OpenActiveWorkGraph();
        var activeGraph = Assert.IsType<WorkGraphTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal(SampleWorkspaceSeed.Work1Id, activeGraph.WorkId);

        Assert.False(shell.Inspector.IsAllScope);
        Assert.True(shell.Inspector.ShowFilesAndGit);
        Assert.NotEmpty(shell.Inspector.ChangedFiles);
        Assert.NotEmpty(shell.Inspector.FileTree);
    }

    [Fact]
    public async Task ClickingWorkInAllScopeInspector_SwitchesGlobalWorkScope()
    {
        var (shell, state, _) = CreateShell();
        await shell.ApplyScopeAsync(WorkScopeOption.All);

        var work2 = state.GetWork(SampleWorkspaceSeed.Work2Id)!;
        shell.Inspector.SwitchToWorkCommand.Execute(work2);
        await WaitForActiveTerminalAsync(shell);

        Assert.Equal(SampleWorkspaceSeed.Work2Id, shell.SelectedScope?.WorkId);
        var activeTerm = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.NotNull(activeTerm);
    }

    [Fact]
    public async Task DeleteProject_ClosesTerminalsOfThatWorkspaceAndItsWorktrees()
    {
        var (shell, state, sessionFactory) = CreateShell();
        await shell.InitializeAsync(SampleWorkspaceSeed.Work1Id);

        var wt = state.GetWorktree("wt-payment-core")!;
        shell.Sidebar.SelectWorktreeCommand.Execute(wt);
        await WaitForActiveTerminalAsync(shell);
        var wtTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        var wtSession = sessionFactory.CreatedSessions.Last();

        var otherBot = state.GetBot("bot-arch")!;
        shell.Sidebar.SelectBotCommand.Execute(otherBot);
        var botTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);

        shell.Sidebar.DeleteProjectCommand.Execute(state.GetProject(wt.ProjectId));

        Assert.DoesNotContain(wtTab, shell.Workspace.Tabs);
        Assert.True(wtSession.IsDisposed);
        Assert.Equal(
            string.Equals(botTab.ProjectId, wt.ProjectId, StringComparison.OrdinalIgnoreCase) || botTab.WorktreeId == wt.Id,
            !shell.Workspace.Tabs.Contains(botTab));
    }

    [Fact]
    public async Task WorkspaceTabs_CreateReuseFocusAndClose_AcrossAllFiveTabKinds()
    {
        var (shell, state, sessionFactory) = CreateShell();
        await shell.InitializeAsync(SampleWorkspaceSeed.Work1Id);

        // 1. WorkGraph tab already open
        Assert.Single(shell.Workspace.Tabs);

        // 2. Agent Terminal tab (bot click) + reuse on second click + env context injection
        var bot = state.GetBot("bot-arch")!;
        shell.Sidebar.SelectBotCommand.Execute(bot);
        var agentTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.True(agentTab.IsAgentTerminal);
        Assert.Equal("claude", agentTab.AgentBadge);

        var agentSession = sessionFactory.CreatedSessions.Last();
        Assert.Equal("http://127.0.0.1:54321", agentSession.Options.EnvironmentVariables["PYLON_API_URL"]);
        Assert.Equal("bot-arch", agentSession.Options.EnvironmentVariables["PYLON_BOT_ID"]);
        Assert.Contains("CheckoutPlatform=", agentSession.Options.EnvironmentVariables["PYLON_PROJECTS"]);

        shell.Sidebar.SelectBotCommand.Execute(bot);
        Assert.Equal(2, shell.Workspace.Tabs.Count);

        // 3. Worktree click focuses its terminal (plain: nothing to resume); explicit PowerShell button opens another
        var wt = state.GetWorktree("wt-payment-core")!;
        shell.Sidebar.SelectWorktreeCommand.Execute(wt);
        await WaitForActiveTerminalAsync(shell);
        var resumedTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(resumedTab.IsAgentTerminal);
        Assert.Equal(2, shell.Workspace.Tabs.Count);

        shell.Inspector.OpenActiveTargetPowerShellCommand.Execute(null);
        var psTab = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.False(psTab.IsAgentTerminal);
        Assert.Equal(3, shell.Workspace.Tabs.Count);

        // 4. Markdown file click -> automatically tiles DocumentWorkspace beside the open terminal
        var mdNode = FindFirstFile(shell.Inspector.FileTree, ".md");
        Assert.NotNull(mdNode);
        await shell.Inspector.OpenFileNodeAsync(mdNode);
        Assert.True(shell.Workspace.HasSplitTab);
        var docWorkspace = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.SplitTab);
        var mdTab = Assert.IsType<MarkdownViewerTabViewModel>(docWorkspace.Document);
        Assert.Contains("<h1", mdTab.RenderedHtml);
        Assert.Equal(4, shell.Workspace.Tabs.Count);

        // 5. Code file click -> reuses the same DocumentWorkspace tile without spamming tabs
        var csNode = FindFirstFile(shell.Inspector.FileTree, ".cs");
        Assert.NotNull(csNode);
        await shell.Inspector.OpenFileNodeAsync(csNode);
        var reusedDocWorkspace = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.SplitTab);
        Assert.Same(docWorkspace, reusedDocWorkspace);
        var codeTab = Assert.IsType<CodeViewerTabViewModel>(reusedDocWorkspace.Document);
        Assert.Contains("CheckoutPlatform.Payments", codeTab.Content);
        Assert.Equal(4, shell.Workspace.Tabs.Count);
        Assert.True(shell.Workspace.HasSplitTab);

        // 6. Git Diff card (changed file click -> wrapped in DocumentWorkspaceTabViewModel card) + Unified/Side-by-Side toggle
        var firstChange = shell.Inspector.ChangedFiles.First();
        await shell.Inspector.OpenChangedFileAsync(firstChange);
        var diffCard = Assert.IsType<DocumentWorkspaceTabViewModel>(shell.Workspace.ActiveTab);
        var diffTab = Assert.IsType<GitDiffTabViewModel>(diffCard.Document);
        Assert.True(diffTab.IsUnified);
        diffTab.SetSideBySideModeCommand.Execute(null);
        Assert.True(diffTab.IsSideBySide);
        Assert.Equal(5, shell.Workspace.Tabs.Count);

        // Closing terminal tab disposes underlying session
        shell.Workspace.CloseTab(agentTab);
        Assert.True(agentSession.IsDisposed);
        Assert.Equal(4, shell.Workspace.Tabs.Count);
    }

    [Fact]
    public async Task AllScope_ClickingBot_OpensTerminal_ShowsBotSettingsInspector_AndTogglesBackToWorkStatus()
    {
        var (shell, state, _) = CreateShell();
        await shell.ApplyScopeAsync(WorkScopeOption.All);

        Assert.True(shell.Inspector.ShowAllScopeWorkStatus);
        Assert.False(shell.Inspector.ShowBotInspector);
        Assert.Equal("파일 · Git", shell.Inspector.AllScopeDetailTabLabel);

        var bot = state.GetBot("bot-arch")!;
        shell.Sidebar.SelectBotCommand.Execute(bot);

        Assert.Equal(bot.Id, shell.Sidebar.SelectedBotId);
        Assert.Null(shell.Sidebar.SelectedWorktreeId);

        var activeTerm = Assert.IsType<TerminalTabViewModel>(shell.Workspace.ActiveTab);
        Assert.Equal($"agent-term:{bot.Id}", activeTerm.TabKey);

        Assert.True(shell.Inspector.IsBotTarget);
        Assert.True(shell.Inspector.ShowBotInspector);
        Assert.False(shell.Inspector.ShowAllScopeWorkStatus);
        Assert.False(shell.Inspector.ShowFilesAndGit);
        Assert.Equal("봇 설정", shell.Inspector.AllScopeDetailTabLabel);
        Assert.Equal(bot.Id, shell.Inspector.ActiveBot?.Id);
        Assert.Equal("claude", shell.Inspector.ActiveBotLaunchCommand);
        Assert.True(shell.Inspector.HasActiveBotWorks);
        Assert.True(shell.Inspector.HasActiveBotWorktrees);

        // Switch back to Work Status tab, then back to Bot Settings tab
        shell.Inspector.SelectWorkStatusTabCommand.Execute(null);
        Assert.True(shell.Inspector.ShowAllScopeWorkStatus);
        Assert.False(shell.Inspector.ShowBotInspector);

        shell.Inspector.SelectFilesAndGitTabCommand.Execute(null);
        Assert.True(shell.Inspector.ShowBotInspector);
        Assert.False(shell.Inspector.ShowFilesAndGit);
        Assert.Equal(bot.Id, shell.Inspector.ActiveBot?.Id);
    }

    [Fact]
    public async Task BotInspector_LoadsHarnessAndSession_EditsSettingsInline_AndOpensHarnessFolder()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-bot-insp-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var customHarnessDir = Path.Combine(tempRoot, "custom-harness");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(customHarnessDir);

        try
        {
            var gitService = new FakeGitService();
            var harnessService = new BotHarnessService(botsRoot);
            var sessionStore = new BotSessionStore(harnessService);
            var folderPicker = new FakeFolderPickerService { NextResult = customHarnessDir };
            var shellLauncher = new FakeShellLauncherService();
            var fileSystem = new FileSystemService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(tempRoot), harnessService);
            var sessionFactory = new FakePowerShellSessionFactory();
            var apiInfo = new FakeLocalApiInfo();
            var dispatcher = new ImmediateUiDispatcher();

            var createdBot = state.AddBot(
                "리뷰봇",
                "코드 리뷰",
                AgentType.Codex,
                "PR 회귀 검토 전담",
                SampleWorkspaceSeed.Work1Id,
                harnessPath: null,
                rolePreset: BotRolePreset.QA,
                scaffoldHarness: true);

            sessionStore.Save(
                createdBot,
                new BotSessionState(
                    createdBot.Id,
                    tempRoot,
                    "transcript-log",
                    "sess-review-42",
                    ResumeOnReopen: true,
                    DateTimeOffset.UtcNow));

            var sidebar = new LeftSidebarViewModel(state, folderPicker, harnessService, gitService);
            var workspace = new WorkspaceTabsViewModel(
                sessionFactory,
                dispatcher,
                new MarkdownRenderService(),
                apiInfo,
                fileSystem,
                botSessionStore: sessionStore,
                botHarnessService: harnessService);
            var inspector = new RightInspectorViewModel(
                state,
                gitService,
                fileSystem,
                new DiffService(),
                harnessService,
                sessionStore,
                folderPicker,
                shellLauncher);
            var shell = new MainShellViewModel(
                state,
                apiInfo,
                dispatcher,
                sidebar,
                workspace,
                inspector,
                botHarnessService: harnessService,
                fileSystem: fileSystem);

            await shell.ApplyScopeAsync(WorkScopeOption.All);
            shell.Sidebar.SelectBotCommand.Execute(createdBot);

            Assert.True(inspector.ShowBotInspector);
            Assert.True(inspector.HasBotHarnessFolder);
            Assert.True(inspector.HasBotPolicy);
            Assert.False(inspector.HasBotPolicyError);
            Assert.Equal(4, inspector.ActiveBotHarnessInfo?.Documents.Count);
            Assert.True(inspector.HasActiveBotSession);
            Assert.Equal(tempRoot, inspector.ActiveBotSession?.LastWorkingDirectory);
            Assert.Equal("codex resume sess-review-42", inspector.ActiveBotLaunchCommand);

            // Open harness folder delegates to IShellLauncherService
            inspector.OpenBotHarnessFolderCommand.Execute(null);
            Assert.Single(shellLauncher.OpenedPaths);
            Assert.Equal(createdBot.HarnessPath, shellLauncher.OpenedPaths[0]);

            // Open harness document opens Markdown tab in Workspace
            var openedMdTcs = new TaskCompletionSource<MarkdownViewerTabViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            workspace.TabsChanged += (_, _) =>
            {
                if (workspace.ActiveTab is MarkdownViewerTabViewModel md)
                {
                    openedMdTcs.TrySetResult(md);
                }
            };

            inspector.OpenBotHarnessDocumentCommand.Execute(BotHarnessService.SoulFileName);
            var openedMd = await openedMdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsType<MarkdownViewerTabViewModel>(openedMd);

            // Focus active bot terminal switches back to the bot terminal tab
            inspector.FocusActiveBotTerminalCommand.Execute(null);
            Assert.IsType<TerminalTabViewModel>(workspace.ActiveTab);

            // Corrupt bot.json triggers policy error state cleanly on refresh
            await File.WriteAllTextAsync(Path.Combine(createdBot.HarnessPath, BotHarnessService.BotConfigFileName), "{ invalid-json");
            inspector.RefreshBotInspectorCommand.Execute(null);
            Assert.False(inspector.HasBotPolicy);
            Assert.True(inspector.HasBotPolicyError);

            // Inline edit validation & save
            inspector.BeginEditBotSettingsCommand.Execute(null);
            Assert.True(inspector.IsEditingBotSettings);

            inspector.EditBotName = "   ";
            inspector.SaveBotSettingsCommand.Execute(null);
            Assert.True(inspector.IsEditingBotSettings);
            Assert.False(string.IsNullOrWhiteSpace(inspector.BotEditValidationError));

            inspector.EditBotName = "시니어리뷰봇";
            inspector.EditBotRolePreset = BotRolePreset.Backend;
            inspector.EditBotRole = "백엔드 API 및 보안 검토";
            inspector.EditBotAgentType = AgentType.ScriptOnly;
            inspector.EditBotDescription = "업데이트된 설명";
            inspector.BrowseEditBotHarnessFolderCommand.Execute(null);
            Assert.Equal(customHarnessDir, inspector.EditBotHarnessPath);

            inspector.SaveBotSettingsCommand.Execute(null);
            Assert.False(inspector.IsEditingBotSettings);
            Assert.Null(inspector.BotEditValidationError);
            Assert.Equal("시니어리뷰봇", inspector.ActiveBot?.Name);
            Assert.Equal("스크립트 전용", inspector.ActiveBotLaunchCommand);
            Assert.Equal("시니어리뷰봇", state.GetBot(createdBot.Id)?.Name);
            Assert.Equal(customHarnessDir, state.GetBot(createdBot.Id)?.HarnessPath);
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
    public async Task WorktreeParticipantsAndContextTerminal_OpensIndependentTabs_InjectsEnv_AndProtectsGlobalSession()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-wt-ctx-{Guid.NewGuid():N}");
        var botsRoot = Path.Combine(tempRoot, "bots");
        var globalDir = Path.Combine(tempRoot, "global-dir");
        var wt1Dir = Path.Combine(tempRoot, "wt-alpha");
        var wt2Dir = Path.Combine(tempRoot, "wt-beta");
        Directory.CreateDirectory(globalDir);
        Directory.CreateDirectory(wt1Dir);
        Directory.CreateDirectory(wt2Dir);

        try
        {
            var gitService = new FakeGitService();
            var harnessService = new BotHarnessService(botsRoot);
            var sessionStore = new BotSessionStore(harnessService);
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(tempRoot), harnessService);
            var sessionFactory = new FakePowerShellSessionFactory();
            var apiInfo = new FakeLocalApiInfo();
            var dispatcher = new ImmediateUiDispatcher();

            var bot = state.AddBot(
                "워커봇",
                "구현",
                AgentType.Claude,
                "워크트리 작업 봇",
                SampleWorkspaceSeed.Work1Id,
                harnessPath: null,
                rolePreset: BotRolePreset.Backend,
                scaffoldHarness: true);

            sessionStore.Save(
                bot,
                new BotSessionState(
                    bot.Id,
                    globalDir,
                    "global-history",
                    "sess-global-1",
                    ResumeOnReopen: true,
                    DateTimeOffset.UtcNow));
            state.UpdateBotLastWorkingDirectory(bot.Id, globalDir);

            var wt1 = state.AddWorktree(new WorktreeCreateRequest(
                ProjectId: "proj-checkout",
                Name: "wt-alpha",
                BranchName: "feat/alpha",
                WorkId: SampleWorkspaceSeed.Work1Id,
                Path: wt1Dir));
            var wt2 = state.AddWorktree(new WorktreeCreateRequest(
                ProjectId: "proj-checkout",
                Name: "wt-beta",
                BranchName: "feat/beta",
                WorkId: SampleWorkspaceSeed.Work1Id,
                Path: wt2Dir));

            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harnessService, gitService);
            var workspace = new WorkspaceTabsViewModel(
                sessionFactory,
                dispatcher,
                new MarkdownRenderService(),
                apiInfo,
                botSessionStore: sessionStore,
                botHarnessService: harnessService);
            var inspector = new RightInspectorViewModel(
                state,
                gitService,
                new FileSystemService(),
                new DiffService(),
                harnessService,
                sessionStore);
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, botHarnessService: harnessService);

            await shell.InitializeAsync(SampleWorkspaceSeed.Work1Id);

            // 1. Worktree inspector loads with no extra participants; launch bot in wt1 through shell
            await inspector.LoadWorktreeAsync(wt1);
            Assert.Equal(string.Empty, inspector.ActiveWorktreeAssignedBotName);

            shell.OpenAgentTerminal(bot, wt1);
            var wt1Tab = Assert.IsType<TerminalTabViewModel>(workspace.ActiveTab);
            Assert.Equal($"agent-term:{bot.Id}@{wt1.Id}", wt1Tab.TabKey);
            Assert.Equal($"{wt1.Name} ({bot.AgentBadge})", wt1Tab.Title);
            Assert.Equal(wt1.Id, wt1Tab.WorktreeId);
            Assert.Equal(wt1Dir, wt1Tab.WorkingDirectory);

            var wt1Session = sessionFactory.CreatedSessions.Last();
            Assert.Equal(wt1.Id, wt1Session.Options.EnvironmentVariables["PYLON_WORKTREE_ID"]);
            Assert.Equal(wt1.Name, wt1Session.Options.EnvironmentVariables["PYLON_WORKTREE_NAME"]);
            Assert.Equal(wt1.Path, wt1Session.Options.EnvironmentVariables["PYLON_WORKTREE_PATH"]);
            Assert.Equal(wt1.BranchName, wt1Session.Options.EnvironmentVariables["PYLON_WORKTREE_BRANCH"]);

            // 2. Same bot in wt2 -> independent tab
            shell.OpenAgentTerminal(bot, wt2);
            var wt2Tab = Assert.IsType<TerminalTabViewModel>(workspace.ActiveTab);
            Assert.Equal($"agent-term:{bot.Id}@{wt2.Id}", wt2Tab.TabKey);
            Assert.Equal(wt2.Id, wt2Tab.WorktreeId);
            Assert.Equal(wt2Dir, wt2Tab.WorkingDirectory);

            // 3. Launch global bot tab (no worktree) -> distinct tab using globalDir
            shell.Sidebar.SelectBotCommand.Execute(bot);
            var globalTab = Assert.IsType<TerminalTabViewModel>(workspace.ActiveTab);
            Assert.Equal($"agent-term:{bot.Id}", globalTab.TabKey);
            Assert.Null(globalTab.WorktreeId);
            Assert.Equal(globalDir, globalTab.WorkingDirectory);

            // Closing worktree tabs & emitting cwd output must NOT pollute global session.json or bot.LastWorkingDirectory
            var wt2Session = sessionFactory.CreatedSessions[1];
            wt2Session.EmitOutput($"PS {wt2Dir}> \r\n");
            workspace.CloseTab(wt1Tab);
            workspace.CloseTab(wt2Tab);

            var storedSession = sessionStore.Load(bot);
            Assert.NotNull(storedSession);
            Assert.Equal(globalDir, storedSession.LastWorkingDirectory);
            Assert.Equal(globalDir, state.GetBot(bot.Id)!.LastWorkingDirectory);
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
    public async Task NewWorktree_BelongsToItsProject_UnlessAnOpenWorkIsInScope()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-wt-work-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "my-repo");
        Directory.CreateDirectory(repoDir);

        try
        {
            var gitService = new FakeGitService { IsGitRepositoryResult = true };
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(tempRoot));
            var project = await state.RegisterLocalProjectAsync(repoDir, SampleWorkspaceSeed.Work1Id);
            state.UpdateWork(SampleWorkspaceSeed.Work1Id, new WorkUpdateRequest(Status: WorkStatus.Completed));
            var workCount = state.GetWorks().Count;

            // All scope, and a finished work in scope: no work at all, the worktree sits under its project.
            foreach (var scope in new string?[] { null, SampleWorkspaceSeed.Work1Id })
            {
                var (created, git) = await state.CreateGitWorktreeAsync(
                    project.Id, $"wt-{scope ?? "all"}", $"feat/wt-{scope ?? "all"}", createNewBranch: true,
                    baseBranch: "main", targetPath: null, purpose: "로그인 버그 수정", workId: scope);
                Assert.True(git.Succeeded);
                Assert.Equal(string.Empty, created!.WorkId);
                Assert.Contains(state.GetSidebarProjects(null).Single(g => g.Project.Id == project.Id).Worktrees, w => w.Id == created.Id);
            }

            Assert.Equal(workCount, state.GetWorks().Count);

            // An open work in scope keeps receiving its worktrees.
            var open = state.AddWork(new WorkCreateRequest("진행 중 작업"));
            var (joined, _) = await state.CreateGitWorktreeAsync(
                project.Id, "wt-open", "feat/wt-open", createNewBranch: true,
                baseBranch: "main", targetPath: null, purpose: null, workId: open.Id);
            Assert.Equal(open.Id, joined!.WorkId);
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
    public void ProjectRootAndWorktree_AreSeparateTabAreas()
    {
        var root = Path.Combine(Path.GetTempPath(), $"pylon-areas-{Guid.NewGuid():N}");
        var wtDir = Path.Combine(root, "wt-a");
        Directory.CreateDirectory(wtDir);
        try
        {
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), new ImmediateUiDispatcher(), new MarkdownRenderService(), new FakeLocalApiInfo())
            {
                WorktreeIdForPath = path => path is not null && path.StartsWith(wtDir, StringComparison.OrdinalIgnoreCase) ? "wt-a" : null
            };

            workspace.SwitchProjectScope("p1");
            var rootTerm = workspace.OpenOrFocusPowerShell(root, "root", projectId: "p1");
            workspace.SwitchProjectScope("p1", "wt-a");
            var wtTerm = workspace.OpenOrFocusPowerShell(wtDir, "wt", projectId: "p1");

            // Worktree area: only its own terminal.
            Assert.Equal([wtTerm], workspace.PrimaryTabs.Concat(workspace.SplitTabs));

            // Project root area: only the root terminal.
            workspace.SwitchProjectScope("p1");
            Assert.Equal([rootTerm], workspace.PrimaryTabs.Concat(workspace.SplitTabs));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentList_InAWork_ShowsOnlyThatWorksAgents()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-agent-scope-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "my-repo");
        Directory.CreateDirectory(repoDir);

        try
        {
            var state = new WorkspaceStateService(new FakeGitService { IsGitRepositoryResult = true }, SampleWorkspaceSeed.Create(tempRoot));
            var project = await state.RegisterLocalProjectAsync(repoDir, SampleWorkspaceSeed.Work1Id);
            var workA = state.AddWork(new WorkCreateRequest("작업 A"));
            var workB = state.AddWork(new WorkCreateRequest("작업 B"));
            var wtA = state.AddWorktree(new WorktreeCreateRequest(project.Id, "a", "feat/a", WorkId: workA.Id));
            var wtB = state.AddWorktree(new WorktreeCreateRequest(project.Id, "b", "feat/b", WorkId: workB.Id));

            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
            sidebar.SyncLiveTerminalAgents(
            [
                (AgentActivityBoard.WorktreeKey(wtA.Id), AgentType.Claude),
                (AgentActivityBoard.WorktreeKey(wtB.Id), AgentType.Codex),
                (AgentActivityBoard.ProjectKey(project.Id), AgentType.Claude)
            ]);

            sidebar.RefreshForScope(null);
            Assert.Equal(3, sidebar.AgentActivityGroups.Sum(g => g.Count));

            sidebar.RefreshForScope(workA.Id);
            var shown = sidebar.AgentActivityGroups.SelectMany(g => g.Items).ToList();
            Assert.Equal([wtA.Id], shown.Select(i => i.WorktreeId));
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
    public async Task WorktreeAndBranchDialog_SupportsTwoModes_OptionalPurpose_NoBotAssign_AndGitErrorReporting()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-wt-modes-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "my-repo");
        Directory.CreateDirectory(repoDir);

        try
        {
            var gitService = new FakeGitService
            {
                IsGitRepositoryResult = true,
                Branches =
                [
                    new GitBranchInfo("main", IsCurrent: true, IsRemote: false),
                    new GitBranchInfo("release/v1", IsCurrent: false, IsRemote: false),
                    new GitBranchInfo("origin/main", IsCurrent: false, IsRemote: true)
                ]
            };

            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create(tempRoot));
            var project = await state.RegisterLocalProjectAsync(repoDir, SampleWorkspaceSeed.Work1Id);
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: gitService);

            WorktreeModel? createdEventWt = null;
            (ProjectModel Project, string BranchName, bool CheckedOut)? createdBranchEvent = null;
            sidebar.WorktreeCreated += (_, wt) => createdEventWt = wt;
            sidebar.BranchCreated += (_, info) => createdBranchEvent = info;

            // 1. Open dialog -> loads branches, defaults to NewWorktree mode
            sidebar.OpenAddWorktreeDialogCommand.Execute(project);
            await sidebar.LoadGitBranchesForTargetProjectAsync(project);

            Assert.True(sidebar.IsAddWorktreeDialogOpen);
            Assert.True(sidebar.IsNewWorktreeMode);
            Assert.True(sidebar.IsTargetProjectGitRepository);
            Assert.Equal(3, sidebar.AvailableBaseBranches.Count);
            Assert.Equal(2, sidebar.AvailableLocalBranches.Count);
            Assert.Equal("main", sidebar.SelectedBaseBranch);

            // Mode 1: New Worktree with EMPTY purpose (optional!) -> succeeds with 0 participant bots
            sidebar.NewWorktreeName = "wt-clean";
            Assert.Equal("feat/wt-clean", sidebar.NewWorktreeBranch);
            Assert.Contains(Path.Combine(".pylon", "works"), sidebar.NewWorktreePath, StringComparison.OrdinalIgnoreCase);
            sidebar.NewWorktreePurpose = string.Empty;

            await sidebar.ConfirmAddWorktreeCommand.ExecuteAsync(null);
            Assert.False(sidebar.IsAddWorktreeDialogOpen);
            Assert.NotNull(createdEventWt);
            Assert.Equal(string.Empty, createdEventWt.AssignedBotId);
            Assert.Single(gitService.AddWorktreeCalls);

            // 2. Mode 2: New Branch Only -> calls CreateGitBranchAsync and fires BranchCreated
            sidebar.OpenAddWorktreeDialogCommand.Execute(project);
            await sidebar.LoadGitBranchesForTargetProjectAsync(project);
            sidebar.SetWorktreeDialogModeCommand.Execute(WorktreeCreationMode.NewBranchOnly);
            Assert.True(sidebar.IsNewBranchOnlyMode);

            sidebar.NewWorktreeBranch = "hotfix/login";
            sidebar.CheckoutNewBranchImmediately = true;
            await sidebar.ConfirmAddWorktreeCommand.ExecuteAsync(null);

            Assert.False(sidebar.IsAddWorktreeDialogOpen);
            Assert.Single(gitService.CreateBranchCalls);
            Assert.Equal("hotfix/login", gitService.CreateBranchCalls[0].BranchName);
            Assert.True(gitService.CreateBranchCalls[0].CheckoutAfterCreate);
            Assert.NotNull(createdBranchEvent);
            Assert.Equal("hotfix/login", createdBranchEvent.Value.BranchName);

            // 3. Git failure keeps dialog open and surfaces validation error
            gitService.NextAddWorktreeResult = new GitOperationResult(false, "브랜치 'feat/dup'가 이미 존재합니다.");
            sidebar.OpenAddWorktreeDialogCommand.Execute(project);
            await sidebar.LoadGitBranchesForTargetProjectAsync(project);
            sidebar.NewWorktreeName = "dup";
            await sidebar.ConfirmAddWorktreeCommand.ExecuteAsync(null);

            Assert.True(sidebar.IsAddWorktreeDialogOpen);
            Assert.Contains("이미 존재합니다", sidebar.AddWorktreeValidationError);

            // 4. Non-git repository blocks creation with clear error
            gitService.IsGitRepositoryResult = false;
            await sidebar.LoadGitBranchesForTargetProjectAsync(project);
            Assert.False(sidebar.IsTargetProjectGitRepository);
            await sidebar.ConfirmAddWorktreeCommand.ExecuteAsync(null);

            Assert.True(sidebar.IsAddWorktreeDialogOpen);
            Assert.Contains("Git 저장소가 아닙니다", sidebar.AddWorktreeValidationError);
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
    public async Task RightInspector_RapidTargetSwitchAndBotSwitch_CancelsPreviousLoadAndPreventsStaleOverwrite()
    {
        var gitService = new ControllableAsyncGitService();
        var fileSystem = new ControllableAsyncFileSystemService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, new DiffService());

        var projectA = state.GetProject("proj-checkout")!;
        var projectB = state.GetAllProjects().First(p => p.Id != projectA.Id);
        var bot = state.GetAllBots().First();

        var load1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var load1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken load1Token = default;

        gitService.GetChangedFilesHandler = async (targetId, _, _, ct) =>
        {
            if (targetId == projectA.Id)
            {
                load1Token = ct;
                load1Started.TrySetResult();
                await load1Release.Task;
                return
                [
                    new GitFileChange("stale-a.cs", "C:\\stale-a.cs", "M", "수정됨", 1, 0, true, targetId)
                ];
            }

            return
            [
                new GitFileChange("fresh-b.cs", "C:\\fresh-b.cs", "M", "수정됨", 1, 0, true, targetId)
            ];
        };

        fileSystem.LoadFileTreeHandler = (targetId, _, _, _) =>
        {
            var fileName = targetId == projectA.Id ? "stale-a.cs" : "fresh-b.cs";
            return Task.FromResult<IReadOnlyList<FileTreeNode>>(
            [
                new FileTreeNode
                {
                    Name = fileName,
                    FullPath = $"C:\\{fileName}",
                    RelativePath = fileName,
                    IsDirectory = false,
                    IsVirtual = true,
                    Extension = ".cs",
                    WorktreeId = targetId
                }
            ]);
        };

        var load1Task = inspector.LoadProjectAsync(projectA);
        await load1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await inspector.LoadProjectAsync(projectB);

        Assert.True(load1Token.IsCancellationRequested);
        Assert.Equal(projectB.Name, inspector.ActiveTargetName);
        Assert.Single(inspector.ChangedFiles);
        Assert.Equal("fresh-b.cs", inspector.ChangedFiles[0].RelativePath);

        // Release stale load1 after projectB already completed; stale results must NOT overwrite projectB
        load1Release.TrySetResult();
        await load1Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(projectB.Name, inspector.ActiveTargetName);
        Assert.Single(inspector.ChangedFiles);
        Assert.Equal("fresh-b.cs", inspector.ChangedFiles[0].RelativePath);
        Assert.Single(inspector.FileTree);
        Assert.Equal("fresh-b.cs", inspector.FileTree[0].RelativePath);
        Assert.False(inspector.IsLoading);
        Assert.Null(inspector.ErrorMessage);

        // Switching to a bot while another directory load is in-flight cancels it cleanly
        var load3Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var load3Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken load3Token = default;

        gitService.GetChangedFilesHandler = async (targetId, _, _, ct) =>
        {
            load3Token = ct;
            load3Started.TrySetResult();
            await load3Release.Task;
            return
            [
                new GitFileChange("stale-after-bot.cs", "C:\\stale-after-bot.cs", "M", "수정됨", 1, 0, true, targetId)
            ];
        };

        var load3Task = inspector.LoadProjectAsync(projectA);
        await load3Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await inspector.LoadBotAsync(bot);
        Assert.True(load3Token.IsCancellationRequested);
        Assert.True(inspector.IsBotTarget);
        Assert.False(inspector.IsLoading);

        load3Release.TrySetResult();
        await load3Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(inspector.IsBotTarget);
        Assert.False(inspector.IsLoading);
        Assert.Null(inspector.ErrorMessage);
        Assert.DoesNotContain(inspector.ChangedFiles, c => c.RelativePath == "stale-after-bot.cs");
    }

    [Fact]
    public async Task MainShell_Shutdown_CancelsAndWaitsForInFlightInspectorLoad()
    {
        var gitService = new ControllableAsyncGitService();
        var fileSystem = new ControllableAsyncFileSystemService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var dispatcher = new ImmediateUiDispatcher();
        var apiInfo = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: gitService);
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), apiInfo);
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, new DiffService());
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector);

        var project = state.GetAllProjects().First();
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCompleted = false;
        CancellationToken capturedToken = default;

        gitService.GetChangedFilesHandler = async (_, _, _, ct) =>
        {
            capturedToken = ct;
            loadStarted.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                // Simulate brief git.exe termination wait before process handle releases temp folder
                await Task.Delay(60, CancellationToken.None);
                cleanupCompleted = true;
                throw;
            }

            return [];
        };

        fileSystem.LoadFileTreeHandler = (_, _, _, _) => Task.FromResult<IReadOnlyList<FileTreeNode>>([]);

        shell.Sidebar.SelectProjectCommand.Execute(project);
        await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        shell.Shutdown();

        Assert.True(capturedToken.IsCancellationRequested);
        Assert.True(cleanupCompleted);
        Assert.False(shell.Inspector.IsLoading);
    }

    [Fact]
    public void FileTreeExplorerLaunch_OpensCurrentDirectoryWhenUnselected_AndRevealsSelectedNode()
    {
        var gitService = new FakeGitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent-demo-path"));
        var shellLauncher = new FakeShellLauncherService();
        var inspector = new RightInspectorViewModel(
            state,
            gitService,
            new ControllableAsyncFileSystemService(),
            new DiffService(),
            shellLauncher: shellLauncher);

        inspector.ActiveTargetPath = @"C:\workspace\pylon";

        // Empty-space / no-selection opens the current folder directly (not its parent via /select)
        Assert.True(inspector.OpenFileTreeTargetInExplorer(null));
        Assert.Single(shellLauncher.OpenedPaths);
        Assert.Equal(@"C:\workspace\pylon", shellLauncher.OpenedPaths[0]);
        Assert.Empty(shellLauncher.RevealedPaths);

        // Virtual node falls back to opening the current folder directly
        var virtualNode = new FileTreeNode
        {
            Name = "demo.md",
            FullPath = @"C:\workspace\pylon\demo.md",
            RelativePath = "demo.md",
            IsDirectory = false,
            IsVirtual = true
        };
        Assert.True(inspector.OpenFileTreeTargetInExplorer(virtualNode));
        Assert.Equal(2, shellLauncher.OpenedPaths.Count);
        Assert.Empty(shellLauncher.RevealedPaths);

        // Selected real file reveals that file in Explorer
        var fileNode = new FileTreeNode
        {
            Name = "README.md",
            FullPath = @"C:\workspace\pylon\README.md",
            RelativePath = "README.md",
            IsDirectory = false,
            IsVirtual = false
        };
        Assert.True(inspector.OpenFileTreeTargetInExplorer(fileNode));
        Assert.Single(shellLauncher.RevealedPaths);
        Assert.Equal(@"C:\workspace\pylon\README.md", shellLauncher.RevealedPaths[0]);
        Assert.Equal(2, shellLauncher.OpenedPaths.Count);

        // Selected real subfolder reveals that subfolder in Explorer
        var folderNode = new FileTreeNode
        {
            Name = "src",
            FullPath = @"C:\workspace\pylon\src",
            RelativePath = "src",
            IsDirectory = true,
            IsVirtual = false
        };
        Assert.True(inspector.OpenFileTreeTargetInExplorer(folderNode));
        Assert.Equal(2, shellLauncher.RevealedPaths.Count);
        Assert.Equal(@"C:\workspace\pylon\src", shellLauncher.RevealedPaths[1]);

        // Empty ActiveTargetPath with no node returns false without launching Explorer
        inspector.ActiveTargetPath = string.Empty;
        Assert.False(inspector.OpenFileTreeTargetInExplorer(null));
        Assert.Equal(2, shellLauncher.OpenedPaths.Count);
        Assert.Equal(2, shellLauncher.RevealedPaths.Count);
    }

    private sealed class ControllableAsyncGitService : IGitService
    {
        public Func<string, string, bool, CancellationToken, Task<IReadOnlyList<GitFileChange>>>? GetChangedFilesHandler { get; set; }

        public Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult("main");
        }

        public Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<DiscoveredWorktree>>([]);
        }

        public Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(
            string worktreeId,
            string directoryPath,
            bool isRealPath,
            CancellationToken cancellationToken = default)
        {
            if (GetChangedFilesHandler is not null)
            {
                return GetChangedFilesHandler(worktreeId, directoryPath, isRealPath, cancellationToken);
            }

            return Task.FromResult<IReadOnlyList<GitFileChange>>([]);
        }

        public Task<DiffPair> GetFileDiffContentsAsync(
            GitFileChange change,
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new DiffPair(string.Empty, string.Empty, change.StatusLabel));
        }

        public Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<GitBranchInfo>>([]);
        }

        public Task<GitOperationResult> AddWorktreeAsync(
            string repositoryPath,
            string targetPath,
            string branchName,
            bool createNewBranch,
            string? baseBranch = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GitOperationResult(true, "ok", targetPath, branchName));
        }

        public Task<GitOperationResult> CreateBranchAsync(
            string repositoryPath,
            string branchName,
            string? baseBranch = null,
            bool checkoutAfterCreate = true,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GitOperationResult(true, "ok", repositoryPath, branchName));
        }
    }

    private sealed class ControllableAsyncFileSystemService : IFileSystemService
    {
        public Func<string, string, bool, CancellationToken, Task<IReadOnlyList<FileTreeNode>>>? LoadFileTreeHandler { get; set; }

        public Task<IReadOnlyList<FileTreeNode>> LoadFileTreeAsync(
            string worktreeId,
            string rootPath,
            bool isRealPath,
            CancellationToken cancellationToken = default)
        {
            if (LoadFileTreeHandler is not null)
            {
                return LoadFileTreeHandler(worktreeId, rootPath, isRealPath, cancellationToken);
            }

            return Task.FromResult<IReadOnlyList<FileTreeNode>>([]);
        }

        public Task<string> ReadFileContentAsync(FileTreeNode node, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(string.Empty);
        }

        public Task WriteFileContentAsync(string fullPath, string content, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private static FileTreeNode? FindFirstFile(IEnumerable<FileTreeNode> nodes, string extension)
    {
        foreach (var node in nodes)
        {
            if (!node.IsDirectory && string.Equals(node.Extension, extension, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            if (node.Children.Count > 0)
            {
                var found = FindFirstFile(node.Children, extension);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static async Task WaitForActiveTerminalAsync(MainShellViewModel shell)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (shell.Workspace.ActiveTab is TerminalTabViewModel)
            {
                return;
            }

            await Task.Delay(20);
        }
    }
}
