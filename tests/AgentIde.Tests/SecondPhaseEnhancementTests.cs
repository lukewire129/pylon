using System.Net;
using System.Net.Http.Json;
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

public sealed class SecondPhaseEnhancementTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [Fact]
    public void ThemeService_TogglesDarkAndLight_UpdatesShellAndMarkdownHtml()
    {
        var themeService = new ThemeService();
        var gitService = new GitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var dispatcher = new ImmediateUiDispatcher();
        var apiInfo = new FakeLocalApiInfo();
        var markdownService = new MarkdownRenderService();
        var fileSystem = new FileSystemService();

        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
        var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, markdownService, apiInfo, fileSystem, themeService);
        var inspector = new RightInspectorViewModel(state, gitService, fileSystem, new DiffService());
        var notifications = new BotNotificationsViewModel(state, apiInfo, dispatcher);
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, themeService, notifications);

        Assert.True(shell.IsDarkTheme);
        Assert.Equal(AppThemeMode.Dark, themeService.CurrentTheme);

        var lightHtmlBefore = markdownService.RenderToOfflineHtml("# 제목", "README.md", AppThemeMode.Dark);
        Assert.Contains("data-theme=\"dark\"", lightHtmlBefore);

        shell.ToggleThemeCommand.Execute(null);
        Assert.False(shell.IsDarkTheme);
        Assert.Equal(AppThemeMode.Light, themeService.CurrentTheme);
        Assert.Equal("다크", shell.ThemeToggleLabel);

        var lightHtml = markdownService.RenderToOfflineHtml("# 제목", "README.md", AppThemeMode.Light);
        Assert.Contains("data-theme=\"light\"", lightHtml);
        Assert.Contains("window.AgentIdeMarkdown", lightHtml);
        Assert.DoesNotContain("https://", lightHtml, StringComparison.OrdinalIgnoreCase);

        shell.ToggleThemeCommand.Execute(null);
        Assert.True(shell.IsDarkTheme);
        Assert.Equal(AppThemeMode.Dark, themeService.CurrentTheme);
    }

    [Fact]
    public void BotHarnessService_ScaffoldsAllDefaultFiles_AndPreservesExistingFiles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-harness-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var harnessService = new BotHarnessService(tempRoot);
            var harnessDir = harnessService.GetDefaultHarnessPath("My QA Bot");
            Assert.EndsWith("my-qa-bot", harnessDir, StringComparison.OrdinalIgnoreCase);

            var bot = new BotModel(
                "bot-test-1",
                "My QA Bot",
                "통합 검증",
                AgentType.Codex,
                "QA 전담 봇",
                BotStatus.Idle,
                "대기",
                harnessDir,
                BotRolePreset.QA);

            var first = harnessService.ScaffoldHarness(bot);
            Assert.Equal(4, first.CreatedFiles.Count);
            Assert.Empty(first.PreservedFiles);
            Assert.True(Directory.Exists(Path.Combine(harnessDir, "skills")));
            Assert.True(Directory.Exists(Path.Combine(harnessDir, "memory")));
            Assert.True(File.Exists(Path.Combine(harnessDir, "bot.json")));
            Assert.True(File.Exists(Path.Combine(harnessDir, "SOUL.md")));
            Assert.True(File.Exists(Path.Combine(harnessDir, "MEMORY.md")));
            Assert.True(File.Exists(Path.Combine(harnessDir, "AGENTS.md")));

            var soulPath = Path.Combine(harnessDir, "SOUL.md");
            var soulContent = File.ReadAllText(soulPath);
            Assert.Contains("QA", soulContent);
            Assert.Contains("My QA Bot", soulContent);

            // Customize SOUL.md and re-scaffold: must NOT overwrite existing file.
            File.WriteAllText(soulPath, "# Custom Soul Preserved");
            var second = harnessService.ScaffoldHarness(bot);
            Assert.Empty(second.CreatedFiles);
            Assert.Equal(4, second.PreservedFiles.Count);
            Assert.Equal("# Custom Soul Preserved", File.ReadAllText(soulPath));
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
    public void AddBotDialog_AutoUpdatesHarnessSlug_AndScaffoldsOnConfirm()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-addbot-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var harnessService = new BotHarnessService(tempRoot);
            var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"), harnessService);
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), harnessService);

            sidebar.OpenAddBotDialogCommand.Execute(null);
            sidebar.NewBotName = "Payments Backend";
            sidebar.NewBotRolePreset = BotRolePreset.Backend;

            Assert.EndsWith("payments-backend", sidebar.NewBotHarnessPath, StringComparison.OrdinalIgnoreCase);

            sidebar.ConfirmAddBotCommand.Execute(null);

            Assert.False(sidebar.IsAddBotDialogOpen);
            var created = state.GetAllBots().FirstOrDefault(b => b.Name == "Payments Backend");
            Assert.NotNull(created);
            Assert.Equal(BotRolePreset.Backend, created.RolePreset);
            Assert.True(File.Exists(Path.Combine(created.HarnessPath, "bot.json")));
            Assert.True(File.Exists(Path.Combine(created.HarnessPath, "SOUL.md")));
            Assert.True(File.Exists(Path.Combine(created.HarnessPath, "MEMORY.md")));
            Assert.True(File.Exists(Path.Combine(created.HarnessPath, "AGENTS.md")));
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
    public async Task KestrelBotCrudApi_SilentUpdateVsApprovalForCreateAndDelete_WorksEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-api-bots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var harnessService = new BotHarnessService(tempRoot);
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"), harnessService);
        var apiHost = new LocalApiHostService(state);
        var notifications = new BotNotificationsViewModel(state, apiHost, new ImmediateUiDispatcher());

        var proposalEvents = 0;
        state.BotProposalSubmitted += (_, _) => proposalEvents++;

        using var cts = new CancellationTokenSource();
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        apiHost.Ready += (_, _) => readyTcs.TrySetResult();

        await apiHost.StartAsync(cts.Token);
        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
            http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);

            // 1. PUT /api/bots/{id} -> Silent immediate update (NO proposal, NO toast, NO event)
            var updateResp = await http.PutAsJsonAsync(
                "/api/bots/bot-arch",
                new BotUpdateRequest(Role: "API 게이트웨이 설계", CurrentActivity: "즉시 반영 업데이트 확인"),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
            Assert.Equal("API 게이트웨이 설계", state.GetBot("bot-arch")!.Role);
            Assert.Equal(0, proposalEvents);
            Assert.Equal(0, notifications.PendingCount);
            Assert.False(notifications.IsToastVisible);

            // 2. POST /api/bots/proposals -> Queued pending + notifies UI (not yet in bot list)
            var customHarness = Path.Combine(tempRoot, "api-created-bot");
            var createResp = await http.PostAsJsonAsync(
                "/api/bots/proposals",
                new BotCreateProposalRequest(
                    Name: "API제안봇",
                    Role: "성능 프로파일링",
                    RolePreset: BotRolePreset.Backend,
                    AgentType: AgentType.Claude,
                    HarnessPath: customHarness,
                    Reason: "성능 점검 전담 봇 제안"),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.Accepted, createResp.StatusCode);
            var createProposal = await createResp.Content.ReadFromJsonAsync<BotProposalModel>(ApiJsonOptions);
            Assert.NotNull(createProposal);
            Assert.Equal(1, proposalEvents);
            Assert.Equal(1, notifications.PendingCount);
            Assert.True(notifications.IsToastVisible);
            Assert.DoesNotContain(state.GetAllBots(), b => b.Name == "API제안봇");

            // Approve create proposal -> scaffolds harness & adds bot
            var approveCreateResp = await http.PostAsync($"/api/bots/proposals/{createProposal.Id}/approve", content: null);
            Assert.Equal(HttpStatusCode.OK, approveCreateResp.StatusCode);
            var createdBot = state.GetAllBots().FirstOrDefault(b => b.Name == "API제안봇");
            Assert.NotNull(createdBot);
            Assert.True(File.Exists(Path.Combine(customHarness, "SOUL.md")));
            Assert.Equal(0, notifications.PendingCount);

            // 3. DELETE /api/bots/{id}/proposals -> Queued pending with PreserveHarnessOnDisk=true default
            var delResp = await http.DeleteAsync($"/api/bots/{createdBot.Id}/proposals");
            Assert.Equal(HttpStatusCode.Accepted, delResp.StatusCode);
            var delProposal = await delResp.Content.ReadFromJsonAsync<BotProposalModel>(ApiJsonOptions);
            Assert.NotNull(delProposal);
            Assert.True(delProposal.PreserveHarnessOnDisk);
            Assert.NotNull(state.GetBot(createdBot.Id));
            Assert.Equal(1, notifications.PendingCount);

            // Approve delete with default preserve=true -> removed from list, disk folder preserved!
            var approveDelResp = await http.PostAsJsonAsync(
                $"/api/bots/proposals/{delProposal.Id}/approve",
                new BotProposalApprovePayload(PreserveHarnessOnDisk: true),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.OK, approveDelResp.StatusCode);
            Assert.Null(state.GetBot(createdBot.Id));
            Assert.True(Directory.Exists(customHarness));

            // 4. Delete with PreserveHarnessOnDisk=false -> removes disk folder too
            var disposableHarness = Path.Combine(tempRoot, "disposable-bot");
            var disposableBot = state.AddBot(
                "임시봇",
                "임시",
                AgentType.ScriptOnly,
                "삭제 테스트",
                activeTicketId: null,
                disposableHarness,
                BotRolePreset.Custom,
                scaffoldHarness: true);
            Assert.True(Directory.Exists(disposableHarness));

            var delResp2 = await http.PostAsJsonAsync(
                $"/api/bots/{disposableBot.Id}/delete-proposal",
                new BotDeleteProposalPayload(Reason: "완전 삭제 테스트", PreserveHarnessOnDisk: true),
                ApiJsonOptions);
            var delProposal2 = await delResp2.Content.ReadFromJsonAsync<BotProposalModel>(ApiJsonOptions);
            Assert.NotNull(delProposal2);

            var approveDelResp2 = await http.PostAsJsonAsync(
                $"/api/bots/proposals/{delProposal2.Id}/approve",
                new BotProposalApprovePayload(PreserveHarnessOnDisk: false),
                ApiJsonOptions);
            Assert.Equal(HttpStatusCode.OK, approveDelResp2.StatusCode);
            Assert.Null(state.GetBot(disposableBot.Id));
            Assert.False(Directory.Exists(disposableHarness));
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MarkdownTab_SupportsThreeModes_TracksDirty_AndSavesRealDiskFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"agentide-md-test-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(tempFile, "# 초기 제목\n\n초기 본문");

        try
        {
            var fileSystem = new FileSystemService();
            var markdownService = new MarkdownRenderService();
            var themeService = new ThemeService();
            var workspace = new WorkspaceTabsViewModel(
                new FakePowerShellSessionFactory(),
                new ImmediateUiDispatcher(),
                markdownService,
                new FakeLocalApiInfo(),
                fileSystem,
                themeService);

            var savedPaths = new List<string>();
            workspace.FileSaved += (_, path) => savedPaths.Add(path);

            var node = new FileTreeNode
            {
                Name = Path.GetFileName(tempFile),
                FullPath = tempFile,
                RelativePath = Path.GetFileName(tempFile),
                IsDirectory = false,
                IsVirtual = false,
                Extension = ".md",
                WorktreeId = "wt-test"
            };

            var initialContent = await fileSystem.ReadFileContentAsync(node);
            var tab = Assert.IsType<MarkdownViewerTabViewModel>(workspace.OpenOrFocusFile(node, initialContent));

            // Defaults to Preview mode
            Assert.Equal(MarkdownViewMode.Preview, tab.ViewMode);
            Assert.True(tab.IsPreviewMode);
            Assert.False(tab.ShowEditor);
            Assert.True(tab.ShowPreview);
            Assert.False(tab.IsDirty);

            // Switch to Edit mode and modify content
            tab.SetEditModeCommand.Execute(null);
            Assert.True(tab.IsEditMode);
            Assert.True(tab.ShowEditor);
            Assert.False(tab.ShowPreview);

            tab.MarkdownContent = "# 수정된 제목\n\n- 항목 추가";
            Assert.True(tab.IsDirty);
            Assert.Contains("●", tab.Title);

            // Switch to Split mode -> both editor & live preview visible with updated HTML
            tab.SetSplitModeCommand.Execute(null);
            Assert.True(tab.IsSplitMode);
            Assert.True(tab.ShowEditor);
            Assert.True(tab.ShowPreview);
            Assert.Contains("수정된 제목", tab.RenderedBodyHtml);

            // Save to disk -> clears dirty state and fires FileSaved
            await tab.SaveAsync();
            Assert.False(tab.IsDirty);
            Assert.DoesNotContain("●", tab.Title);
            Assert.Single(savedPaths);
            Assert.Equal("# 수정된 제목\n\n- 항목 추가", await File.ReadAllTextAsync(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task ProjectGroups_FilterCleanlyBetweenAllScopeAndTicketScope()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var folderPicker = new FakeFolderPickerService();
        var sidebar = new LeftSidebarViewModel(state, folderPicker);

        // Add custom empty group
        sidebar.OpenAddGroupDialogCommand.Execute(null);
        sidebar.NewGroupName = "사이드 프로젝트";
        sidebar.ConfirmAddGroupCommand.Execute(null);

        // All scope: shows all groups (including empty new group), worktrees hidden!
        sidebar.RefreshForScope(null);
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "회사 프로젝트");
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "개인 프로젝트");
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "사이드 프로젝트" && g.IsEmpty);
        Assert.All(sidebar.GroupedProjects.SelectMany(g => g.Projects), p =>
        {
            Assert.False(p.ShowWorktrees);
            Assert.Empty(p.Worktrees);
        });

        // Register a project into the new group
        var tempProjDir = Path.Combine(Path.GetTempPath(), $"agentide-grp-proj-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempProjDir);
        try
        {
            var sideGroup = state.GetProjectGroups().First(g => g.Name == "사이드 프로젝트");
            folderPicker.NextResult = tempProjDir;
            await sidebar.AddLocalProjectToGroupCommand.ExecuteAsync(sideGroup);

            sidebar.RefreshForScope(null);
            var refreshedSide = sidebar.GroupedProjects.First(g => g.Group.Id == sideGroup.Id);
            Assert.Single(refreshedSide.Projects);

            // 티켓 #1 scope: hides unrelated "사이드 프로젝트" group & shows worktrees under related projects
            sidebar.RefreshForScope(SampleWorkspaceSeed.Ticket1Id);
            Assert.DoesNotContain(sidebar.GroupedProjects, g => g.Group.Id == sideGroup.Id);

            var companyGroup = sidebar.GroupedProjects.First(g => g.Group.Id == DefaultProjectGroupIds.Company);
            var checkout = companyGroup.Projects.First(p => p.Project.Id == "proj-checkout");
            Assert.True(checkout.ShowWorktrees);
            Assert.True(checkout.Worktrees.Count >= 3);
        }
        finally
        {
            if (Directory.Exists(tempProjDir))
            {
                Directory.Delete(tempProjDir, recursive: true);
            }
        }
    }
}
