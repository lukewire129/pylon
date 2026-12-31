using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Issue #53 (Finding 10): unused Kestrel LocalApiHostService and Microsoft.AspNetCore.App
/// framework reference have been removed; GUI relies solely on PylonHookPipeService (pipe://).
/// </summary>
public sealed class Finding10LocalApiHostUnusedTests
{
    [Fact]
    public void UnusedLocalApiHostService_AndAspNetCoreReference_AreRemoved()
    {
        var repoRoot = FindRepoRoot();
        var hostPath = Path.Combine(repoRoot, "src", "Pylon.Core", "Workers", "LocalApiHostService.cs");
        Assert.False(File.Exists(hostPath), "LocalApiHostService.cs should be removed.");

        var csprojPath = Path.Combine(repoRoot, "src", "Pylon.Core", "Pylon.Core.csproj");
        var csprojText = File.ReadAllText(csprojPath);
        Assert.DoesNotContain("Microsoft.AspNetCore.App", csprojText, StringComparison.OrdinalIgnoreCase);

        var coreAssembly = typeof(PylonHookPipeService).Assembly;
        Assert.Null(coreAssembly.GetType("Pylon.Core.Workers.LocalApiHostService"));
    }

    [Fact]
    public void HookPipeService_UsesPipeScheme_NotHttp()
    {
        var state = new WorkspaceStateService(new GitService(), seedData: null);
        using var hooks = new PylonHookPipeService(state, pipeName: "pylon-audit-f10-" + Guid.NewGuid().ToString("N"), publishRuntimeFile: false);
        Assert.StartsWith("pipe://", hooks.BaseUrl, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Pylon.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Pylon.sln not found.");
    }
}
