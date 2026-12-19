using Pylon.Core.Domain;
using Pylon.Core.Plugins.AgentStart;
using Pylon.Core.Plugins.InstructionHealth;

namespace Pylon.Tests;

public sealed class AgentStartCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-cli-detect-" + Guid.NewGuid().ToString("N"));

    public AgentStartCliTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void SupportedAgents_AreClaudeAndCodexOnly()
    {
        Assert.Equal([AgentType.Claude, AgentType.Codex], AgentStartCli.SupportedAgents);
        Assert.False(AgentStartCli.IsInstalled(AgentType.Agy, _root));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Grok, _root));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Copilot, _root));
    }

    [Theory]
    [InlineData(AgentType.Claude, "claude")]
    [InlineData(AgentType.Codex, "codex")]
    public void WindowsShim_CountsAsInstalled(AgentType agent, string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(_root, command), "#!/bin/sh\n");
            Assert.True(AgentStartCli.IsInstalled(agent, _root));
            return;
        }

        File.WriteAllText(Path.Combine(_root, command + ".cmd"), "@echo off\n");
        Assert.True(AgentStartCli.IsInstalled(agent, _root));
        Assert.True(AgentStartCli.IsInstalled(agent, Quote(_root)));
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".bat")]
    [InlineData(".ps1")]
    public void OtherWindowsExecutableExtensions_CountAsInstalled(string extension)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(Path.Combine(_root, "claude" + extension), "stub");
        Assert.True(AgentStartCli.IsInstalled(AgentType.Claude, _root));
    }

    [Fact]
    public void ExtensionlessUnixBinary_CountsAsInstalled()
    {
        File.WriteAllText(Path.Combine(_root, "codex"), "stub");
        Assert.True(AgentStartCli.IsInstalled(AgentType.Codex, _root));
    }

    [Fact]
    public void MissingCli_IsNotInstalled()
    {
        Assert.False(AgentStartCli.IsInstalled(AgentType.Claude, _root));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Codex, _root));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Claude, string.Empty));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Claude, "   "));
    }

    [Fact]
    public void UnrelatedCommands_DoNotCountAsClaudeOrCodex()
    {
        File.WriteAllText(Path.Combine(_root, OperatingSystem.IsWindows() ? "agy.cmd" : "agy"), "stub");
        File.WriteAllText(Path.Combine(_root, OperatingSystem.IsWindows() ? "grok.exe" : "grok"), "stub");
        File.WriteAllText(Path.Combine(_root, OperatingSystem.IsWindows() ? "claude-helper.cmd" : "claude-helper"), "stub");

        Assert.False(AgentStartCli.IsInstalled(AgentType.Claude, _root));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Codex, _root));
    }

    [Fact]
    public void MalformedPathEntries_AreIgnored()
    {
        var shim = OperatingSystem.IsWindows() ? "claude.cmd" : "claude";
        File.WriteAllText(Path.Combine(_root, shim), "stub");
        var path = string.Join(Path.PathSeparator, "<>|invalid", "\"", _root, "also:bad?");

        Assert.True(AgentStartCli.IsInstalled(AgentType.Claude, path));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Codex, path));
    }

    [Fact]
    public void LaterPathEntry_IsFoundAfterAnEmptyDirectory()
    {
        var empty = Path.Combine(_root, "empty");
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "codex.cmd" : "codex"), "stub");

        var path = string.Join(Path.PathSeparator, empty, bin);
        Assert.True(AgentStartCli.IsInstalled(AgentType.Codex, path));
        Assert.False(AgentStartCli.IsInstalled(AgentType.Claude, path));
    }

    [Fact]
    public void InstalledAgents_KeepsSupportedOrder_AndHonorsTheDetector()
    {
        var onlyCodex = AgentStartCli.InstalledAgents(agent => agent == AgentType.Codex);
        Assert.Equal([AgentType.Codex], onlyCodex);

        var both = AgentStartCli.InstalledAgents(_ => true);
        Assert.Equal([AgentType.Claude, AgentType.Codex], both);

        Assert.Empty(AgentStartCli.InstalledAgents(_ => false));
    }

    [Fact]
    public void InstructionHealthLooksInstalled_UsesTheSameDetector()
    {
        // LooksInstalled is the production hook for the instruction-health card, so it has to
        // agree with the detector the repository-notifications start uses.
        foreach (var agent in new[] { AgentType.Claude, AgentType.Codex, AgentType.Agy, AgentType.Grok })
        {
            Assert.Equal(AgentStartCli.IsInstalled(agent), InstructionHealthStart.LooksInstalled(agent));
        }
    }

    private static string Quote(string path) => "\"" + path + "\"";
}
