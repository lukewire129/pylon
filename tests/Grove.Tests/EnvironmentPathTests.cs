using Grove.Core.Core.Services;

namespace Grove.Tests;

public sealed class EnvironmentPathTests
{
    [Fact]
    public void Merge_AddsRegistryEntriesMissingFromStaleProcessPath_WithoutDuplicates()
    {
        var machine = @"C:\Windows\system32;C:\Windows";
        var user = @"C:\Users\me\AppData\Local\Programs\Grove\cli;C:\Users\me\.local\bin\";
        var staleProcess = @"C:\Windows\system32;C:\dev\extra;C:\Users\me\.local\bin";

        var merged = EnvironmentPath.Merge(machine, user, staleProcess).Split(';');

        Assert.Contains(@"C:\Users\me\AppData\Local\Programs\Grove\cli", merged);
        Assert.Contains(@"C:\dev\extra", merged);
        Assert.Single(merged, e => e.TrimEnd('\\').Equals(@"C:\Users\me\.local\bin", StringComparison.OrdinalIgnoreCase));
        Assert.Single(merged, e => e.Equals(@"C:\Windows\system32", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HookScript_SkipsSessionsNotLaunchedFromGrove()
    {
        var root = Path.Combine(Path.GetTempPath(), "grove-hook-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var installer = new GrovePluginInstallerService(root, Path.Combine(root, "hooks"));
            installer.EnsureHookScript();
            var script = File.ReadAllText(installer.HookScriptPath);

            Assert.Contains("$launchedByGrove", script);
            Assert.Contains("GROVE_SESSION", script);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
