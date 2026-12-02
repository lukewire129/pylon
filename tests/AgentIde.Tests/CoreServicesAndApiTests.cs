using System.Net;
using System.Net.Http.Json;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;

namespace AgentIde.Tests;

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

        var bot = state.AddBot("커스텀봇", "리팩토링 전담", AgentType.Codex, "테스트 추가 봇", SampleWorkspaceSeed.Ticket1Id);
        Assert.Contains(state.GetBotsForScope(SampleWorkspaceSeed.Ticket1Id), b => b.Id == bot.Id);

        var tempDir = Path.Combine(Path.GetTempPath(), $"agentide-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var project = await state.RegisterLocalProjectAsync(tempDir, SampleWorkspaceSeed.Ticket1Id);
            Assert.True(project.IsRealPath);
            Assert.Contains(state.GetAllProjects(), p => p.Id == project.Id);
            Assert.Contains(state.GetSidebarProjects(SampleWorkspaceSeed.Ticket1Id), g => g.Project.Id == project.Id);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalApiHostService_BindsLoopbackRandomPort_EnforcesToken_AndHandlesA2A()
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

            var ticketsResp = await http.GetAsync("/api/tickets");
            Assert.Equal(HttpStatusCode.OK, ticketsResp.StatusCode);

            var a2aResp = await http.PostAsJsonAsync("/a2a", new A2ARequestPayload(
                SampleWorkspaceSeed.Ticket1Id,
                "bot-arch",
                "bot-qa",
                "단위 테스트 A2A 핑"));
            Assert.Equal(HttpStatusCode.OK, a2aResp.StatusCode);
            Assert.Contains(state.GetA2AEvents(SampleWorkspaceSeed.Ticket1Id), e => e.Message == "단위 테스트 A2A 핑");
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
            new Dictionary<string, string> { ["AGENTIDE_BOT"] = "bot-smoke" }));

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
        await session.SendCommandAsync("Write-Output \"BOT_RESULT=$env:AGENTIDE_BOT\"");

        var matched = await outputTcs.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Assert.Contains("BOT_RESULT=bot-smoke", matched);
    }

    private static string StripAnsi(string input)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            input,
            @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
            string.Empty);
    }
}
