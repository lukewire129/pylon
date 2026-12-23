using Pylon.Core.Domain;

namespace Pylon.Tests;

public class WorkspacePathTests
{
    [Theory]
    [InlineData(@"C:\repo\", @"C:\repo")]
    [InlineData(@"C:/repo/src", @"C:\repo\src")]
    [InlineData(@"  c:\Repo  ", @"c:\Repo")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:", @"C:\")]
    [InlineData("", "")]
    public void Normalize_gives_one_form(string input, string expected) =>
        Assert.Equal(expected, WorkspacePath.Normalize(input));

    [Fact]
    public void Invalid_path_is_compared_as_written_instead_of_throwing() =>
        Assert.True(WorkspacePath.IsSame("bad|path", "bad|path"));

    [Theory]
    [InlineData(@"C:\repo", @"C:\repo", true)]
    [InlineData(@"C:\REPO\src\", @"C:\repo", true)]
    [InlineData(@"C:\repo2", @"C:\repo", false)]          // a sibling folder that only shares the prefix
    [InlineData(@"C:\EdgeManagerWeb\x", @"C:\EdgeManager", false)]
    [InlineData(@"C:\anything", @"C:\", true)]            // drive root
    [InlineData(@"C:\repo", "", false)]
    public void IsSameOrUnder_checks_whole_folder_names(string path, string root, bool expected) =>
        Assert.Equal(expected, WorkspacePath.IsSameOrUnder(path, root));

    [Fact]
    public void Session_keys_are_the_same_for_the_app_and_the_tui()
    {
        Assert.Equal(@"pwsh:c:\repo", TerminalSessionKey.ForFolder(@"C:/Repo/"));
        Assert.Equal("wt-resume:wt-1", TerminalSessionKey.ForWorktree("wt-1"));
        Assert.True(TerminalSessionKey.TryGetWorktreeId("wt-resume:wt-1", out var id));
        Assert.Equal("wt-1", id);
        Assert.False(TerminalSessionKey.TryGetWorktreeId(@"pwsh:c:\repo", out _));
        var auto = TerminalSessionKey.ForAutomation(@"C:\Repo", "daily-brief", "ab12cd34");
        Assert.StartsWith(@"pwsh:c:\repo:auto:daily-brief:", auto);
        Assert.True(TerminalSessionKey.IsAutomation(auto));
        Assert.True(TerminalSessionKey.TryGetAutomationName(auto, out var autoName));
        Assert.Equal("daily-brief", autoName);
        Assert.Equal(@"pwsh:c:\repo", TerminalSessionKey.BaseKey(auto));
        Assert.False(TerminalSessionKey.IsAutomation(@"pwsh:c:\repo"));
    }
}
