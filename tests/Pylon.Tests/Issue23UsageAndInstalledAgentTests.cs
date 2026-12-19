using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class Issue23UsageAndInstalledAgentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-issue23-" + Guid.NewGuid().ToString("N"));

    public Issue23UsageAndInstalledAgentTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public void FreshInstall_UsageDisplayDefaultsOff_AndCanBeEnabledInSettings()
    {
        var storePath = Path.Combine(_root, "fresh-state.json");
        var (shell, _) = CreateShell(storePath);

        Assert.False(shell.QuotaAgentOptions.Count == 0);
        Assert.All(shell.QuotaAgentOptions, option => Assert.False(option.IsEnabled));
        Assert.Empty(shell.InstalledAgentQuotas);

        shell.SetQuotaAgentEnabled(AgentType.Claude, isEnabled: true);

        Assert.True(shell.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Claude).IsEnabled);
        Assert.All(
            shell.QuotaAgentOptions.Where(o => o.AgentType != AgentType.Claude),
            option => Assert.False(option.IsEnabled));

        var reloaded = ReloadShell(storePath);
        Assert.True(reloaded.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Claude).IsEnabled);
        Assert.All(
            reloaded.QuotaAgentOptions.Where(o => o.AgentType != AgentType.Claude),
            option => Assert.False(option.IsEnabled));
    }

    [Fact]
    public void ExistingSettings_WithoutDisabledQuotaAgents_KeepUsageDisplayOn()
    {
        var storePath = Path.Combine(_root, "legacy-state.json");
        WriteLegacyState(storePath, disabledQuotaAgentsJson: null);

        var (shell, state) = CreateShell(storePath, seedData: null);

        Assert.True(state.HasLoadedPersistedState);
        Assert.All(shell.QuotaAgentOptions, option => Assert.True(option.IsEnabled));
    }

    [Fact]
    public void ExistingSettings_PreserveSavedDisabledQuotaAgents()
    {
        var storePath = Path.Combine(_root, "saved-state.json");
        WriteLegacyState(storePath, disabledQuotaAgentsJson: """["codex","agy"]""");

        var (shell, _) = CreateShell(storePath, seedData: null);

        Assert.True(shell.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Claude).IsEnabled);
        Assert.False(shell.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Codex).IsEnabled);
        Assert.False(shell.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Agy).IsEnabled);
        Assert.True(shell.QuotaAgentOptions.Single(o => o.AgentType == AgentType.Grok).IsEnabled);
    }

    [Fact]
    public void AgentCliLocator_IgnoresLeftoverConfigFolders_AndFindsWindowsShims()
    {
        var profile = Path.Combine(_root, "profile");
        var pathDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(Path.Combine(profile, ".claude"));
        Directory.CreateDirectory(Path.Combine(profile, ".codex"));
        Directory.CreateDirectory(pathDir);

        var search = new AgentCliSearch(
            PathEnv: pathDir,
            UserProfile: profile,
            LocalAppData: Path.Combine(_root, "local"),
            AppData: Path.Combine(_root, "roaming"));

        Assert.False(AgentCliLocator.IsInstalled("claude", search));
        Assert.False(AgentCliLocator.IsInstalled("codex", search));

        File.WriteAllText(Path.Combine(pathDir, "claude.cmd"), "@echo off\r\n");
        File.WriteAllText(Path.Combine(pathDir, "codex.exe"), "fake");
        File.WriteAllText(Path.Combine(pathDir, "agy.bat"), "@echo off\r\n");
        File.WriteAllText(Path.Combine(pathDir, "opencode.ps1"), "# shim\r\n");

        Assert.True(AgentCliLocator.IsInstalled("claude", search));
        Assert.True(AgentCliLocator.IsInstalled("codex", search));
        Assert.True(AgentCliLocator.IsInstalled("agy", search));
        Assert.True(AgentCliLocator.IsInstalled("opencode", search));
        Assert.False(AgentCliLocator.IsInstalled("grok", search));
        Assert.Equal(
            ["claude", "codex", "agy", "opencode"],
            AgentCliLocator.ListInstalled(search: search));
    }

    [Fact]
    public void AgentCliLocator_FindsDefaultInstallFoldersOutsidePath()
    {
        var profile = Path.Combine(_root, "profile-default");
        var localAppData = Path.Combine(_root, "local-default");
        Directory.CreateDirectory(Path.Combine(profile, ".grok", "bin"));
        Directory.CreateDirectory(Path.Combine(localAppData, "agy", "bin"));
        File.WriteAllText(Path.Combine(profile, ".grok", "bin", "grok.exe"), "fake");
        File.WriteAllText(Path.Combine(localAppData, "agy", "bin", "agy.exe"), "fake");

        var search = new AgentCliSearch(
            PathEnv: Path.Combine(_root, "empty-path"),
            UserProfile: profile,
            LocalAppData: localAppData,
            AppData: Path.Combine(_root, "roaming-default"));
        Directory.CreateDirectory(search.PathEnv!);

        Assert.True(AgentCliLocator.IsInstalled("grok", search));
        Assert.True(AgentCliLocator.IsInstalled("agy", search));
        Assert.False(AgentCliLocator.IsInstalled("claude", search));
    }

    [Fact]
    public void SkillsMcpHooksAndScratch_ShowOnlyInstalledAgents()
    {
        var home = Path.Combine(_root, "ext-home");
        WriteSkill(home, ".claude", "claude-skill");
        WriteSkill(home, ".codex", "codex-skill");
        WriteSkill(home, ".agents", "shared-skill");
        File.WriteAllText(Path.Combine(home, ".claude.json"), """
            { "mcpServers": { "claude-mcp": { "command": "npx" } } }
            """);
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        File.WriteAllText(Path.Combine(home, ".codex", "config.toml"), """
            [mcp_servers.codex-mcp]
            command = "npx"
            """);

        var installer = new PylonPluginInstallerService(home);
        var (shell, _) = CreateShell(
            storePath: null,
            pluginInstaller: installer,
            extensions: new AgentExtensionsService(home));
        shell.IsCliInstalled = name => name is "claude";

        shell.OpenSettings();

        Assert.Contains(shell.GlobalSkills, s => s.Agent == "claude" && s.Name == "claude-skill");
        Assert.Contains(shell.GlobalSkills, s => s.Agent == "shared" && s.Name == "shared-skill");
        Assert.DoesNotContain(shell.GlobalSkills, s => s.Agent == "codex");
        Assert.DoesNotContain(shell.SkillFilterTabs, t => t.Key == "codex");
        Assert.Contains(shell.SkillFilterTabs, t => t.Key == "claude");

        Assert.Contains(shell.GlobalMcpServers, s => s.Agent == "claude" && s.Name == "claude-mcp");
        Assert.DoesNotContain(shell.GlobalMcpServers, s => s.Agent == "codex");
        Assert.DoesNotContain(shell.McpFilterTabs, t => t.Key == "codex");

        Assert.Equal(["claude"], shell.PluginStatuses.Select(s => s.Target).ToArray());
        Assert.DoesNotContain(shell.PluginStatuses, s => s.Target is "codex" or "agy");

        var scratchChoices = shell.ListScratchAgentChoices().Select(o => o.Key).ToArray();
        Assert.Contains("claude", scratchChoices);
        Assert.Contains("shell", scratchChoices);
        Assert.DoesNotContain("codex", scratchChoices);
        Assert.DoesNotContain("agy", scratchChoices);
        Assert.DoesNotContain("grok", scratchChoices);
        Assert.DoesNotContain(shell.VisibleDefaultAgentOptions, o => o.Key is "codex" or "agy" or "grok");
    }

    [Fact]
    public void ZeroInstalledAgents_HidesSkillsMcpAndHooks_AndLeavesScratchShell()
    {
        var home = Path.Combine(_root, "empty-home");
        WriteSkill(home, ".claude", "claude-skill");
        var (shell, _) = CreateShell(
            storePath: null,
            pluginInstaller: new PylonPluginInstallerService(home),
            extensions: new AgentExtensionsService(home));
        shell.IsCliInstalled = _ => false;

        shell.OpenSettings();

        Assert.Empty(shell.GlobalSkills);
        Assert.Empty(shell.GlobalMcpServers);
        Assert.Empty(shell.PluginStatuses);
        Assert.False(shell.HasPluginStatuses);
        Assert.Equal(["shell"], shell.ListScratchAgentChoices().Select(o => o.Key).ToArray());
        Assert.Contains("설치된 에이전트 CLI가 없어", shell.GlobalSkillsEmptyText);
    }

    private (MainShellViewModel Shell, WorkspaceStateService State) CreateShell(
        string? storePath,
        SeedData? seedData = null,
        IPylonPluginInstallerService? pluginInstaller = null,
        IAgentExtensionsService? extensions = null)
    {
        var git = new FakeGitService();
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var bots = Path.Combine(_root, "bots-" + Guid.NewGuid().ToString("N"));
        var state = new WorkspaceStateService(
            git,
            seedData,
            new BotHarnessService(bots),
            storePath is null ? null : new JsonAppStateStore(storePath));
        var sessions = new FakePowerShellSessionFactory();
        var quota = new AgentQuotaService(cliInstalledDetector: _ => true);
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService(), new BotHarnessService(bots), git),
            new WorkspaceTabsViewModel(sessions, dispatcher, new MarkdownRenderService(), api, new FileSystemService()),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()),
            gitService: git,
            pluginInstaller: pluginInstaller,
            agentQuotaService: quota,
            agentExtensionsService: extensions);
        return (shell, state);
    }

    private MainShellViewModel ReloadShell(string storePath)
    {
        var (shell, _) = CreateShell(storePath, seedData: null);
        return shell;
    }

    private static void WriteSkill(string home, string agentFolder, string skillName)
    {
        var dir = Path.Combine(home, agentFolder, "skills", skillName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {skillName}\ndescription: test\n---\n");
    }

    private static void WriteLegacyState(string path, string? disabledQuotaAgentsJson)
    {
        var disabledLine = disabledQuotaAgentsJson is null
            ? string.Empty
            : $"""
                  ,"disabledQuotaAgents": {disabledQuotaAgentsJson}
              """;
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": 6,
              "savedAt": "2026-12-01T00:00:00+00:00",
              "bots": [],
              "projectGroups": [],
              "projects": [],
              "worktrees": [],
              "subtasks": [],
              "works": [],
              "ui": {
                "themeMode": "dark",
                "lastSelectedWorkId": null,
                "isAllScope": true,
                "openTabs": [],
                "activeTabKey": null{{disabledLine}}
              }
            }
            """);
    }
}
