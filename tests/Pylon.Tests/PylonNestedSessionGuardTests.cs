using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class PylonNestedSessionGuardTests
{
    [Fact]
    public void CheckTuiLaunch_Allows_WhenOutsidePylonSession()
    {
        var result = PylonNestedSessionGuard.CheckTuiLaunch([], _ => null);

        Assert.False(result.IsBlocked);
        Assert.Null(result.Message);
    }

    [Fact]
    public void CheckTuiLaunch_Blocks_WhenPylonSessionEnvIsSet()
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.SessionEnvVar] = "1"
        };

        var result = PylonNestedSessionGuard.CheckTuiLaunch([], k => env.GetValueOrDefault(k));

        Assert.True(result.IsBlocked);
        Assert.Contains(PylonNestedSessionGuard.AllowNestedFlag, result.Message);
        Assert.Contains(PylonNestedSessionGuard.AllowNestedEnvVar, result.Message);
    }

    [Fact]
    public void CheckTuiLaunch_Blocks_AndIncludesTerminalKey_WhenTerminalKeyEnvIsSet()
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.TerminalKeyEnvVar] = "wt:demo-1"
        };

        var result = PylonNestedSessionGuard.CheckTuiLaunch([], k => env.GetValueOrDefault(k));

        Assert.True(result.IsBlocked);
        Assert.Equal("wt:demo-1", result.TerminalKey);
        Assert.Contains("wt:demo-1", result.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("no")]
    public void CheckTuiLaunch_Allows_WhenSessionEnvIsFalsyAndNoTerminalKey(string falsy)
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.SessionEnvVar] = falsy
        };

        var result = PylonNestedSessionGuard.CheckTuiLaunch([], k => env.GetValueOrDefault(k));

        Assert.False(result.IsBlocked);
    }

    [Fact]
    public void CheckTuiLaunch_Allows_WhenAllowNestedFlagIsPassed()
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.SessionEnvVar] = "1",
            [PylonNestedSessionGuard.TerminalKeyEnvVar] = "wt:demo-1"
        };

        var result = PylonNestedSessionGuard.CheckTuiLaunch(["--allow-nested"], k => env.GetValueOrDefault(k));

        Assert.False(result.IsBlocked);
        Assert.Equal("wt:demo-1", result.TerminalKey);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("yes")]
    public void CheckTuiLaunch_Allows_WhenAllowNestedEnvIsTruthy(string truthy)
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.SessionEnvVar] = "1",
            [PylonNestedSessionGuard.AllowNestedEnvVar] = truthy
        };

        var result = PylonNestedSessionGuard.CheckTuiLaunch([], k => env.GetValueOrDefault(k));

        Assert.False(result.IsBlocked);
    }

    [Fact]
    public void IsSelfSessionAttach_MatchesCurrentTerminalKey_CaseInsensitively()
    {
        var env = new Dictionary<string, string?>
        {
            [PylonNestedSessionGuard.TerminalKeyEnvVar] = "wt:Alpha-1"
        };

        Assert.True(PylonNestedSessionGuard.IsSelfSessionAttach("WT:alpha-1", k => env.GetValueOrDefault(k)));
        Assert.False(PylonNestedSessionGuard.IsSelfSessionAttach("wt:beta-2", k => env.GetValueOrDefault(k)));
        Assert.False(PylonNestedSessionGuard.IsSelfSessionAttach("wt:Alpha-1", _ => null));
    }

    [Fact]
    public void StripPylonSessionMarkers_RemovesOnlySessionMarkers()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [PylonNestedSessionGuard.SessionEnvVar] = "1",
            [PylonNestedSessionGuard.TerminalKeyEnvVar] = "wt:demo",
            [PylonNestedSessionGuard.WorktreeIdEnvVar] = "demo",
            [PylonNestedSessionGuard.AllowNestedEnvVar] = "1",
            ["PATH"] = @"C:\Windows\System32"
        };

        PylonNestedSessionGuard.StripPylonSessionMarkers(env);

        Assert.False(env.ContainsKey(PylonNestedSessionGuard.SessionEnvVar));
        Assert.False(env.ContainsKey(PylonNestedSessionGuard.TerminalKeyEnvVar));
        Assert.False(env.ContainsKey(PylonNestedSessionGuard.WorktreeIdEnvVar));
        Assert.False(env.ContainsKey(PylonNestedSessionGuard.AllowNestedEnvVar));
        Assert.Equal(@"C:\Windows\System32", env["PATH"]);
    }
}
