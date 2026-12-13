using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class EnvironmentPathTests
{
    [Fact]
    public void Merge_AddsRegistryEntriesMissingFromStaleProcessPath_WithoutDuplicates()
    {
        var machine = @"C:\Windows\system32;C:\Windows";
        var user = @"C:\Users\me\AppData\Local\Programs\Pylon\cli;C:\Users\me\.local\bin\";
        var staleProcess = @"C:\Windows\system32;C:\dev\extra;C:\Users\me\.local\bin";

        var merged = EnvironmentPath.Merge(machine, user, staleProcess).Split(';');

        Assert.Contains(@"C:\Users\me\AppData\Local\Programs\Pylon\cli", merged);
        Assert.Contains(@"C:\dev\extra", merged);
        Assert.Single(merged, e => e.TrimEnd('\\').Equals(@"C:\Users\me\.local\bin", StringComparison.OrdinalIgnoreCase));
        Assert.Single(merged, e => e.Equals(@"C:\Windows\system32", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HookScript_SkipsSessionsNotLaunchedFromPylon()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-hook-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var installer = new PylonPluginInstallerService(root, Path.Combine(root, "hooks"));
            installer.EnsureHookScript();
            var script = File.ReadAllText(installer.HookScriptPath);

            Assert.Contains("$launchedByPylon", script);
            Assert.Contains("PYLON_SESSION", script);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
