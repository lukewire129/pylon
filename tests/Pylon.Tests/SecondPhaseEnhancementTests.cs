using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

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
        var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector, themeService);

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
        Assert.Contains("window.PylonMarkdown", lightHtml);
        Assert.DoesNotContain("https://", lightHtml, StringComparison.OrdinalIgnoreCase);

        shell.ToggleThemeCommand.Execute(null);
        Assert.True(shell.IsDarkTheme);
        Assert.Equal(AppThemeMode.Dark, themeService.CurrentTheme);
    }

    [Fact]
    public void BotHarnessService_ScaffoldsAllDefaultFiles_AndPreservesExistingFiles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-harness-test-{Guid.NewGuid():N}");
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
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-addbot-test-{Guid.NewGuid():N}");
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
    public async Task KestrelBotApi_SilentUpdate_AndServiceDeleteHonorsHarnessPreservation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-api-bots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var harnessService = new BotHarnessService(tempRoot);
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"), harnessService);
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

            // GET /api/bots remains readable, while removed PUT /api/bots/{id} control endpoint is rejected.
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/bots")).StatusCode);
            var originalRole = state.GetBot("bot-arch")!.Role;
            var updateResp = await http.PutAsJsonAsync(
                "/api/bots/bot-arch",
                new BotUpdateRequest(Role: "API 게이트웨이 설계", CurrentActivity: "즉시 반영 업데이트 확인"),
                ApiJsonOptions);
            Assert.True(updateResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
            Assert.Equal(originalRole, state.GetBot("bot-arch")!.Role);

            // Removed proposal / A2A endpoints no longer exist.
            Assert.True((await http.GetAsync("/api/bots/proposals")).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/a2a", content: null)).StatusCode);

            // Service-level delete: remove harness folder when requested.
            var disposableHarness = Path.Combine(tempRoot, "disposable-bot");
            var disposableBot = state.AddBot(
                "임시봇",
                "임시",
                AgentType.ScriptOnly,
                "삭제 테스트",
                activeWorkId: null,
                disposableHarness,
                BotRolePreset.Custom,
                scaffoldHarness: true);
            Assert.True(Directory.Exists(disposableHarness));
            Assert.True(state.DeleteBot(disposableBot.Id, preserveHarnessOnDisk: false));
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
        var tempFile = Path.Combine(Path.GetTempPath(), $"pylon-md-test-{Guid.NewGuid():N}.md");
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
    public async Task ProjectGroups_FilterCleanlyBetweenAllScopeAndWorkScope()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var folderPicker = new FakeFolderPickerService();
        var sidebar = new LeftSidebarViewModel(state, folderPicker);

        // Add custom empty group
        sidebar.OpenAddGroupDialogCommand.Execute(null);
        sidebar.NewGroupName = "사이드 프로젝트";
        sidebar.ConfirmAddGroupCommand.Execute(null);

        // All scope: shows all groups (including empty new group) and existing worktrees per project
        sidebar.RefreshForScope(null);
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "회사 프로젝트");
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "개인 프로젝트");
        Assert.Contains(sidebar.GroupedProjects, g => g.Group.Name == "사이드 프로젝트" && g.IsEmpty);
        Assert.All(sidebar.GroupedProjects.SelectMany(g => g.Projects), p =>
        {
            Assert.Equal(p.Worktrees.Count > 0, p.ShowWorktrees);
        });

        // Register a project into the new group
        var tempProjDir = Path.Combine(Path.GetTempPath(), $"pylon-grp-proj-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempProjDir);
        try
        {
            var sideGroup = state.GetProjectGroups().First(g => g.Name == "사이드 프로젝트");
            folderPicker.NextResult = tempProjDir;
            await sidebar.AddLocalProjectToGroupCommand.ExecuteAsync(sideGroup);

            sidebar.RefreshForScope(null);
            var refreshedSide = sidebar.GroupedProjects.First(g => g.Group.Id == sideGroup.Id);
            Assert.Single(refreshedSide.Projects);

            // 작업 #1 scope: hides unrelated "사이드 프로젝트" group & shows worktrees under related projects
            sidebar.RefreshForScope(SampleWorkspaceSeed.Work1Id);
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

    [Fact]
    public async Task FreshWorkspace_HasNoDefaultGroups_AndRegistersProjectsWithoutGroupByDefault()
    {
        var state = new WorkspaceStateService(new GitService(), seedData: null);
        Assert.Empty(state.GetProjectGroups());

        var folderPicker = new FakeFolderPickerService();
        var sidebar = new LeftSidebarViewModel(state, folderPicker);
        sidebar.RefreshForScope(null);

        sidebar.OpenAddProjectDialogCommand.Execute(null);
        Assert.False(sidebar.HasCustomProjectGroups);
        Assert.Equal(DefaultProjectGroupIds.Uncategorized, sidebar.SelectedProjectGroupForAdd?.Id);

        var tempDir1 = Path.Combine(Path.GetTempPath(), $"pylon-nogrp-1-{Guid.NewGuid():N}");
        var tempDir2 = Path.Combine(Path.GetTempPath(), $"pylon-nogrp-2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir1);
        Directory.CreateDirectory(tempDir2);
        try
        {
            sidebar.NewProjectFolderPath = tempDir1;
            await sidebar.ConfirmAddProjectCommand.ExecuteAsync(null);

            var proj1 = Assert.Single(state.GetAllProjects());
            Assert.Equal(DefaultProjectGroupIds.Uncategorized, proj1.GroupId);
            var rootNode = Assert.Single(sidebar.GroupedProjects);
            Assert.False(rootNode.ShowHeader);
            Assert.Single(rootNode.Projects);

            // Adding a custom group still keeps "그룹 없음" as the default in AddProject dialog.
            sidebar.OpenAddGroupDialogCommand.Execute(null);
            sidebar.NewGroupName = "내 그룹";
            sidebar.ConfirmAddGroupCommand.Execute(null);

            sidebar.OpenAddProjectDialogCommand.Execute(null);
            Assert.True(sidebar.HasCustomProjectGroups);
            Assert.Equal(DefaultProjectGroupIds.Uncategorized, sidebar.SelectedProjectGroupForAdd?.Id);

            sidebar.NewProjectFolderPath = tempDir2;
            await sidebar.ConfirmAddProjectCommand.ExecuteAsync(null);
            var proj2 = state.GetAllProjects().First(p => p.RootPath.Equals(tempDir2, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(DefaultProjectGroupIds.Uncategorized, proj2.GroupId);
        }
        finally
        {
            if (Directory.Exists(tempDir1)) Directory.Delete(tempDir1, recursive: true);
            if (Directory.Exists(tempDir2)) Directory.Delete(tempDir2, recursive: true);
        }
    }
}
