using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests;

public sealed class CoreServicesAndApiTests
{
    [Fact]
    public void DiffService_ProducesAccurateUnifiedAndSideBySideModels()
    {
        var diffService = new DiffService();
        const string oldCode = "line1\noldLine\nline3";
        const string newCode = "line1\nnewLineA\nnewLineB\nline3";

        var doc = diffService.BuildDiff("src/Sample.cs", "수정됨", oldCode, newCode);

        Assert.Equal(2, doc.Additions);
        Assert.Equal(1, doc.Deletions);
        Assert.Contains(doc.UnifiedLines, l => l.Kind == DiffLineKind.Inserted && l.Text == "newLineA");
        Assert.Contains(doc.UnifiedLines, l => l.Kind == DiffLineKind.Deleted && l.Text == "oldLine");
        Assert.NotEmpty(doc.SideBySideRows);
    }

    [Fact]
    public void MarkdownRenderService_RendersOfflineHtmlWithoutExternalCdnLinks()
    {
        var service = new MarkdownRenderService();
        var html = service.RenderToOfflineHtml("# 제목\n\n- 항목 1\n- `code`", "README.md");

        Assert.Contains("<h1", html);
        Assert.Contains("<code>code</code>", html);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkspaceStateService_AddBotAndRegisterLocalProject_UpdatesState()
    {
        var gitService = new GitService();
        var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create("C:\\nonexistent"));

        var bot = state.AddBot("커스텀봇", "리팩토링 전담", AgentType.Codex, "테스트 추가 봇", SampleWorkspaceSeed.Work1Id);
        Assert.Contains(state.GetBotsForScope(SampleWorkspaceSeed.Work1Id), b => b.Id == bot.Id);

        var tempDir = Path.Combine(Path.GetTempPath(), $"pylon-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = await state.RegisterLocalProjectAsync(tempDir, SampleWorkspaceSeed.Work1Id);
            Assert.True(project.IsRealPath);
            Assert.Contains(state.GetAllProjects(), p => p.Id == project.Id);
            Assert.Contains(state.GetSidebarProjects(SampleWorkspaceSeed.Work1Id), g => g.Project.Id == project.Id);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalApiHostService_BindsLoopbackRandomPort_EnforcesToken_AndAndRejectsRemovedA2ARoute()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var apiHost = new LocalApiHostService(state);

        using var cts = new CancellationTokenSource();
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        apiHost.Ready += (_, _) => readyTcs.TrySetResult();

        await apiHost.StartAsync(cts.Token);
        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            Assert.StartsWith("http://127.0.0.1:", apiHost.BaseUrl, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(apiHost.SessionToken));

            using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };

            // /health is open
            var healthResp = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

            // /api/projects rejects missing token
            var unauthResp = await http.GetAsync("/api/projects");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // Authenticated requests succeed
            http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);
            var projectsResp = await http.GetAsync("/api/projects");
            Assert.Equal(HttpStatusCode.OK, projectsResp.StatusCode);

            var worksResp = await http.GetAsync("/api/works");
            Assert.Equal(HttpStatusCode.OK, worksResp.StatusCode);

            // Removed control endpoints are rejected
            var inviteResp = await http.PostAsJsonAsync("/api/works/no-such-work/invite", new { project = "p", prompt = "x" });
            Assert.True(inviteResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            var createWorkResp = await http.PostAsJsonAsync("/api/works", new { title = "blocked" });
            Assert.True(createWorkResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            var updateWorkResp = await http.PutAsJsonAsync($"/api/works/{SampleWorkspaceSeed.Work1Id}", new { title = "blocked" });
            Assert.True(updateWorkResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            var installPluginResp = await http.PostAsync("/api/plugins/install/claude", content: null);
            Assert.True(installPluginResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            var uninstallPluginResp = await http.PostAsync("/api/plugins/uninstall/claude", content: null);
            Assert.True(uninstallPluginResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            async Task<List<string>> WorktreeIdsAsync(string query)
            {
                using var doc = JsonDocument.Parse(await http.GetStringAsync($"/api/worktrees?{query}={SampleWorkspaceSeed.Work1Id}"));
                return doc.RootElement.EnumerateArray().Select(w => w.GetProperty("id").GetString()!).ToList();
            }

            Assert.NotEmpty(await WorktreeIdsAsync("workId"));

            var a2aResp = await http.PostAsync("/a2a", content: null);
            Assert.Equal(HttpStatusCode.NotFound, a2aResp.StatusCode);
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PowerShellSession_ExecutesRealCommand_AndInjectsEnvironmentVariables()
    {
        var outputBuffer = new System.Text.StringBuilder();
        var sync = new object();
        var outputTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var session = new PowerShellSession(new PowerShellSessionOptions(
            Directory.GetCurrentDirectory(),
            new Dictionary<string, string> { ["PYLON_BOT_ID"] = "bot-smoke" }));

        session.OutputReceived += (_, chunk) =>
        {
            string combined;
            lock (sync)
            {
                outputBuffer.Append(chunk);
                combined = StripAnsi(outputBuffer.ToString());
            }

            if (combined.Contains("BOT_RESULT=bot-smoke", StringComparison.Ordinal))
            {
                outputTcs.TrySetResult(combined);
            }
        };

        session.Start();
        await Task.Delay(500);
        await session.SendCommandAsync("Write-Output \"BOT_RESULT=$env:PYLON_BOT_ID\"");

        var matched = await outputTcs.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Assert.Contains("BOT_RESULT=bot-smoke", matched);
    }

    [Fact]
    public async Task GitService_RealTempRepository_ListsBranches_CreatesBranches_AndAddsWorktrees()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-git-real-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "sample-repo");
        var nonGitDir = Path.Combine(tempRoot, "not-a-repo");
        var newBranchWtDir = Path.Combine(tempRoot, "wt-parent", "wt-new-feature");
        var existingBranchWtDir = Path.Combine(tempRoot, "wt-existing-branch");
        var occupiedDir = Path.Combine(tempRoot, "occupied-dir");
        var statePath = Path.Combine(tempRoot, "state.json");

        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(nonGitDir);
        Directory.CreateDirectory(occupiedDir);
        await File.WriteAllTextAsync(Path.Combine(occupiedDir, "keep.txt"), "existing");

        try
        {
            await InitializeTempGitRepoAsync(repoDir);
            var git = new GitService();

            // 1. IsGitRepositoryAsync
            Assert.True(await git.IsGitRepositoryAsync(repoDir));
            Assert.False(await git.IsGitRepositoryAsync(nonGitDir));

            // 2. ListBranchesAsync on initial repo
            var initialBranches = await git.ListBranchesAsync(repoDir);
            Assert.Contains(initialBranches, b => b.Name == "main" && b.IsCurrent && !b.IsRemote);

            // 3. Reject dangerous branch names & non-empty target path
            var dashBranch = await git.CreateBranchAsync(repoDir, "-bad-option");
            Assert.False(dashBranch.Succeeded);
            var dotDotBranch = await git.CreateBranchAsync(repoDir, "feat/a..b");
            Assert.False(dotDotBranch.Succeeded);
            var spaceBranch = await git.CreateBranchAsync(repoDir, "feat/has space");
            Assert.False(spaceBranch.Succeeded);
            var occupiedResult = await git.AddWorktreeAsync(repoDir, occupiedDir, "feat/occupied", createNewBranch: true);
            Assert.False(occupiedResult.Succeeded);

            // 4. Create branch WITHOUT checkout
            var branchNoCheckout = await git.CreateBranchAsync(repoDir, "feat/standby", baseBranch: "main", checkoutAfterCreate: false);
            Assert.True(branchNoCheckout.Succeeded);
            Assert.Equal("main", await git.GetCurrentBranchAsync(repoDir));
            var afterStandby = await git.ListBranchesAsync(repoDir);
            Assert.Contains(afterStandby, b => b.Name == "feat/standby" && !b.IsCurrent && !b.IsRemote);

            // 5. AddWorktreeAsync checking out existing branch (feat/standby)
            var existingWtResult = await git.AddWorktreeAsync(repoDir, existingBranchWtDir, "feat/standby", createNewBranch: false);
            Assert.True(existingWtResult.Succeeded, existingWtResult.Message);
            Assert.True(Directory.Exists(existingBranchWtDir));
            Assert.True(File.Exists(Path.Combine(existingBranchWtDir, "README.md")));
            Assert.Equal("feat/standby", await git.GetCurrentBranchAsync(existingBranchWtDir));

            // 6. AddWorktreeAsync creating a new branch + parent directory
            var newWtResult = await git.AddWorktreeAsync(repoDir, newBranchWtDir, "feat/real-wt", createNewBranch: true, baseBranch: "main");
            Assert.True(newWtResult.Succeeded, newWtResult.Message);
            Assert.True(Directory.Exists(newBranchWtDir));
            Assert.Equal("feat/real-wt", await git.GetCurrentBranchAsync(newBranchWtDir));

            // 7. WorkspaceStateService.CreateGitWorktreeAsync & CreateGitBranchAsync end-to-end
            var store = new JsonAppStateStore(statePath);
            var harness = new BotHarnessService(Path.Combine(tempRoot, "bots"));
            var state = new WorkspaceStateService(git, SampleWorkspaceSeed.Create(botsRootDirectory: harness.BaseBotsDirectory), harness, store);
            var project = await state.RegisterLocalProjectAsync(repoDir, SampleWorkspaceSeed.Work1Id);

            // Project registration must NOT auto-assign any bot to discovered worktrees
            var registeredWts = state.GetAllWorktrees().Where(w => w.ProjectId == project.Id).ToList();
            Assert.NotEmpty(registeredWts);
            Assert.All(registeredWts, wt =>
            {
                Assert.Equal(string.Empty, wt.AssignedBotId);
            });

            var stateWtPath = Path.Combine(tempRoot, "state-wt-dir");
            var (createdWt, createWtGit) = await state.CreateGitWorktreeAsync(
                project.Id,
                "wt-state-real",
                "feat/state-wt",
                createNewBranch: true,
                baseBranch: "main",
                targetPath: stateWtPath,
                purpose: "실제 Git 워크트리 연동 테스트",
                workId: SampleWorkspaceSeed.Work1Id);

            Assert.True(createWtGit.Succeeded, createWtGit.Message);
            Assert.NotNull(createdWt);
            Assert.True(createdWt.IsRealPath);
            Assert.Equal(string.Empty, createdWt.AssignedBotId);
            Assert.True(Directory.Exists(stateWtPath));

            // Failed git operation must NOT add a worktree model
            var countBeforeFail = state.GetAllWorktrees().Count;
            var (failedWt, failedGit) = await state.CreateGitWorktreeAsync(
                project.Id,
                "wt-dup-branch",
                "feat/state-wt",
                createNewBranch: true,
                baseBranch: "main",
                targetPath: Path.Combine(tempRoot, "should-not-exist"),
                purpose: "중복 브랜치 실패 확인",
                workId: SampleWorkspaceSeed.Work1Id);
            Assert.False(failedGit.Succeeded);
            Assert.Null(failedWt);
            Assert.Equal(countBeforeFail, state.GetAllWorktrees().Count);

            // CreateGitBranchAsync with checkout updates root worktree BranchName
            var branchCheckout = await state.CreateGitBranchAsync(
                project.Id,
                "feat/checked-out-branch",
                baseBranch: "main",
                checkoutAfterCreate: true);
            Assert.True(branchCheckout.Succeeded, branchCheckout.Message);
            Assert.Equal("feat/checked-out-branch", await git.GetCurrentBranchAsync(repoDir));
            var rootWt = state.GetAllWorktrees().FirstOrDefault(w =>
                w.ProjectId == project.Id &&
                string.Equals(Path.GetFullPath(w.Path), Path.GetFullPath(repoDir), StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(rootWt);
            Assert.Equal("feat/checked-out-branch", rootWt.BranchName);
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void BotHarnessService_ReadHarnessInfo_AndUpdateBotSync_HandleValidMissingAndCorruptFilesSafely()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pylon-harness-info-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var harnessService = new BotHarnessService(tempRoot);
            var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"), harnessService);

            // 1. Scaffolded bot reads all 4 documents + valid policy
            var harnessDir = Path.Combine(tempRoot, "inspector-bot");
            var bot = state.AddBot(
                "인스펙터봇",
                "백엔드 설계",
                AgentType.Claude,
                "하네스 정보 읽기 테스트",
                activeWorkId: null,
                harnessDir,
                BotRolePreset.Backend,
                scaffoldHarness: true);

            var info = harnessService.ReadHarnessInfo(bot);
            Assert.True(info.FolderExists);
            Assert.Equal(4, info.Documents.Count);
            Assert.All(info.Documents, doc => Assert.True(doc.Exists));
            Assert.NotNull(info.Policy);
            Assert.True(info.Policy.RequireApprovalForCreate);
            Assert.True(info.Policy.RequireApprovalForDelete);
            Assert.True(info.Policy.SilentUpdate);
            Assert.True(info.Policy.AutoReadSoulAndMemory);
            Assert.Null(info.PolicyErrorMessage);

            // 2. Customize bot.json policy -> UpdateBot must sync metadata while preserving custom policy
            var botJsonPath = Path.Combine(harnessDir, BotHarnessService.BotConfigFileName);
            const string customPolicyJson = """
                {
                  "id": "old",
                  "name": "old",
                  "role": "old",
                  "rolePreset": "Custom",
                  "agentType": "claude",
                  "description": "old",
                  "harnessPath": "",
                  "policy": {
                    "requireApprovalForCreate": false,
                    "requireApprovalForDelete": true,
                    "silentUpdate": false,
                    "autoReadSoulAndMemory": true
                  }
                }
                """;
            File.WriteAllText(botJsonPath, customPolicyJson, Encoding.UTF8);

            var updated = state.UpdateBot(bot.Id, new BotUpdateRequest(
                Name: "갱신봇",
                Role: "API 아키텍트",
                AgentType: AgentType.Codex,
                Description: "메타데이터 동기화 확인"));
            Assert.NotNull(updated);

            using (var doc = JsonDocument.Parse(File.ReadAllText(botJsonPath, Encoding.UTF8)))
            {
                Assert.Equal("갱신봇", doc.RootElement.GetProperty("name").GetString());
                Assert.Equal("API 아키텍트", doc.RootElement.GetProperty("role").GetString());
                Assert.Equal("codex", doc.RootElement.GetProperty("agentType").GetString());
            }

            var syncedInfo = harnessService.ReadHarnessInfo(updated);
            Assert.NotNull(syncedInfo.Policy);
            Assert.False(syncedInfo.Policy.RequireApprovalForCreate);
            Assert.True(syncedInfo.Policy.RequireApprovalForDelete);
            Assert.False(syncedInfo.Policy.SilentUpdate);
            Assert.True(syncedInfo.Policy.AutoReadSoulAndMemory);

            // 3. Corrupt bot.json must NOT throw; returns PolicyErrorMessage
            File.WriteAllText(botJsonPath, "{ broken json !!!", Encoding.UTF8);
            var corruptInfo = harnessService.ReadHarnessInfo(updated);
            Assert.True(corruptInfo.FolderExists);
            Assert.Null(corruptInfo.Policy);
            Assert.False(string.IsNullOrWhiteSpace(corruptInfo.PolicyErrorMessage));

            // 4. Non-existent harness folder returns FolderExists=false and no exception
            var missingBot = updated with { HarnessPath = Path.Combine(tempRoot, "does-not-exist") };
            var missingInfo = harnessService.ReadHarnessInfo(missingBot);
            Assert.False(missingInfo.FolderExists);
            Assert.All(missingInfo.Documents, doc => Assert.False(doc.Exists));
            Assert.Null(missingInfo.Policy);
            Assert.False(string.IsNullOrWhiteSpace(missingInfo.PolicyErrorMessage));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task InitializeTempGitRepoAsync(string repoDir)
    {
        await RunGitTestCommandAsync(repoDir, "init", "-b", "main");
        await RunGitTestCommandAsync(repoDir, "config", "user.name", "Pylon Test");
        await RunGitTestCommandAsync(repoDir, "config", "user.email", "test@pylon.local");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# Temp Git Repo\n", Encoding.UTF8);
        await RunGitTestCommandAsync(repoDir, "add", "README.md");
        await RunGitTestCommandAsync(repoDir, "commit", "-m", "initial commit");
    }

    private static async Task RunGitTestCommandAsync(string workingDirectory, params string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start git process in test.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdErr = await stderrTask;
        _ = await stdoutTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({process.ExitCode}): {stdErr}");
        }
    }

    private static void DeleteDirectorySafe(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch
            {
                // Best-effort attribute reset for Windows git object files.
            }
        }

        Directory.Delete(directoryPath, recursive: true);
    }

    private static string StripAnsi(string input)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            input,
            @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
            string.Empty);
    }
}
