using System.Text;
using System.Text.Json.Nodes;
using Pylon.Core.Services;

namespace Pylon.Tests;

public sealed class AgentExtensionsServiceTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "pylon-ext-" + Guid.NewGuid().ToString("N"));
    private readonly AgentExtensionsService _service;

    public AgentExtensionsServiceTests()
    {
        Directory.CreateDirectory(_home);
        _service = new AgentExtensionsService(userProfileOverride: _home);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_home))
            {
                Directory.Delete(_home, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public void GetGlobalSkills_DiscoversAcrossAgents_AndParsesFrontmatter()
    {
        WriteFile(Path.Combine(_home, ".agents", "skills", "shared-helper", "SKILL.md"), """
            ---
            name: shared-helper
            description: "Shared skill across agents"
            ---
            # Body
            """);

        WriteFile(Path.Combine(_home, ".claude", "skills", "code-review", "SKILL.md"), """
            ---
            name: code-review
            description: >
              Reviews pull requests
              with detailed feedback.
            ---
            """);

        WriteFile(Path.Combine(_home, ".codex", "skills", "disabled-one", "SKILL.md.disabled"), """
            ---
            name: disabled-one
            description: Disabled codex skill
            ---
            """);

        var skills = _service.GetGlobalSkills();

        Assert.Equal(3, skills.Count);
        Assert.Contains(skills, s => s.Agent == "shared" && s.Name == "shared-helper" && s.IsEnabled && s.Description == "Shared skill across agents");
        Assert.Contains(skills, s => s.Agent == "claude" && s.Name == "code-review" && s.IsEnabled && s.Description == "Reviews pull requests with detailed feedback.");
        Assert.Contains(skills, s => s.Agent == "codex" && s.Name == "disabled-one" && !s.IsEnabled);
    }

    [Fact]
    public void SetSkillEnabled_AndDeleteSkill_RoundTripSafely()
    {
        var skillDir = Path.Combine(_home, ".claude", "skills", "my-skill");
        var enabledPath = Path.Combine(skillDir, "SKILL.md");
        var disabledPath = Path.Combine(skillDir, "SKILL.md.disabled");
        WriteFile(enabledPath, "---\nname: my-skill\ndescription: Test skill\n---\n");

        var initial = Assert.Single(_service.GetGlobalSkills());
        Assert.True(initial.IsEnabled);

        // Disable
        var disableResult = _service.SetSkillEnabled(initial, enabled: false);
        Assert.True(disableResult.Succeeded);
        Assert.False(File.Exists(enabledPath));
        Assert.True(File.Exists(disabledPath));

        var afterDisable = Assert.Single(_service.GetGlobalSkills());
        Assert.False(afterDisable.IsEnabled);

        // Re-enable
        var enableResult = _service.SetSkillEnabled(afterDisable, enabled: true);
        Assert.True(enableResult.Succeeded);
        Assert.True(File.Exists(enabledPath));
        Assert.False(File.Exists(disabledPath));

        var afterEnable = Assert.Single(_service.GetGlobalSkills());
        Assert.True(afterEnable.IsEnabled);

        // Delete
        var deleteResult = _service.DeleteSkill(afterEnable);
        Assert.True(deleteResult.Succeeded);
        Assert.False(Directory.Exists(skillDir));
        Assert.Empty(_service.GetGlobalSkills());
    }

    [Fact]
    public void ClaudeMcp_ToggleAndDelete_PreservesOtherSettings()
    {
        var configPath = Path.Combine(_home, ".claude.json");
        WriteFile(configPath, """
            {
              "theme": "dark",
              "mcpServers": {
                "filesystem": {
                  "command": "npx",
                  "args": ["-y", "@modelcontextprotocol/server-filesystem", "C:\\work"]
                }
              }
            }
            """);

        var initial = Assert.Single(_service.GetGlobalMcpServers());
        Assert.Equal("claude", initial.Agent);
        Assert.Equal("filesystem", initial.Name);
        Assert.Equal("stdio", initial.Transport);
        Assert.True(initial.IsEnabled);
        Assert.Contains("@modelcontextprotocol/server-filesystem", initial.Summary);

        // Disable moves to _pylonDisabledMcpServers without touching theme
        var disableResult = _service.SetMcpServerEnabled(initial, enabled: false);
        Assert.True(disableResult.Succeeded);

        var afterDisable = Assert.Single(_service.GetGlobalMcpServers());
        Assert.False(afterDisable.IsEnabled);
        var jsonAfterDisable = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.Equal("dark", jsonAfterDisable["theme"]!.GetValue<string>());
        Assert.False(jsonAfterDisable["mcpServers"]!.AsObject().ContainsKey("filesystem"));
        Assert.True(jsonAfterDisable["_pylonDisabledMcpServers"]!.AsObject().ContainsKey("filesystem"));

        // Re-enable restores to mcpServers and cleans empty backup object
        var enableResult = _service.SetMcpServerEnabled(afterDisable, enabled: true);
        Assert.True(enableResult.Succeeded);

        var afterEnable = Assert.Single(_service.GetGlobalMcpServers());
        Assert.True(afterEnable.IsEnabled);
        var jsonAfterEnable = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.True(jsonAfterEnable["mcpServers"]!.AsObject().ContainsKey("filesystem"));
        Assert.False(jsonAfterEnable.ContainsKey("_pylonDisabledMcpServers"));

        // Delete removes server and keeps theme
        var deleteResult = _service.DeleteMcpServer(afterEnable);
        Assert.True(deleteResult.Succeeded);
        Assert.Empty(_service.GetGlobalMcpServers());
        var jsonAfterDelete = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.Equal("dark", jsonAfterDelete["theme"]!.GetValue<string>());
    }

    [Fact]
    public void CodexMcp_ToggleAndDelete_HandlesTomlSectionsAndSubTables()
    {
        var configPath = Path.Combine(_home, ".codex", "config.toml");
        WriteFile(configPath, """
            model = "gpt-5"

            [mcp_servers.context7]
            command = "npx"
            args = ["-y", "@upstash/context7-mcp"]

            [mcp_servers.context7.env]
            API_KEY = "secret"

            [mcp_servers."remote-docs"]
            url = "https://mcp.example.com/sse"
            enabled = false
            """);

        var servers = _service.GetGlobalMcpServers();
        Assert.Equal(2, servers.Count);

        var context7 = Assert.Single(servers, s => s.Name == "context7");
        Assert.Equal("stdio", context7.Transport);
        Assert.True(context7.IsEnabled);
        Assert.Equal("npx -y @upstash/context7-mcp", context7.Summary);

        var remote = Assert.Single(servers, s => s.Name == "remote-docs");
        Assert.Equal("http", remote.Transport);
        Assert.False(remote.IsEnabled);
        Assert.Equal("https://mcp.example.com/sse", remote.Summary);

        // Disable context7
        Assert.True(_service.SetMcpServerEnabled(context7, enabled: false).Succeeded);
        var reloadedContext7 = Assert.Single(_service.GetGlobalMcpServers(), s => s.Name == "context7");
        Assert.False(reloadedContext7.IsEnabled);

        // Enable remote-docs
        Assert.True(_service.SetMcpServerEnabled(remote, enabled: true).Succeeded);
        var reloadedRemote = Assert.Single(_service.GetGlobalMcpServers(), s => s.Name == "remote-docs");
        Assert.True(reloadedRemote.IsEnabled);

        // Delete context7 (including .env sub-table) while preserving model and remote-docs
        Assert.True(_service.DeleteMcpServer(reloadedContext7).Succeeded);
        var remaining = Assert.Single(_service.GetGlobalMcpServers());
        Assert.Equal("remote-docs", remaining.Name);
        var tomlText = File.ReadAllText(configPath);
        Assert.Contains("model = \"gpt-5\"", tomlText);
        Assert.DoesNotContain("mcp_servers.context7", tomlText);
        Assert.DoesNotContain("API_KEY", tomlText);
    }

    [Fact]
    public void AgyAndOpenCodeMcp_ToggleAndDelete_WorkAsExpected()
    {
        var agyPath = Path.Combine(_home, ".gemini", "antigravity", "mcp_config.json");
        WriteFile(agyPath, """
            {
              "mcpServers": {
                "github": {
                  "command": "npx",
                  "args": ["-y", "@modelcontextprotocol/server-github"]
                }
              }
            }
            """);

        var openCodePath = Path.Combine(_home, ".config", "opencode", "opencode.json");
        WriteFile(openCodePath, """
            {
              "mcp": {
                "linear": {
                  "type": "remote",
                  "url": "https://mcp.linear.app/sse",
                  "enabled": true
                }
              }
            }
            """);

        var servers = _service.GetGlobalMcpServers();
        Assert.Equal(2, servers.Count);

        var agyServer = Assert.Single(servers, s => s.Agent == "agy");
        var openCodeServer = Assert.Single(servers, s => s.Agent == "opencode");

        Assert.True(_service.SetMcpServerEnabled(agyServer, enabled: false).Succeeded);
        Assert.True(_service.SetMcpServerEnabled(openCodeServer, enabled: false).Succeeded);

        var afterToggle = _service.GetGlobalMcpServers();
        Assert.All(afterToggle, s => Assert.False(s.IsEnabled));

        Assert.True(_service.DeleteMcpServer(afterToggle.Single(s => s.Agent == "agy")).Succeeded);
        Assert.True(_service.DeleteMcpServer(afterToggle.Single(s => s.Agent == "opencode")).Succeeded);
        Assert.Empty(_service.GetGlobalMcpServers());
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
