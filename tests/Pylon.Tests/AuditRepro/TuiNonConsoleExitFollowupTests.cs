using System.Diagnostics;
using System.Text;
using Pylon.Cli;

namespace Pylon.Tests.AuditRepro;

/// <summary>
/// Regression tests for PR #63 break-test finding:
/// Redirected stderr message must emit valid UTF-8 Korean text even when the host OS
/// uses a non-UTF-8 OEM/ANSI code page (e.g. Windows OEMCP=437 / ACP=1252).
/// </summary>
public sealed class TuiNonConsoleExitFollowupTests
{
    [Theory]
    [InlineData("tui")]
    [InlineData("--tui")]
    [InlineData("tui --allow-nested")]
    public async Task TuiLaunch_RedirectedStderr_EmitsExactUtf8KoreanMessage(string args)
    {
        var cliAssemblyPath = typeof(PylonTuiApp).Assembly.Location;
        Assert.True(File.Exists(cliAssemblyPath), $"Expected Pylon.Cli assembly at '{cliAssemblyPath}'.");

        var psi = new ProcessStartInfo("dotnet", $"\"{cliAssemblyPath}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment.Remove("PYLON_TERMINAL_KEY");
        psi.Environment.Remove("PYLON_API_URL");
        psi.Environment.Remove("PYLON_SESSION_TOKEN");

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);

        using var stderrMs = new MemoryStream();
        var stdoutTask = proc!.StandardOutput.ReadToEndAsync();
        var stderrCopyTask = proc.StandardError.BaseStream.CopyToAsync(stderrMs);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await proc.WaitForExitAsync(cts.Token);
        await stderrCopyTask;
        _ = await stdoutTask;

        var stderrUtf8 = Encoding.UTF8.GetString(stderrMs.ToArray());

        Assert.Equal(1, proc.ExitCode);
        Assert.Contains("Pylon TUI는 대화형 콘솔(터미널) 환경에서만 실행할 수 있습니다.", stderrUtf8);
        Assert.DoesNotContain("?", stderrUtf8);
        Assert.DoesNotContain("IOException", stderrUtf8, StringComparison.OrdinalIgnoreCase);
    }
}
