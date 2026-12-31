using System.Diagnostics;
using Pylon.Cli;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Issue #58: launching TUI with redirected stdout/stdin used to crash with an unhandled
/// IOException ("The handle is invalid") when reading/setting Console.TreatControlCAsInput.
/// Expected: prints a clear message to stderr and exits cleanly without an unhandled exception.
/// </summary>
public sealed class TuiNonConsoleExitTests
{
    [Fact]
    public async Task TuiLaunch_WithRedirectedStdout_ExitsCleanlyWithoutUnhandledIoException()
    {
        var cliAssemblyPath = typeof(PylonTuiApp).Assembly.Location;
        Assert.True(File.Exists(cliAssemblyPath), $"Expected Pylon.Cli assembly at '{cliAssemblyPath}'.");

        var psi = new ProcessStartInfo("dotnet", $"\"{cliAssemblyPath}\" tui")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Ensure nested-session guard does not intercept before PylonTuiApp.RunAsync runs.
        psi.Environment.Remove("PYLON_TERMINAL_KEY");
        psi.Environment.Remove("PYLON_API_URL");
        psi.Environment.Remove("PYLON_SESSION_TOKEN");

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);

        var stdoutTask = proc!.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await proc.WaitForExitAsync(cts.Token);

        var stderr = await stderrTask;
        _ = await stdoutTask;

        Assert.Equal(1, proc.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
        Assert.DoesNotContain("IOException", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Unhandled exception", stderr, StringComparison.OrdinalIgnoreCase);
    }
}
