using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public sealed record BotHarnessScaffoldResult(
    string HarnessPath,
    IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<string> PreservedFiles);

public interface IBotHarnessService
{
    string BuildSlug(string botName);
    string GetDefaultHarnessPath(string botName);
    BotHarnessScaffoldResult ScaffoldHarness(BotModel bot);
    bool DeleteHarnessDirectory(string? harnessPath);
    string EnsureHarnessFile(BotModel bot, string fileName);
    BotHarnessInfo ReadHarnessInfo(BotModel bot);
}

public sealed class BotHarnessService : IBotHarnessService
{
    public const string BotConfigFileName = "bot.json";
    public const string SoulFileName = "SOUL.md";
    public const string MemoryFileName = "MEMORY.md";
    public const string AgentsFileName = "AGENTS.md";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<char> InvalidPathChars =
        Path.GetInvalidFileNameChars().Concat(Path.GetInvalidPathChars()).ToHashSet();

    private readonly string _baseBotsDirectory;

    public BotHarnessService(string? baseBotsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(baseBotsDirectory))
        {
            _baseBotsDirectory = baseBotsDirectory;
            return;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _baseBotsDirectory = Path.Combine(userProfile, ".agentide", "bots");
    }

    public string BuildSlug(string botName)
    {
        if (string.IsNullOrWhiteSpace(botName))
        {
            return "new-bot";
        }

        var trimmed = botName.Trim().ToLowerInvariant();
        var sb = new StringBuilder(trimmed.Length);
        var prevDash = false;

        foreach (var ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch) && !InvalidPathChars.Contains(ch))
            {
                sb.Append(ch);
                prevDash = false;
                continue;
            }

            if ((char.IsWhiteSpace(ch) || ch is '-' or '_' or '.' or '/') && !prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "custom-bot" : slug;
    }

    public string GetDefaultHarnessPath(string botName)
    {
        return Path.Combine(_baseBotsDirectory, BuildSlug(botName));
    }

    public BotHarnessScaffoldResult ScaffoldHarness(BotModel bot)
    {
        var harnessPath = string.IsNullOrWhiteSpace(bot.HarnessPath)
            ? GetDefaultHarnessPath(bot.Name)
            : Path.GetFullPath(bot.HarnessPath.Trim());

        Directory.CreateDirectory(harnessPath);
        Directory.CreateDirectory(Path.Combine(harnessPath, "skills"));
        Directory.CreateDirectory(Path.Combine(harnessPath, "memory"));

        var created = new List<string>();
        var preserved = new List<string>();

        WriteIfMissing(Path.Combine(harnessPath, BotConfigFileName), BuildBotJson(bot, harnessPath), created, preserved);
        WriteIfMissing(Path.Combine(harnessPath, SoulFileName), BotRolePresetMetadata.BuildSoulTemplate(bot), created, preserved);
        WriteIfMissing(Path.Combine(harnessPath, MemoryFileName), BuildMemoryTemplate(bot), created, preserved);
        WriteIfMissing(Path.Combine(harnessPath, AgentsFileName), BuildAgentsTemplate(bot), created, preserved);

        return new BotHarnessScaffoldResult(harnessPath, created, preserved);
    }

    public bool DeleteHarnessDirectory(string? harnessPath)
    {
        if (string.IsNullOrWhiteSpace(harnessPath))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(harnessPath.Trim());
        if (!Directory.Exists(fullPath))
        {
            return false;
        }

        Directory.Delete(fullPath, recursive: true);
        return true;
    }

    public string EnsureHarnessFile(BotModel bot, string fileName)
    {
        var result = ScaffoldHarness(bot);
        return Path.Combine(result.HarnessPath, fileName);
    }

    public BotHarnessInfo ReadHarnessInfo(BotModel bot)
    {
        var resolvedPath = TryNormalizeHarnessPath(bot.HarnessPath);
        var folderExists = !string.IsNullOrWhiteSpace(resolvedPath) && Directory.Exists(resolvedPath);
        var documentNames = new[] { SoulFileName, MemoryFileName, AgentsFileName, BotConfigFileName };

        var documents = new List<BotHarnessDocumentStatus>(documentNames.Length);
        foreach (var fileName in documentNames)
        {
            var fullPath = string.IsNullOrWhiteSpace(resolvedPath)
                ? string.Empty
                : Path.Combine(resolvedPath, fileName);
            var exists = folderExists && !string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath);
            documents.Add(new BotHarnessDocumentStatus(fileName, fullPath, exists));
        }

        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return new BotHarnessInfo(
                string.Empty,
                FolderExists: false,
                documents,
                Policy: null,
                PolicyErrorMessage: "하네스 경로가 설정되지 않았습니다.");
        }

        if (!folderExists)
        {
            return new BotHarnessInfo(
                resolvedPath,
                FolderExists: false,
                documents,
                Policy: null,
                PolicyErrorMessage: "하네스 폴더가 존재하지 않습니다.");
        }

        var botJsonPath = Path.Combine(resolvedPath, BotConfigFileName);
        if (!File.Exists(botJsonPath))
        {
            return new BotHarnessInfo(
                resolvedPath,
                FolderExists: true,
                documents,
                Policy: null,
                PolicyErrorMessage: "bot.json 파일을 찾을 수 없습니다.");
        }

        var (policy, errorMessage) = TryReadPolicySnapshot(botJsonPath);
        return new BotHarnessInfo(
            resolvedPath,
            FolderExists: true,
            documents,
            policy,
            errorMessage);
    }

    internal static void SyncBotMetadataIfExists(BotModel bot)
    {
        var resolvedPath = TryNormalizeHarnessPath(bot.HarnessPath);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !Directory.Exists(resolvedPath))
        {
            return;
        }

        var botJsonPath = Path.Combine(resolvedPath, BotConfigFileName);
        try
        {
            if (!File.Exists(botJsonPath))
            {
                AtomicFileWriter.WriteAllText(botJsonPath, BuildBotJson(bot, resolvedPath));
                return;
            }

            var rawJson = File.ReadAllText(botJsonPath, Encoding.UTF8);
            var parsed = JsonNode.Parse(rawJson);
            if (parsed is not JsonObject root)
            {
                return;
            }

            root["id"] = bot.Id;
            root["name"] = bot.Name;
            root["role"] = bot.Role;
            root["rolePreset"] = bot.RolePreset.ToString();
            root["agentType"] = bot.AgentBadge;
            root["description"] = bot.Description;
            root["harnessPath"] = resolvedPath;

            AtomicFileWriter.WriteAllText(botJsonPath, root.ToJsonString(JsonOptions));
        }
        catch
        {
            // Keep UpdateBot resilient even if bot.json is corrupt or temporarily locked.
        }
    }

    private static string TryNormalizeHarnessPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var trimmed = rawPath.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private static (BotPolicySnapshot? Policy, string? ErrorMessage) TryReadPolicySnapshot(string botJsonPath)
    {
        try
        {
            var json = File.ReadAllText(botJsonPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "bot.json 형식이 올바른 JSON 객체가 아닙니다.");
            }

            if (!TryGetJsonPropertyIgnoreCase(doc.RootElement, "policy", out var policyElement))
            {
                return (null, "bot.json에 policy 항목이 없습니다.");
            }

            if (policyElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "bot.json의 policy 항목이 올바른 객체 형식이 아닙니다.");
            }

            if (!TryReadBoolFlag(policyElement, "requireApprovalForCreate", out var requireCreate, out var err1))
            {
                return (null, err1);
            }

            if (!TryReadBoolFlag(policyElement, "requireApprovalForDelete", out var requireDelete, out var err2))
            {
                return (null, err2);
            }

            if (!TryReadBoolFlag(policyElement, "silentUpdate", out var silentUpdate, out var err3))
            {
                return (null, err3);
            }

            if (!TryReadBoolFlag(policyElement, "autoReadSoulAndMemory", out var autoRead, out var err4))
            {
                return (null, err4);
            }

            return (new BotPolicySnapshot(requireCreate, requireDelete, silentUpdate, autoRead), null);
        }
        catch (Exception ex)
        {
            return (null, $"bot.json 정책을 읽지 못했습니다: {ex.Message}");
        }
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadBoolFlag(
        JsonElement policyElement,
        string propertyName,
        out bool value,
        out string? errorMessage)
    {
        if (!TryGetJsonPropertyIgnoreCase(policyElement, propertyName, out var prop))
        {
            value = false;
            errorMessage = null;
            return true;
        }

        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            errorMessage = null;
            return true;
        }

        value = false;
        errorMessage = $"bot.json policy.{propertyName} 값이 불리언 형식이 아닙니다.";
        return false;
    }

    private static void WriteIfMissing(
        string filePath,
        string content,
        List<string> created,
        List<string> preserved)
    {
        if (File.Exists(filePath))
        {
            preserved.Add(filePath);
            return;
        }

        File.WriteAllText(filePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        created.Add(filePath);
    }

    private static string BuildBotJson(BotModel bot, string harnessPath)
    {
        var document = new
        {
            id = bot.Id,
            name = bot.Name,
            role = bot.Role,
            rolePreset = bot.RolePreset.ToString(),
            agentType = bot.AgentBadge,
            description = bot.Description,
            harnessPath,
            policy = new
            {
                requireApprovalForCreate = true,
                requireApprovalForDelete = true,
                silentUpdate = true,
                autoReadSoulAndMemory = true
            }
        };

        return JsonSerializer.Serialize(document, JsonOptions);
    }

    private static string BuildMemoryTemplate(BotModel bot)
    {
        var today = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        return $"""
            # Memory — {bot.Name}

            > 이 파일은 `{bot.Name}`의 지속 컨텍스트와 핵심 결정 사항을 날짜별로 기록합니다.
            > 상세 작업 로그는 `memory/YYYY-MM-DD.md` 하위 파일로 분리해 보관할 수 있습니다.

            ## {today}
            - 하네스 초기 스캐폴딩 완료 (`{bot.RolePreset}` · `{bot.AgentBadge}`)
            - 역할: {bot.Role}
            """;
    }

    private static string BuildAgentsTemplate(BotModel bot)
    {
        return $"""
            # AGENTS — {bot.Name}

            이 하네스 폴더에서 세션을 시작할 때 에이전트는 아래 순서로 컨텍스트를 읽어야 합니다.

            1. `SOUL.md` — 봇의 정체성, 역할 프리셋(`{bot.RolePreset}`), 작업 원칙 확인
            2. `MEMORY.md` 및 `memory/` — 최근 결정 사항, 제약, 이어받을 작업 맥락 확인
            3. `skills/` — 프로젝트 전용 스킬 및 체크리스트 로드
            4. `bot.json` — 연결 에이전트(`{bot.AgentBadge}`)와 기본 승인 정책 확인

            ## 작업 규칙
            - 중요한 설계 결정이나 회귀 위험 요소는 작업 종료 전 `MEMORY.md`에 짧게 남깁니다.
            - 봇 생성·삭제 요청은 AgentIde 로컬 API의 승인 제안 엔드포인트를 통해 오너 확인을 받습니다.
            """;
    }
}
