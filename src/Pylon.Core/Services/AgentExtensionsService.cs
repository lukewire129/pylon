using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pylon.Core.Services;

public sealed record AgentSkillItem(
    string Id,
    string Agent,
    string AgentDisplayName,
    string Name,
    string Description,
    string SkillDirectoryPath,
    string SkillFilePath,
    bool IsEnabled,
    bool IsSymlink,
    bool IsPylonManaged)
{
    public string StatusText => IsEnabled ? "활성" : "비활성";
    public string ToggleButtonText => IsEnabled ? "비활성화" : "활성화";
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

public sealed record AgentMcpServerItem(
    string Id,
    string Agent,
    string AgentDisplayName,
    string Name,
    string Transport,
    string Summary,
    string ConfigPath,
    bool IsEnabled)
{
    public string StatusText => IsEnabled ? "활성" : "비활성";
    public string ToggleButtonText => IsEnabled ? "비활성화" : "활성화";
    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);
}

public sealed record AgentExtensionActionResult(bool Succeeded, string Message);

public interface IAgentExtensionsService
{
    IReadOnlyList<AgentSkillItem> GetGlobalSkills();
    IReadOnlyList<AgentMcpServerItem> GetGlobalMcpServers();
    AgentExtensionActionResult SetSkillEnabled(AgentSkillItem skill, bool enabled);
    AgentExtensionActionResult DeleteSkill(AgentSkillItem skill);
    AgentExtensionActionResult SetMcpServerEnabled(AgentMcpServerItem server, bool enabled);
    AgentExtensionActionResult DeleteMcpServer(AgentMcpServerItem server);
}

/// <summary>
/// Discovers, toggles, and deletes globally installed skills and MCP servers across
/// shared (~/.agents), Claude Code, Codex CLI, Antigravity (agy), and OpenCode.
/// </summary>
public sealed class AgentExtensionsService : IAgentExtensionsService
{
    private const string EnabledSkillFileName = "SKILL.md";
    private const string DisabledSkillFileName = "SKILL.md.disabled";
    private const string ClaudeDisabledMcpKey = "_pylonDisabledMcpServers";

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex TomlSectionHeaderRegex = new(
        @"^\s*\[(?<header>[^\]]+)\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex TomlKeyValueRegex = new(
        @"^\s*(?<key>[A-Za-z0-9_\-]+)\s*=\s*(?<value>.+?)\s*$",
        RegexOptions.Compiled);

    private readonly string _userProfileDir;

    public AgentExtensionsService(string? userProfileOverride = null)
    {
        _userProfileDir = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userProfileOverride.Trim());
    }

    public IReadOnlyList<AgentSkillItem> GetGlobalSkills()
    {
        var results = new List<AgentSkillItem>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in GetGlobalSkillRoots())
        {
            if (!Directory.Exists(root.SkillsDirectory))
            {
                continue;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(root.SkillsDirectory);
            }
            catch
            {
                continue;
            }

            foreach (var dir in subDirs)
            {
                var fullDir = Path.GetFullPath(dir);
                if (!seenDirs.Add(fullDir))
                {
                    continue;
                }

                var enabledPath = Path.Combine(fullDir, EnabledSkillFileName);
                var disabledPath = Path.Combine(fullDir, DisabledSkillFileName);

                var hasEnabled = File.Exists(enabledPath);
                var hasDisabled = File.Exists(disabledPath);
                if (!hasEnabled && !hasDisabled)
                {
                    continue;
                }

                var isEnabled = hasEnabled;
                var activeFilePath = hasEnabled ? enabledPath : disabledPath;
                var folderName = Path.GetFileName(fullDir);
                var (name, description, isPylonManaged) = ParseSkillFile(activeFilePath, folderName);

                results.Add(new AgentSkillItem(
                    Id: fullDir,
                    Agent: root.Agent,
                    AgentDisplayName: root.AgentDisplayName,
                    Name: name,
                    Description: description,
                    SkillDirectoryPath: fullDir,
                    SkillFilePath: activeFilePath,
                    IsEnabled: isEnabled,
                    IsSymlink: IsReparsePoint(fullDir),
                    IsPylonManaged: isPylonManaged));
            }
        }

        return results
            .OrderBy(s => AgentSortOrder(s.Agent))
            .ThenByDescending(s => s.IsEnabled)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<AgentMcpServerItem> GetGlobalMcpServers()
    {
        var results = new List<AgentMcpServerItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Claude Code: ~/.claude.json and ~/.claude/settings.json
        AddClaudeMcpServers(Path.Combine(_userProfileDir, ".claude.json"), results, seenIds);
        AddClaudeMcpServers(Path.Combine(_userProfileDir, ".claude", "settings.json"), results, seenIds);

        // Codex CLI: ~/.codex/config.toml
        AddCodexMcpServers(Path.Combine(_userProfileDir, ".codex", "config.toml"), results, seenIds);

        // Antigravity (agy): ~/.gemini/antigravity/mcp_config.json and ~/.gemini/settings.json
        AddAgyMcpServers(Path.Combine(_userProfileDir, ".gemini", "antigravity", "mcp_config.json"), results, seenIds);
        AddAgyMcpServers(Path.Combine(_userProfileDir, ".gemini", "settings.json"), results, seenIds);

        // OpenCode: ~/.config/opencode/opencode.json
        AddOpenCodeMcpServers(Path.Combine(_userProfileDir, ".config", "opencode", "opencode.json"), results, seenIds);

        return results
            .OrderBy(m => AgentSortOrder(m.Agent))
            .ThenByDescending(m => m.IsEnabled)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public AgentExtensionActionResult SetSkillEnabled(AgentSkillItem skill, bool enabled)
    {
        if (skill is null)
        {
            return new AgentExtensionActionResult(false, "선택된 스킬이 없습니다.");
        }

        var dir = skill.SkillDirectoryPath;
        if (!Directory.Exists(dir))
        {
            return new AgentExtensionActionResult(false, $"스킬 폴더를 찾을 수 없습니다: {dir}");
        }

        var enabledPath = Path.Combine(dir, EnabledSkillFileName);
        var disabledPath = Path.Combine(dir, DisabledSkillFileName);

        try
        {
            if (enabled)
            {
                if (File.Exists(enabledPath))
                {
                    return new AgentExtensionActionResult(true, $"스킬 '{skill.Name}'은(는) 이미 활성화되어 있습니다.");
                }

                if (!File.Exists(disabledPath))
                {
                    return new AgentExtensionActionResult(false, $"비활성화된 스킬 파일({DisabledSkillFileName})을 찾을 수 없습니다.");
                }

                File.Move(disabledPath, enabledPath);
                return new AgentExtensionActionResult(true, $"스킬 '{skill.Name}' 활성화 완료");
            }
            else
            {
                if (!File.Exists(enabledPath))
                {
                    return File.Exists(disabledPath)
                        ? new AgentExtensionActionResult(true, $"스킬 '{skill.Name}'은(는) 이미 비활성화되어 있습니다.")
                        : new AgentExtensionActionResult(false, $"스킬 파일({EnabledSkillFileName})을 찾을 수 없습니다.");
                }

                if (File.Exists(disabledPath))
                {
                    File.Delete(disabledPath);
                }

                File.Move(enabledPath, disabledPath);
                return new AgentExtensionActionResult(true, $"스킬 '{skill.Name}' 비활성화 완료");
            }
        }
        catch (Exception ex)
        {
            return new AgentExtensionActionResult(false, $"스킬 상태 변경 실패 ({skill.Name}): {ex.Message}");
        }
    }

    public AgentExtensionActionResult DeleteSkill(AgentSkillItem skill)
    {
        if (skill is null)
        {
            return new AgentExtensionActionResult(false, "선택된 스킬이 없습니다.");
        }

        var dir = skill.SkillDirectoryPath;
        if (!Directory.Exists(dir))
        {
            return new AgentExtensionActionResult(false, $"스킬 폴더가 이미 존재하지 않습니다: {dir}");
        }

        try
        {
            if (IsReparsePoint(dir))
            {
                // Symlink / junction: remove only the link itself, never the target contents.
                Directory.Delete(dir, recursive: false);
                return new AgentExtensionActionResult(true, $"스킬 링크 '{skill.Name}' 제거 완료");
            }

            Directory.Delete(dir, recursive: true);
            return new AgentExtensionActionResult(true, $"스킬 '{skill.Name}' 삭제 완료");
        }
        catch (Exception ex)
        {
            return new AgentExtensionActionResult(false, $"스킬 삭제 실패 ({skill.Name}): {ex.Message}");
        }
    }

    public AgentExtensionActionResult SetMcpServerEnabled(AgentMcpServerItem server, bool enabled)
    {
        if (server is null)
        {
            return new AgentExtensionActionResult(false, "선택된 MCP 서버가 없습니다.");
        }

        if (!File.Exists(server.ConfigPath))
        {
            return new AgentExtensionActionResult(false, $"설정 파일을 찾을 수 없습니다: {server.ConfigPath}");
        }

        try
        {
            return server.Agent.ToLowerInvariant() switch
            {
                "claude" => SetClaudeMcpEnabled(server, enabled),
                "codex" => SetCodexMcpEnabled(server, enabled),
                "agy" => SetAgyMcpEnabled(server, enabled),
                "opencode" => SetOpenCodeMcpEnabled(server, enabled),
                _ => new AgentExtensionActionResult(false, $"지원하지 않는 에이전트입니다: {server.Agent}")
            };
        }
        catch (Exception ex)
        {
            return new AgentExtensionActionResult(false, $"MCP 상태 변경 실패 ({server.Name}): {ex.Message}");
        }
    }

    public AgentExtensionActionResult DeleteMcpServer(AgentMcpServerItem server)
    {
        if (server is null)
        {
            return new AgentExtensionActionResult(false, "선택된 MCP 서버가 없습니다.");
        }

        if (!File.Exists(server.ConfigPath))
        {
            return new AgentExtensionActionResult(false, $"설정 파일을 찾을 수 없습니다: {server.ConfigPath}");
        }

        try
        {
            return server.Agent.ToLowerInvariant() switch
            {
                "claude" => DeleteClaudeMcpServer(server),
                "codex" => DeleteCodexMcpServer(server),
                "agy" => DeleteJsonMcpServer(server, "mcpServers"),
                "opencode" => DeleteJsonMcpServer(server, "mcp"),
                _ => new AgentExtensionActionResult(false, $"지원하지 않는 에이전트입니다: {server.Agent}")
            };
        }
        catch (Exception ex)
        {
            return new AgentExtensionActionResult(false, $"MCP 삭제 실패 ({server.Name}): {ex.Message}");
        }
    }

    private sealed record SkillRoot(string Agent, string AgentDisplayName, string SkillsDirectory);

    private IEnumerable<SkillRoot> GetGlobalSkillRoots()
    {
        yield return new("shared", "공용", Path.Combine(_userProfileDir, ".agents", "skills"));
        yield return new("claude", "Claude", Path.Combine(_userProfileDir, ".claude", "skills"));
        yield return new("codex", "Codex", Path.Combine(_userProfileDir, ".codex", "skills"));
        yield return new("agy", "Antigravity", Path.Combine(_userProfileDir, ".gemini", "antigravity", "skills"));

        var agyCliSkills = Path.Combine(_userProfileDir, ".gemini", "antigravity-cli", "skills");
        if (Directory.Exists(agyCliSkills))
        {
            yield return new("agy", "Antigravity", agyCliSkills);
        }

        yield return new("opencode", "OpenCode", Path.Combine(_userProfileDir, ".config", "opencode", "skills"));
    }

    private static int AgentSortOrder(string agent) => agent.ToLowerInvariant() switch
    {
        "shared" => 0,
        "claude" => 1,
        "codex" => 2,
        "agy" => 3,
        "opencode" => 4,
        _ => 9
    };

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static (string Name, string Description, bool IsPylonManaged) ParseSkillFile(string filePath, string fallbackName)
    {
        string text;
        try
        {
            text = File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch
        {
            return (fallbackName, string.Empty, false);
        }

        var isPylonManaged = text.Contains(PylonSkillContent.ManagedMarker, StringComparison.Ordinal);
        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');

        string? name = null;
        string? description = null;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Trim() == "---")
                {
                    break;
                }

                if (TryParseYamlScalar(line, "name", out var parsedName))
                {
                    name = parsedName;
                }
                else if (TryParseYamlScalar(line, "description", out var parsedDesc))
                {
                    if (parsedDesc is "|" or ">" or "|-" or ">-")
                    {
                        var blockLines = new List<string>();
                        while (i + 1 < lines.Length && (lines[i + 1].StartsWith(' ') || lines[i + 1].StartsWith('\t')))
                        {
                            i++;
                            var trimmed = lines[i].Trim();
                            if (!string.IsNullOrEmpty(trimmed))
                            {
                                blockLines.Add(trimmed);
                            }
                        }

                        description = string.Join(" ", blockLines);
                    }
                    else
                    {
                        description = parsedDesc;
                    }
                }
            }
        }

        return (
            string.IsNullOrWhiteSpace(name) ? fallbackName : name.Trim(),
            description?.Trim() ?? string.Empty,
            isPylonManaged);
    }

    private static bool TryParseYamlScalar(string line, string key, out string value)
    {
        value = string.Empty;
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var raw = trimmed[(key.Length + 1)..].Trim();
        value = Unquote(raw);
        return true;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2)
        {
            if ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
            {
                return value[1..^1].Replace("\\\"", "\"").Replace("\\'", "'");
            }
        }

        return value;
    }

    // -------------------------------------------------------------------------
    // MCP Readers
    // -------------------------------------------------------------------------

    private static void AddClaudeMcpServers(string configPath, List<AgentMcpServerItem> results, HashSet<string> seenIds)
    {
        var root = TryReadJsonObject(configPath);
        if (root is null)
        {
            return;
        }

        var fullPath = Path.GetFullPath(configPath);
        if (root["mcpServers"] is JsonObject activeServers)
        {
            foreach (var (name, node) in activeServers)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var isDisabledFlag = TryGetBool(obj, "disabled") == true;
                var id = $"{fullPath}::{name}";
                if (!seenIds.Add(id))
                {
                    continue;
                }

                var (transport, summary) = DescribeJsonMcpServer(obj);
                results.Add(new AgentMcpServerItem(
                    Id: id,
                    Agent: "claude",
                    AgentDisplayName: "Claude",
                    Name: name,
                    Transport: transport,
                    Summary: summary,
                    ConfigPath: fullPath,
                    IsEnabled: !isDisabledFlag));
            }
        }

        if (root[ClaudeDisabledMcpKey] is JsonObject disabledServers)
        {
            foreach (var (name, node) in disabledServers)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var id = $"{fullPath}::{name}";
                if (!seenIds.Add(id))
                {
                    continue;
                }

                var (transport, summary) = DescribeJsonMcpServer(obj);
                results.Add(new AgentMcpServerItem(
                    Id: id,
                    Agent: "claude",
                    AgentDisplayName: "Claude",
                    Name: name,
                    Transport: transport,
                    Summary: summary,
                    ConfigPath: fullPath,
                    IsEnabled: false));
            }
        }
    }

    private static void AddAgyMcpServers(string configPath, List<AgentMcpServerItem> results, HashSet<string> seenIds)
    {
        var root = TryReadJsonObject(configPath);
        if (root is null || root["mcpServers"] is not JsonObject servers)
        {
            return;
        }

        var fullPath = Path.GetFullPath(configPath);
        foreach (var (name, node) in servers)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var id = $"{fullPath}::{name}";
            if (!seenIds.Add(id))
            {
                continue;
            }

            var isEnabled = TryGetBool(obj, "disabled") != true;
            var (transport, summary) = DescribeJsonMcpServer(obj);
            results.Add(new AgentMcpServerItem(
                Id: id,
                Agent: "agy",
                AgentDisplayName: "Antigravity",
                Name: name,
                Transport: transport,
                Summary: summary,
                ConfigPath: fullPath,
                IsEnabled: isEnabled));
        }
    }

    private static void AddOpenCodeMcpServers(string configPath, List<AgentMcpServerItem> results, HashSet<string> seenIds)
    {
        var root = TryReadJsonObject(configPath);
        if (root is null || root["mcp"] is not JsonObject servers)
        {
            return;
        }

        var fullPath = Path.GetFullPath(configPath);
        foreach (var (name, node) in servers)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var id = $"{fullPath}::{name}";
            if (!seenIds.Add(id))
            {
                continue;
            }

            var isEnabled = TryGetBool(obj, "enabled") ?? true;
            var (transport, summary) = DescribeJsonMcpServer(obj);
            results.Add(new AgentMcpServerItem(
                Id: id,
                Agent: "opencode",
                AgentDisplayName: "OpenCode",
                Name: name,
                Transport: transport,
                Summary: summary,
                ConfigPath: fullPath,
                IsEnabled: isEnabled));
        }
    }

    private static void AddCodexMcpServers(string configPath, List<AgentMcpServerItem> results, HashSet<string> seenIds)
    {
        if (!File.Exists(configPath))
        {
            return;
        }

        string text;
        try
        {
            text = File.ReadAllText(configPath, Encoding.UTF8);
        }
        catch
        {
            return;
        }

        var fullPath = Path.GetFullPath(configPath);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var servers = new Dictionary<string, CodexMcpBuilder>(StringComparer.Ordinal);
        string? currentServer = null;

        foreach (var rawLine in lines)
        {
            var headerMatch = TomlSectionHeaderRegex.Match(rawLine);
            if (headerMatch.Success)
            {
                var header = headerMatch.Groups["header"].Value.Trim();
                currentServer = TryParseCodexMcpServerName(header, out var serverName, out var isSubTable) && !isSubTable
                    ? serverName
                    : null;

                if (currentServer is not null && !servers.ContainsKey(currentServer))
                {
                    servers[currentServer] = new CodexMcpBuilder();
                }

                continue;
            }

            if (currentServer is null)
            {
                continue;
            }

            var kvMatch = TomlKeyValueRegex.Match(rawLine);
            if (!kvMatch.Success)
            {
                continue;
            }

            var key = kvMatch.Groups["key"].Value;
            var value = StripTomlComment(kvMatch.Groups["value"].Value).Trim();
            var builder = servers[currentServer];

            if (string.Equals(key, "command", StringComparison.OrdinalIgnoreCase))
            {
                builder.Command = Unquote(value);
            }
            else if (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
            {
                builder.Url = Unquote(value);
            }
            else if (string.Equals(key, "args", StringComparison.OrdinalIgnoreCase))
            {
                builder.Args = ParseSimpleTomlStringArray(value);
            }
            else if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (bool.TryParse(value, out var parsedBool))
                {
                    builder.Enabled = parsedBool;
                }
            }
        }

        foreach (var (name, builder) in servers)
        {
            var id = $"{fullPath}::{name}";
            if (!seenIds.Add(id))
            {
                continue;
            }

            var transport = !string.IsNullOrWhiteSpace(builder.Url) ? "http" : "stdio";
            var summary = !string.IsNullOrWhiteSpace(builder.Url)
                ? builder.Url
                : BuildCommandSummary(builder.Command, builder.Args);

            results.Add(new AgentMcpServerItem(
                Id: id,
                Agent: "codex",
                AgentDisplayName: "Codex",
                Name: name,
                Transport: transport,
                Summary: summary,
                ConfigPath: fullPath,
                IsEnabled: builder.Enabled));
        }
    }

    private sealed class CodexMcpBuilder
    {
        public string Command { get; set; } = string.Empty;
        public List<string> Args { get; set; } = [];
        public string Url { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
    }

    // -------------------------------------------------------------------------
    // MCP Writers (Toggle & Delete)
    // -------------------------------------------------------------------------

    private static AgentExtensionActionResult SetClaudeMcpEnabled(AgentMcpServerItem server, bool enabled)
    {
        var root = TryReadJsonObject(server.ConfigPath);
        if (root is null)
        {
            return new AgentExtensionActionResult(false, $"JSON 설정 파일을 파싱할 수 없습니다: {server.ConfigPath}");
        }

        var activeServers = root["mcpServers"] as JsonObject;
        var disabledServers = root[ClaudeDisabledMcpKey] as JsonObject;

        if (enabled)
        {
            if (disabledServers is not null && disabledServers.TryGetPropertyValue(server.Name, out var disabledNode) && disabledNode is not null)
            {
                var cloned = disabledNode.DeepClone();
                if (cloned is JsonObject clonedObj)
                {
                    clonedObj.Remove("disabled");
                }

                activeServers ??= new JsonObject();
                root["mcpServers"] = activeServers;
                activeServers[server.Name] = cloned;
                disabledServers.Remove(server.Name);
                if (disabledServers.Count == 0)
                {
                    root.Remove(ClaudeDisabledMcpKey);
                }
            }
            else if (activeServers is not null && activeServers[server.Name] is JsonObject activeObj)
            {
                activeObj.Remove("disabled");
            }
            else
            {
                return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
            }
        }
        else
        {
            if (activeServers is not null && activeServers.TryGetPropertyValue(server.Name, out var activeNode) && activeNode is not null)
            {
                var cloned = activeNode.DeepClone();
                disabledServers ??= new JsonObject();
                root[ClaudeDisabledMcpKey] = disabledServers;
                disabledServers[server.Name] = cloned;
                activeServers.Remove(server.Name);
            }
            else if (disabledServers is not null && disabledServers.ContainsKey(server.Name))
            {
                return new AgentExtensionActionResult(true, $"MCP 서버 '{server.Name}'은(는) 이미 비활성화되어 있습니다.");
            }
            else
            {
                return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
            }
        }

        WriteJsonObject(server.ConfigPath, root);
        return new AgentExtensionActionResult(true, enabled
            ? $"MCP 서버 '{server.Name}' 활성화 완료"
            : $"MCP 서버 '{server.Name}' 비활성화 완료");
    }

    private static AgentExtensionActionResult DeleteClaudeMcpServer(AgentMcpServerItem server)
    {
        var root = TryReadJsonObject(server.ConfigPath);
        if (root is null)
        {
            return new AgentExtensionActionResult(false, $"JSON 설정 파일을 파싱할 수 없습니다: {server.ConfigPath}");
        }

        var removed = false;
        if (root["mcpServers"] is JsonObject activeServers && activeServers.Remove(server.Name))
        {
            removed = true;
        }

        if (root[ClaudeDisabledMcpKey] is JsonObject disabledServers && disabledServers.Remove(server.Name))
        {
            removed = true;
            if (disabledServers.Count == 0)
            {
                root.Remove(ClaudeDisabledMcpKey);
            }
        }

        if (!removed)
        {
            return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        WriteJsonObject(server.ConfigPath, root);
        return new AgentExtensionActionResult(true, $"MCP 서버 '{server.Name}' 삭제 완료");
    }

    private static AgentExtensionActionResult SetAgyMcpEnabled(AgentMcpServerItem server, bool enabled)
    {
        var root = TryReadJsonObject(server.ConfigPath);
        if (root is null || root["mcpServers"] is not JsonObject servers || servers[server.Name] is not JsonObject target)
        {
            return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        if (enabled)
        {
            target.Remove("disabled");
        }
        else
        {
            target["disabled"] = true;
        }

        WriteJsonObject(server.ConfigPath, root);
        return new AgentExtensionActionResult(true, enabled
            ? $"MCP 서버 '{server.Name}' 활성화 완료"
            : $"MCP 서버 '{server.Name}' 비활성화 완료");
    }

    private static AgentExtensionActionResult SetOpenCodeMcpEnabled(AgentMcpServerItem server, bool enabled)
    {
        var root = TryReadJsonObject(server.ConfigPath);
        if (root is null || root["mcp"] is not JsonObject servers || servers[server.Name] is not JsonObject target)
        {
            return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        target["enabled"] = enabled;
        WriteJsonObject(server.ConfigPath, root);
        return new AgentExtensionActionResult(true, enabled
            ? $"MCP 서버 '{server.Name}' 활성화 완료"
            : $"MCP 서버 '{server.Name}' 비활성화 완료");
    }

    private static AgentExtensionActionResult DeleteJsonMcpServer(AgentMcpServerItem server, string containerKey)
    {
        var root = TryReadJsonObject(server.ConfigPath);
        if (root is null || root[containerKey] is not JsonObject servers || !servers.Remove(server.Name))
        {
            return new AgentExtensionActionResult(false, $"MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        WriteJsonObject(server.ConfigPath, root);
        return new AgentExtensionActionResult(true, $"MCP 서버 '{server.Name}' 삭제 완료");
    }

    private static AgentExtensionActionResult SetCodexMcpEnabled(AgentMcpServerItem server, bool enabled)
    {
        var original = File.ReadAllText(server.ConfigPath, Encoding.UTF8);
        var lineEnding = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Replace("\r\n", "\n").Split('\n').ToList();

        var sectionStart = -1;
        var sectionEnd = lines.Count;

        for (var i = 0; i < lines.Count; i++)
        {
            var match = TomlSectionHeaderRegex.Match(lines[i]);
            if (!match.Success)
            {
                continue;
            }

            if (sectionStart >= 0)
            {
                sectionEnd = i;
                break;
            }

            var header = match.Groups["header"].Value.Trim();
            if (TryParseCodexMcpServerName(header, out var name, out var isSubTable)
                && !isSubTable
                && string.Equals(name, server.Name, StringComparison.Ordinal))
            {
                sectionStart = i;
            }
        }

        if (sectionStart < 0)
        {
            return new AgentExtensionActionResult(false, $"Codex 설정에서 MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        var enabledLine = enabled ? "enabled = true" : "enabled = false";
        var replaced = false;
        for (var i = sectionStart + 1; i < sectionEnd; i++)
        {
            var kvMatch = TomlKeyValueRegex.Match(lines[i]);
            if (kvMatch.Success && string.Equals(kvMatch.Groups["key"].Value, "enabled", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = enabledLine;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            lines.Insert(sectionStart + 1, enabledLine);
        }

        File.WriteAllText(server.ConfigPath, string.Join(lineEnding, lines), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new AgentExtensionActionResult(true, enabled
            ? $"MCP 서버 '{server.Name}' 활성화 완료"
            : $"MCP 서버 '{server.Name}' 비활성화 완료");
    }

    private static AgentExtensionActionResult DeleteCodexMcpServer(AgentMcpServerItem server)
    {
        var original = File.ReadAllText(server.ConfigPath, Encoding.UTF8);
        var lineEnding = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Replace("\r\n", "\n").Split('\n');

        var kept = new List<string>(lines.Length);
        var skipping = false;
        var removedAny = false;

        foreach (var line in lines)
        {
            var match = TomlSectionHeaderRegex.Match(line);
            if (match.Success)
            {
                var header = match.Groups["header"].Value.Trim();
                if (TryParseCodexMcpServerName(header, out var name, out _)
                    && string.Equals(name, server.Name, StringComparison.Ordinal))
                {
                    skipping = true;
                    removedAny = true;
                    continue;
                }

                skipping = false;
            }

            if (!skipping)
            {
                kept.Add(line);
            }
        }

        if (!removedAny)
        {
            return new AgentExtensionActionResult(false, $"Codex 설정에서 MCP 서버 '{server.Name}'을(를) 찾을 수 없습니다.");
        }

        // Collapse excessive trailing blank lines
        var updated = string.Join(lineEnding, kept).TrimEnd() + lineEnding;
        File.WriteAllText(server.ConfigPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new AgentExtensionActionResult(true, $"MCP 서버 '{server.Name}' 삭제 완료");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static JsonObject? TryReadJsonObject(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return JsonNode.Parse(text, documentOptions: LenientJsonOptions) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteJsonObject(string path, JsonObject root)
    {
        var json = root.ToJsonString(IndentedJsonOptions) + "\n";
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool? TryGetBool(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue val && val.TryGetValue<bool>(out var b))
        {
            return b;
        }

        return null;
    }

    private static string? TryGetString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue val && val.TryGetValue<string>(out var s))
        {
            return s;
        }

        return null;
    }

    private static (string Transport, string Summary) DescribeJsonMcpServer(JsonObject obj)
    {
        var explicitType = TryGetString(obj, "type");
        var url = TryGetString(obj, "url") ?? TryGetString(obj, "serverUrl");

        if (!string.IsNullOrWhiteSpace(url))
        {
            var transport = !string.IsNullOrWhiteSpace(explicitType) ? explicitType : "http";
            return (transport, url);
        }

        var commandNode = obj["command"];
        if (commandNode is JsonArray commandArray)
        {
            var parts = commandArray
                .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .ToList();
            var transport = !string.IsNullOrWhiteSpace(explicitType) ? explicitType : "stdio";
            return (transport, string.Join(" ", parts));
        }

        var command = TryGetString(obj, "command") ?? string.Empty;
        var args = new List<string>();
        if (obj["args"] is JsonArray argsArray)
        {
            foreach (var item in argsArray)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    args.Add(text);
                }
            }
        }

        var defaultTransport = !string.IsNullOrWhiteSpace(explicitType) ? explicitType : "stdio";
        return (defaultTransport, BuildCommandSummary(command, args));
    }

    private static string BuildCommandSummary(string command, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return string.Empty;
        }

        return args.Count == 0 ? command : $"{command} {string.Join(" ", args)}";
    }

    private static bool TryParseCodexMcpServerName(string header, out string serverName, out bool isSubTable)
    {
        serverName = string.Empty;
        isSubTable = false;

        const string prefix = "mcp_servers.";
        if (!header.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = header[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(rest))
        {
            return false;
        }

        if (rest[0] is '"' or '\'')
        {
            var quote = rest[0];
            var closeIdx = rest.IndexOf(quote, 1);
            if (closeIdx <= 1)
            {
                return false;
            }

            serverName = rest[1..closeIdx];
            var remainder = rest[(closeIdx + 1)..].Trim();
            isSubTable = remainder.StartsWith('.');
            return true;
        }

        var dotIdx = rest.IndexOf('.');
        if (dotIdx >= 0)
        {
            serverName = rest[..dotIdx].Trim();
            isSubTable = true;
            return !string.IsNullOrEmpty(serverName);
        }

        serverName = rest;
        isSubTable = false;
        return true;
    }

    private static string StripTomlComment(string value)
    {
        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '"' && !inSingle && (i == 0 || value[i - 1] != '\\'))
            {
                inDouble = !inDouble;
            }
            else if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (ch == '#' && !inDouble && !inSingle)
            {
                return value[..i];
            }
        }

        return value;
    }

    private static List<string> ParseSimpleTomlStringArray(string value)
    {
        var list = new List<string>();
        var trimmed = value.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '[' || trimmed[^1] != ']')
        {
            return list;
        }

        var inner = trimmed[1..^1];
        var current = new StringBuilder();
        var inDouble = false;
        var inSingle = false;

        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (ch == '"' && !inSingle && (i == 0 || inner[i - 1] != '\\'))
            {
                inDouble = !inDouble;
                current.Append(ch);
            }
            else if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(ch);
            }
            else if (ch == ',' && !inDouble && !inSingle)
            {
                var token = Unquote(current.ToString().Trim());
                if (!string.IsNullOrEmpty(token))
                {
                    list.Add(token);
                }

                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        var last = Unquote(current.ToString().Trim());
        if (!string.IsNullOrEmpty(last))
        {
            list.Add(last);
        }

        return list;
    }
}
