using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 6: bot harness tells agents to GET $PYLON_API_URL/api/projects, but the GUI registers
/// PylonHookPipeService as ILocalApiInfo whose BaseUrl is pipe://pylon-hooks. There is no HTTP server.
/// Expected if fixed: either the harness stops instructing HTTP GET against PYLON_API_URL, or the
/// GUI BaseUrl is an http:// loopback URL that actually serves /api/projects.
/// </summary>
public sealed class Finding06BotHarnessHttpApiTests
{
    [Fact]
    public void OrchestratorGuide_DoesNotTellAgentsToHttpGet_WhenGuiBaseUrlIsPipe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pylon-audit-f6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bot = new BotModel("chief", "Chief", "orchestrator", AgentType.Claude, "", BotStatus.Idle, "", HarnessPath: dir, IsChief: true);
            var harness = new BotHarnessService();
            harness.ScaffoldHarness(bot);
            harness.SyncOrchestratorInstructions(bot, []);

            var guide = File.ReadAllText(Path.Combine(dir, BotHarnessService.ClaudeFileName));
            var agents = File.ReadAllText(Path.Combine(dir, BotHarnessService.AgentsFileName));
            var instructsHttpGet =
                guide.Contains("GET $env:PYLON_API_URL/api/projects", StringComparison.OrdinalIgnoreCase) ||
                guide.Contains("/api/projects", StringComparison.OrdinalIgnoreCase) ||
                agents.Contains("/api/projects", StringComparison.OrdinalIgnoreCase);

            var state = new WorkspaceStateService(new GitService(), seedData: null);
            using var hooks = new PylonHookPipeService(state, pipeName: "pylon-audit-f6-" + Guid.NewGuid().ToString("N"), publishRuntimeFile: false);
            var guiBaseUrl = hooks.BaseUrl;
            var guiIsHttp = guiBaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            guiBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            Assert.False(
                instructsHttpGet && !guiIsHttp,
                $"Finding 6: harness instructs HTTP API use but GUI BaseUrl is '{guiBaseUrl}'. guideContainsApi={instructsHttpGet}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
