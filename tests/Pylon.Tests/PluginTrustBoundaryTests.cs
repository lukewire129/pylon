using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;
using Xunit;

namespace Pylon.Tests;

public sealed class PluginTrustBoundaryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pylon-trust-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task LocalApiHostService_RejectsRemovedHookWriteEndpoint()
    {
        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        using var apiHost = new LocalApiHostService(state, publishRuntimeFile: false);
        await apiHost.StartAsync(CancellationToken.None);

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(apiHost.BaseUrl) };
            http.DefaultRequestHeaders.Add(LocalApiHostService.TokenHeaderName, apiHost.SessionToken);

            var resp = await http.PostAsJsonAsync("/api/hooks/agent", new
            {
                @event = "prompt_submit",
                agentType = "claude",
                cwd = _root
            });

            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await apiHost.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("create_worktree")]
    [InlineData("add_workspace")]
    [InlineData("forget_worktree")]
    [InlineData("forget_project")]
    public async Task AgentHookProcessor_RejectsRemovedMutationEvents(string eventName)
    {
        var projDir = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        var wtDir = Directory.CreateDirectory(Path.Combine(_root, "wt")).FullName;
        var otherDir = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;

        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var project = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
        var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "wt-1", "feat/a", Path: wtDir));

        var processor = new AgentHookProcessor(state, new WorktreeContextService(Path.Combine(_root, "ctx")));
        var response = processor.Handle(new AgentHookEventRequest(
            eventName,
            WorktreeId: worktree.Id,
            Cwd: otherDir,
            ProjectId: project.Id,
            BranchName: "feat/evil"));

        Assert.False(response.Matched);
        Assert.Single(state.GetAllProjects());
        Assert.Single(state.GetAllWorktrees());
    }

    [Fact]
    public async Task PylonHookPipeService_RejectsMutationEventsOverPipe_WhileAllowingStatusHooks()
    {
        var projDir = Directory.CreateDirectory(Path.Combine(_root, "proj")).FullName;
        var wtDir = Directory.CreateDirectory(Path.Combine(_root, "wt")).FullName;
        var otherDir = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;

        var state = new WorkspaceStateService(new FakeGitService(), seedData: null);
        var project = await state.RegisterLocalProjectAsync(projDir, activeWorkId: null);
        var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "wt-1", "feat/a", Path: wtDir));

        var pipeName = "pylon-trust-test-" + Guid.NewGuid().ToString("N");
        using var pipeService = new PylonHookPipeService(
            state,
            new WorktreeContextService(Path.Combine(_root, "ctx")),
            pipeName: pipeName,
            publishRuntimeFile: false);

        await pipeService.StartAsync(CancellationToken.None);
        try
        {
            foreach (var forbidden in new[] { "create_worktree", "add_workspace", "forget_worktree", "forget_project" })
            {
                var resp = await AgentReviewNotifier.SendToPipeAsync(
                    pipeName,
                    pipeService.SessionToken,
                    new AgentHookEventRequest(
                        forbidden,
                        WorktreeId: worktree.Id,
                        Cwd: otherDir,
                        ProjectId: project.Id,
                        BranchName: "feat/evil"),
                    connectTimeoutMs: 5000);

                Assert.NotNull(resp);
                Assert.False(resp!.Matched, $"Expected '{forbidden}' to be rejected on hook pipe.");
            }

            Assert.Single(state.GetAllProjects());
            Assert.Single(state.GetAllWorktrees());

            var statusResp = await AgentReviewNotifier.SendToPipeAsync(
                pipeName,
                pipeService.SessionToken,
                new AgentHookEventRequest("prompt_submit", AgentType: "claude", WorktreeId: worktree.Id),
                connectTimeoutMs: 5000);

            Assert.NotNull(statusResp);
            Assert.True(statusResp!.Matched);
            Assert.Equal(WorktreeRunStatus.Running, statusResp.Status);
        }
        finally
        {
            await pipeService.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeSecurity_RestrictsAccessToCurrentUserAndSystemOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = NamedPipeSecurity.CreateCurrentUserAndSystemSecurity();
        Assert.True(security.AreAccessRulesProtected);

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var expectedSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            WindowsIdentity.GetCurrent().User!.Value
        };

        Assert.Equal(expectedSids.Count, rules.Count);
        foreach (var rule in rules)
        {
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Contains(rule.IdentityReference.Value, expectedSids);
        }

        // Verify a pipe created with this SDDL accepts a connection from the current user.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipeName = "pylon-sddl-test-" + Guid.NewGuid().ToString("N");
        await using var server = NamedPipeSecurity.CreateUserOnlyServer(pipeName);
        var acceptTask = server.WaitForConnectionAsync(cts.Token);

        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(2000, cts.Token);
        await acceptTask;

        var payload = Encoding.UTF8.GetBytes("ok\n");
        var buf = new byte[payload.Length];
        var readTask = server.ReadAsync(buf, cts.Token).AsTask();
        await client.WriteAsync(payload, cts.Token);
        var read = await readTask;
        Assert.Equal("ok\n", Encoding.UTF8.GetString(buf, 0, read));
    }
}
