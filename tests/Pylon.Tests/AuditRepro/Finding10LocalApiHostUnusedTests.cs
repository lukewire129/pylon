using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Finding 10: LocalApiHostService is unused by the WPF app (ILocalApiInfo is PylonHookPipeService),
/// yet Pylon.Core still references Microsoft.AspNetCore.App to compile the dead host.
/// Expected if fixed: production startup constructs LocalApiHostService, or the unused host and
/// AspNetCore framework reference are removed. This test fails while the GUI wires the pipe instead.
/// </summary>
public sealed class Finding10LocalApiHostUnusedTests
{
    [Fact]
    public void GuiStartup_RegistersLocalApiHostService_NotOnlyTheHookPipe()
    {
        var appXamlCs = FindRepoFile(Path.Combine("src", "Pylon", "App.xaml.cs"));
        var text = File.ReadAllText(appXamlCs);
        Assert.Contains("LocalApiHostService", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GuiLocalApiInfo_ExposesHttpBaseUrl_ForDocumentedApi()
    {
        var state = new WorkspaceStateService(new GitService(), seedData: null);
        using var hooks = new PylonHookPipeService(state, pipeName: "pylon-audit-f10-" + Guid.NewGuid().ToString("N"), publishRuntimeFile: false);
        Assert.StartsWith("http", hooks.BaseUrl, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (File.Exists(Path.Combine(dir.FullName, "Pylon.sln")))
            {
                var fromRoot = Path.Combine(dir.FullName, relative);
                if (File.Exists(fromRoot))
                {
                    return fromRoot;
                }
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}
