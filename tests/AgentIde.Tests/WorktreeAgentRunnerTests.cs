using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Features.Workspace;
using AgentIde.Core.ViewModels.Features.Inspector;
using AgentIde.Core.ViewModels.Shell;

namespace AgentIde.Tests;

public sealed class WorktreeAgentRunnerTests
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed class FakeProcessFactory : IWorktreeAgentProcessFactory
    {
        public List<WorktreeAgentProcessSpec> Specs { get; } = [];
        public Func<WorktreeAgentProcessSpec, Action<string, bool>, CancellationToken, Task<WorktreeAgentProcessResult>> Handler { get; set; } =
            (_, _, _) => Task.FromResult(new WorktreeAgentProcessResult(0));

        public Task<WorktreeAgentProcessResult> RunAsync(
            WorktreeAgentProcessSpec spec,
            Action<string, bool> onOutputLine,
            CancellationToken cancellationToken)
        {
            lock (Specs)
            {
                Specs.Add(spec);
            }

            return Handler(spec, onOutputLine, cancellationToken);
        }
    }

    private static WorktreeModel CreateWorktree(WorkspaceStateService state, string name = "wt-run")
    {
        return state.AddWorktree(new WorktreeCreateRequest(
            ProjectId: "proj-checkout",
            Name: name,
            BranchName: $"feat/{name}",
            TicketId: SampleWorkspaceSeed.Ticket1Id,
            Path: Path.GetTempPath()));
    }

    [Fact]
    public void BuildHeadlessCommand_MapsAgentTypesAndResume()
    {
        var (claudeExe, claudeArgs) = AgentTypeMetadata.BuildHeadlessCommand(AgentType.Claude, "  hello  ");
        Assert.Equal("claude", claudeExe);
        Assert.Equal("-p", claudeArgs[0]);
        Assert.Equal("hello", claudeArgs[1]);

        var (_, claudeResume) = AgentTypeMetadata.BuildHeadlessCommand(AgentType.Claude, "go", "sess-123456");
        Assert.Equal(["--resume", "sess-123456", "-p", "go"], claudeResume.Take(4));

        var (codexExe, codexArgs) = AgentTypeMetadata.BuildHeadlessCommand(AgentType.Codex, "task");
        Assert.Equal("codex", codexExe);
        Assert.Equal(["exec", "task"], codexArgs.Take(2));

        Assert.Equal("claude --resume sess-abcdef", AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, "sess-abcdef"));
        Assert.Equal("claude --continue", AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, null));
    }

    [Fact]
    public void OutputParser_CapturesSessionIdAndFinalResultFromStreamJson()
    {
        var parser = new AgentRunOutputParser();
        parser.IngestLine("{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"abc12345-session\"}", isError: false);
        parser.IngestLine("{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"정리된 최종 요약\",\"session_id\":\"abc12345-session\"}", isError: false);

        Assert.Equal("abc12345-session", parser.SessionId);
        Assert.Contains("정리된 최종 요약", parser.BuildSummary());
    }

    [Fact]
    public void OutputParser_FallsBackToPlainTextAndStderr()
    {
        var parser = new AgentRunOutputParser();
        parser.IngestLine("plain line one", isError: false);
        parser.IngestLine("session id: plain-sess-9999", isError: false);
        Assert.Equal("plain-sess-9999", parser.SessionId);
        Assert.Contains("plain line one", parser.BuildSummary());

        var failing = new AgentRunOutputParser();
        failing.IngestLine("boom happened", isError: true);
        Assert.Contains("boom happened", failing.BuildSummary(failed: true));
    }

    [Fact]
    public async Task Runner_RunsHeadless_PersistsStatusSessionIdAndSummary()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var wt = CreateWorktree(state);
        var factory = new FakeProcessFactory
        {
            Handler = (_, onLine, _) =>
            {
                onLine("{\"type\":\"system\",\"session_id\":\"sess-run-0001\"}", false);
                onLine("{\"type\":\"result\",\"result\":\"작업 완료 요약\",\"session_id\":\"sess-run-0001\"}", false);
                return Task.FromResult(new WorktreeAgentProcessResult(0));
            }
        };

        using var runner = new WorktreeAgentRunner(state, factory);
        var start = runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "claude", Prompt: "리팩토링 해줘"));
        Assert.True(start.Succeeded, start.Message);

        await runner.WaitForRunAsync(wt.Id).WaitAsync(TimeSpan.FromSeconds(10));

        var done = state.GetWorktree(wt.Id)!;
        Assert.Equal(WorktreeRunStatus.Completed, done.RunStatus);
        Assert.Equal(AgentType.Claude, done.RunAgentType);
        Assert.Equal("sess-run-0001", done.RunSessionId);
        Assert.Contains("작업 완료 요약", done.RunSummary);
        Assert.Equal("리팩토링 해줘", done.RunPrompt);
        Assert.NotNull(done.RunStartedAt);
        Assert.NotNull(done.RunCompletedAt);
        Assert.Equal(0, done.RunExitCode);
        Assert.False(runner.IsRunning(wt.Id));

        var spec = Assert.Single(factory.Specs);
        Assert.Equal("claude", spec.Executable);
        Assert.Contains("-p", spec.Arguments);
        Assert.Equal(wt.Id, spec.WorktreeId);
    }

    [Fact]
    public async Task Runner_MarksFailedOnNonZeroExit_AndSupportsResumeSessionId()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var wt = CreateWorktree(state);
        var factory = new FakeProcessFactory
        {
            Handler = (_, onLine, _) =>
            {
                onLine("compile error somewhere", true);
                return Task.FromResult(new WorktreeAgentProcessResult(2));
            }
        };

        using var runner = new WorktreeAgentRunner(state, factory);
        Assert.True(runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "codex", Prompt: "fix")).Succeeded);
        await runner.WaitForRunAsync(wt.Id).WaitAsync(TimeSpan.FromSeconds(10));

        var failed = state.GetWorktree(wt.Id)!;
        Assert.Equal(WorktreeRunStatus.Failed, failed.RunStatus);
        Assert.Equal(2, failed.RunExitCode);
        Assert.Contains("compile error", failed.RunSummary);
        Assert.Equal(AgentType.Codex, failed.RunAgentType);

        Assert.True(runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "claude", Prompt: "again", ResumeSessionId: "sess-prev-0001")).Succeeded);
        await runner.WaitForRunAsync(wt.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("--resume", factory.Specs.Last().Arguments);
        Assert.Contains("sess-prev-0001", factory.Specs.Last().Arguments);
    }

    [Fact]
    public async Task Runner_RejectsDuplicateRun_Cancels_AndValidatesInput()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var wt = CreateWorktree(state);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeProcessFactory
        {
            Handler = async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new WorktreeAgentProcessResult(0);
            }
        };

        using var runner = new WorktreeAgentRunner(state, factory);
        Assert.False(runner.StartRun(wt.Id, new WorktreeRunRequest(Prompt: " ")).Succeeded);
        Assert.True(runner.StartRun("missing", new WorktreeRunRequest(Prompt: "x")).IsNotFound);
        Assert.False(runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "nope", Prompt: "x")).Succeeded);

        Assert.True(runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "claude", Prompt: "long")).Succeeded);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runner.IsRunning(wt.Id));
        Assert.Equal(WorktreeRunStatus.Running, state.GetWorktree(wt.Id)!.RunStatus);

        var dup = runner.StartRun(wt.Id, new WorktreeRunRequest(Agent: "claude", Prompt: "second"));
        Assert.False(dup.Succeeded);
        Assert.True(dup.IsConflict);

        runner.CancelAllRuns();
        await runner.WaitForRunAsync(wt.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(runner.IsRunning(wt.Id));
        Assert.NotEqual(WorktreeRunStatus.Running, state.GetWorktree(wt.Id)!.RunStatus);
    }

    [Fact]
    public void RunState_PersistsAcrossRestart_AndRunningIsNotLeftStale()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-run-state-{Guid.NewGuid():N}");
        var statePath = Path.Combine(tempRoot, "state.json");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var harness = new BotHarnessService(Path.Combine(tempRoot, "bots"));
            var store = new JsonAppStateStore(statePath);
            var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create(tempRoot), harness, store);
            var wt = CreateWorktree(state);
            var now = DateTimeOffset.Now;
            state.UpdateWorktreeRunState(
                wt.Id,
                WorktreeRunStatus.Completed,
                runAgentType: AgentType.Claude,
                runSessionId: "sess-persist-01",
                runPrompt: "p",
                runSummary: "저장된 요약",
                runStartedAt: now,
                runCompletedAt: now,
                runExitCode: 0);
            state.PersistState(new AppUiState(AppThemeMode.Dark, null, true, [], null));

            var reloaded = new WorkspaceStateService(new GitService(), seedData: null, harness, new JsonAppStateStore(statePath));
            var restored = reloaded.GetWorktree(wt.Id)!;
            Assert.Equal(WorktreeRunStatus.Completed, restored.RunStatus);
            Assert.Equal("sess-persist-01", restored.RunSessionId);
            Assert.Equal("저장된 요약", restored.RunSummary);
            Assert.Equal(AgentType.Claude, restored.RunAgentType);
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
    public async Task KestrelRunEndpoint_StartsHeadlessRun_AndTicketGraphExposesRunSummary()
    {
        var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
        var wt = CreateWorktree(state);
        var factory = new FakeProcessFactory
        {
            Handler = (_, onLine, _) =>
            {
                onLine("{\"type\":\"result\",\"result\":\"API 실행 요약\",\"session_id\":\"sess-api-00001\"}", false);
                return Task.FromResult(new WorktreeAgentProcessResult(0));
            }
        };

        using var runner = new WorktreeAgentRunner(state, factory);
        var apiHost = new LocalApiHostService(state, runner);
        using var cts = new CancellationTokenSource();
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        apiHost.Ready += (_, _) => readyTcs.TrySetResult();
        await apiHost.StartAsync(cts.Token);
        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
            http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);

            var bad = await http.PostAsJsonAsync($"/api/worktrees/{wt.Id}/run", new WorktreeRunRequest(Agent: "claude", Prompt: ""), ApiJsonOptions);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

            var missing = await http.PostAsJsonAsync("/api/worktrees/nope/run", new WorktreeRunRequest(Agent: "claude", Prompt: "x"), ApiJsonOptions);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            var ok = await http.PostAsJsonAsync($"/api/worktrees/{wt.Id}/run", new WorktreeRunRequest(Agent: "claude", Prompt: "요약해줘"), ApiJsonOptions);
            Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);

            await runner.WaitForRunAsync(wt.Id).WaitAsync(TimeSpan.FromSeconds(10));

            var fetched = await http.GetFromJsonAsync<WorktreeModel>($"/api/worktrees/{wt.Id}", ApiJsonOptions);
            Assert.NotNull(fetched);
            Assert.Equal(WorktreeRunStatus.Completed, fetched.RunStatus);
            Assert.Equal("sess-api-00001", fetched.RunSessionId);

            var snapshot = state.BuildTicketGraph(SampleWorkspaceSeed.Ticket1Id)!;
            var node = snapshot.Nodes.First(n => n.WorktreeId == wt.Id);
            Assert.Equal("sess-api-00001", node.RunSessionId);
            Assert.Contains("API 실행 요약", node.RunSummary);
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ShellResumeWorktreeInTerminal_OpensConPtyTabWithSavedSessionId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentide-resume-{Guid.NewGuid():N}");
        var wtDir = Path.Combine(tempRoot, "wt");
        Directory.CreateDirectory(wtDir);

        try
        {
            var state = new WorkspaceStateService(new GitService(), SampleWorkspaceSeed.Create("C:\\nonexistent"));
            var wt = state.AddWorktree(new WorktreeCreateRequest(
                ProjectId: "proj-checkout",
                Name: "wt-resume",
                BranchName: "feat/resume",
                TicketId: SampleWorkspaceSeed.Ticket1Id,
                Path: wtDir));
            state.UpdateWorktreeRunState(
                wt.Id,
                WorktreeRunStatus.Completed,
                runAgentType: AgentType.Claude,
                runSessionId: "sess-resume-0001",
                runPrompt: "p",
                runSummary: "s",
                runStartedAt: DateTimeOffset.Now,
                runCompletedAt: DateTimeOffset.Now,
                runExitCode: 0);

            var sessionFactory = new FakePowerShellSessionFactory();
            var dispatcher = new ImmediateUiDispatcher();
            var apiInfo = new FakeLocalApiInfo();
            var git = new FakeGitService();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: git);
            var workspace = new WorkspaceTabsViewModel(sessionFactory, dispatcher, new MarkdownRenderService(), apiInfo);
            var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
            var shell = new MainShellViewModel(state, apiInfo, dispatcher, sidebar, workspace, inspector);

            await shell.InitializeAsync(SampleWorkspaceSeed.Ticket1Id);
            shell.ResumeWorktreeInTerminal(wt.Id);

            var tab = Assert.IsType<TerminalTabViewModel>(workspace.ActiveTab);
            Assert.Equal($"wt-resume:{wt.Id}", tab.TabKey);
            Assert.Equal(wtDir, tab.WorkingDirectory);
            Assert.Equal("claude --resume sess-resume-0001", tab.AgentLaunchCommand);
            Assert.Equal("sess-resume-0001", sessionFactory.CreatedSessions.Last().Options.EnvironmentVariables["AGENTIDE_SESSION_ID"]);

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
}
