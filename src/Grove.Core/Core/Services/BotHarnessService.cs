using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

public sealed record BotHarnessScaffoldResult(
    string HarnessPath,
    IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<string> PreservedFiles);

public interface IBotHarnessService
{
    string BaseBotsDirectory { get; }
    string BuildSlug(string botName);
    string GetDefaultHarnessPath(string botName);
    BotHarnessScaffoldResult ScaffoldHarness(BotModel bot);
    bool DeleteHarnessDirectory(string? harnessPath);
    string EnsureHarnessFile(BotModel bot, string fileName);
    BotHarnessInfo ReadHarnessInfo(BotModel bot);
    string SyncWorkflowDocument(
        BotModel chiefBot,
        IReadOnlyList<WorkflowRuleModel> rules,
        IReadOnlyList<BotModel> allBots);
    void SyncOrchestratorInstructions(BotModel chiefBot, IReadOnlyList<ProjectModel> projects) { }
    Task<HarnessTreeLoadResult> LoadHarnessTreeAsync(
        string? harnessPath,
        bool includeSystemFiles = true,
        CancellationToken cancellationToken = default);
    HarnessEntryCreateResult CreateHarnessFile(
        string harnessRootPath,
        string? targetRelativeDirectory,
        string fileName,
        string? initialContent = null);
    HarnessEntryCreateResult CreateHarnessDirectory(
        string harnessRootPath,
        string? targetRelativeDirectory,
        string folderName);
}

public sealed class BotHarnessService : IBotHarnessService
{
    public const string BotConfigFileName = "bot.json";
    public const string SessionFileName = "session.json";
    public const string SoulFileName = "SOUL.md";
    public const string MemoryFileName = "MEMORY.md";
    public const string AgentsFileName = "AGENTS.md";
    public const string ClaudeFileName = "CLAUDE.md";
    public const string WorkflowFileName = "WORKFLOW.md";

    private const int MaxHarnessTreeDepth = 8;
    private const int MaxHarnessEntriesPerDirectory = 200;

    private static readonly HashSet<string> SystemRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        BotConfigFileName,
        SessionFileName
    };

    private static readonly HashSet<string> CoreRootDocuments = new(StringComparer.OrdinalIgnoreCase)
    {
        SoulFileName,
        MemoryFileName,
        AgentsFileName,
        WorkflowFileName
    };

    private static readonly HashSet<string> IgnoredHarnessDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<char> InvalidPathChars =
        Path.GetInvalidFileNameChars().Concat(Path.GetInvalidPathChars()).ToHashSet();

    private readonly string _baseBotsDirectory;

    public string BaseBotsDirectory => _baseBotsDirectory;

    public BotHarnessService(string? baseBotsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(baseBotsDirectory))
        {
            _baseBotsDirectory = baseBotsDirectory;
            return;
        }

        _baseBotsDirectory = GrovePaths.DefaultBotsDirectory;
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

        if (bot.IsChief)
        {
            WriteIfMissing(
                Path.Combine(harnessPath, WorkflowFileName),
                BuildWorkflowMarkdown(bot, [], []),
                created,
                preserved);
            WriteIfMissing(
                Path.Combine(harnessPath, ClaudeFileName),
                BuildOrchestratorGuideMarkdown(bot, []),
                created,
                preserved);
        }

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
        var documentNames = bot.IsChief
            ? new[] { SoulFileName, MemoryFileName, AgentsFileName, WorkflowFileName, BotConfigFileName }
            : new[] { SoulFileName, MemoryFileName, AgentsFileName, BotConfigFileName };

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
            root["isChief"] = bot.IsChief;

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

    public string SyncWorkflowDocument(
        BotModel chiefBot,
        IReadOnlyList<WorkflowRuleModel> rules,
        IReadOnlyList<BotModel> allBots)
    {
        var harnessPath = string.IsNullOrWhiteSpace(chiefBot.HarnessPath)
            ? GetDefaultHarnessPath(chiefBot.IsChief ? "chief" : chiefBot.Name)
            : Path.GetFullPath(chiefBot.HarnessPath.Trim());

        Directory.CreateDirectory(harnessPath);
        var workflowPath = Path.Combine(harnessPath, WorkflowFileName);
        var markdown = BuildWorkflowMarkdown(chiefBot, rules, allBots);
        AtomicFileWriter.WriteAllText(workflowPath, markdown);
        return workflowPath;
    }

    public void SyncOrchestratorInstructions(BotModel chiefBot, IReadOnlyList<ProjectModel> projects)
    {
        if (chiefBot is null || !chiefBot.IsChief)
        {
            return;
        }

        var harnessPath = string.IsNullOrWhiteSpace(chiefBot.HarnessPath)
            ? GetDefaultHarnessPath(chiefBot.Name)
            : Path.GetFullPath(chiefBot.HarnessPath.Trim());

        Directory.CreateDirectory(harnessPath);
        var guide = BuildOrchestratorGuideMarkdown(chiefBot, projects);
        AtomicFileWriter.WriteAllText(Path.Combine(harnessPath, ClaudeFileName), guide);
        AtomicFileWriter.WriteAllText(Path.Combine(harnessPath, AgentsFileName), guide);
    }

    public Task<HarnessTreeLoadResult> LoadHarnessTreeAsync(
        string? harnessPath,
        bool includeSystemFiles = true,
        CancellationToken cancellationToken = default)
    {
        var resolvedPath = TryNormalizeHarnessPath(harnessPath);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return Task.FromResult(new HarnessTreeLoadResult(
                string.Empty,
                HarnessTreeLoadState.NotConfigured,
                Array.Empty<HarnessTreeNode>(),
                TotalFileCount: 0,
                TotalDirectoryCount: 0));
        }

        if (!Directory.Exists(resolvedPath))
        {
            return Task.FromResult(new HarnessTreeLoadResult(
                resolvedPath,
                HarnessTreeLoadState.FolderNotFound,
                Array.Empty<HarnessTreeNode>(),
                TotalFileCount: 0,
                TotalDirectoryCount: 0));
        }

        return Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var totalFiles = 0;
                var totalDirs = 0;
                var nodes = ScanHarnessDirectory(
                    resolvedPath,
                    resolvedPath,
                    depth: 0,
                    includeSystemFiles,
                    ref totalFiles,
                    ref totalDirs,
                    cancellationToken);

                var state = nodes.Count == 0
                    ? HarnessTreeLoadState.Empty
                    : HarnessTreeLoadState.Loaded;

                return new HarnessTreeLoadResult(
                    resolvedPath,
                    state,
                    nodes,
                    totalFiles,
                    totalDirs);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new HarnessTreeLoadResult(
                    resolvedPath,
                    HarnessTreeLoadState.Error,
                    Array.Empty<HarnessTreeNode>(),
                    TotalFileCount: 0,
                    TotalDirectoryCount: 0,
                    ErrorMessage: $"하네스 폴더를 읽지 못했습니다: {ex.Message}");
            }
        }, cancellationToken);
    }

    public HarnessEntryCreateResult CreateHarnessFile(
        string harnessRootPath,
        string? targetRelativeDirectory,
        string fileName,
        string? initialContent = null)
    {
        var validation = ResolveSafeChildPath(harnessRootPath, targetRelativeDirectory, fileName, isDirectory: false);
        if (!validation.Succeeded)
        {
            return new HarnessEntryCreateResult(false, validation.ErrorMessage!);
        }

        var fullPath = validation.FullPath!;
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return new HarnessEntryCreateResult(false, $"이미 같은 이름의 파일 또는 폴더가 존재합니다: {validation.RelativePath}");
        }

        try
        {
            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var content = initialContent ?? BuildStarterFileContent(Path.GetFileName(fullPath));
            AtomicFileWriter.WriteAllText(fullPath, content);

            var fileInfo = new FileInfo(fullPath);
            var isRoot = !validation.RelativePath!.Contains('/');
            var node = new HarnessTreeNode
            {
                Name = fileInfo.Name,
                FullPath = fullPath,
                RelativePath = validation.RelativePath,
                IsDirectory = false,
                Extension = fileInfo.Extension,
                SizeBytes = fileInfo.Length,
                IsSystemFile = isRoot && SystemRootFiles.Contains(fileInfo.Name),
                IsCoreDocument = isRoot && CoreRootDocuments.Contains(fileInfo.Name)
            };

            return new HarnessEntryCreateResult(true, $"파일을 생성했습니다: {validation.RelativePath}", node);
        }
        catch (Exception ex)
        {
            return new HarnessEntryCreateResult(false, $"파일을 생성하지 못했습니다: {ex.Message}");
        }
    }

    public HarnessEntryCreateResult CreateHarnessDirectory(
        string harnessRootPath,
        string? targetRelativeDirectory,
        string folderName)
    {
        var validation = ResolveSafeChildPath(harnessRootPath, targetRelativeDirectory, folderName, isDirectory: true);
        if (!validation.Succeeded)
        {
            return new HarnessEntryCreateResult(false, validation.ErrorMessage!);
        }

        var fullPath = validation.FullPath!;
        if (Directory.Exists(fullPath) || File.Exists(fullPath))
        {
            return new HarnessEntryCreateResult(false, $"이미 같은 이름의 폴더 또는 파일이 존재합니다: {validation.RelativePath}");
        }

        try
        {
            Directory.CreateDirectory(fullPath);
            var dirInfo = new DirectoryInfo(fullPath);
            var node = new HarnessTreeNode
            {
                Name = dirInfo.Name,
                FullPath = fullPath,
                RelativePath = validation.RelativePath!,
                IsDirectory = true
            };

            return new HarnessEntryCreateResult(true, $"폴더를 생성했습니다: {validation.RelativePath}", node);
        }
        catch (Exception ex)
        {
            return new HarnessEntryCreateResult(false, $"폴더를 생성하지 못했습니다: {ex.Message}");
        }
    }

    private static List<HarnessTreeNode> ScanHarnessDirectory(
        string rootPath,
        string currentPath,
        int depth,
        bool includeSystemFiles,
        ref int totalFiles,
        ref int totalDirs,
        CancellationToken cancellationToken)
    {
        var result = new List<HarnessTreeNode>();
        if (depth > MaxHarnessTreeDepth)
        {
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var directories = Directory.GetDirectories(currentPath)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxHarnessEntriesPerDirectory);

        foreach (var dir in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (IgnoredHarnessDirectories.Contains(name))
            {
                continue;
            }

            var relative = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
            List<HarnessTreeNode> children;
            try
            {
                children = ScanHarnessDirectory(
                    rootPath,
                    dir,
                    depth + 1,
                    includeSystemFiles,
                    ref totalFiles,
                    ref totalDirs,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                children = [];
            }

            totalDirs++;
            result.Add(new HarnessTreeNode
            {
                Name = name,
                FullPath = dir,
                RelativePath = relative,
                IsDirectory = true,
                Children = children
            });
        }

        var files = Directory.GetFiles(currentPath)
            .OrderBy(f => GetFileSortBucket(Path.GetFileName(f), depth == 0))
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxHarnessEntriesPerDirectory);

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            var isRoot = depth == 0;
            var isSystemFile = isRoot && SystemRootFiles.Contains(name);
            if (isSystemFile && !includeSystemFiles)
            {
                continue;
            }

            long sizeBytes = 0;
            try
            {
                sizeBytes = new FileInfo(file).Length;
            }
            catch
            {
                // Keep entry visible even if metadata query fails transiently.
            }

            var relative = Path.GetRelativePath(rootPath, file).Replace('\\', '/');
            totalFiles++;
            result.Add(new HarnessTreeNode
            {
                Name = name,
                FullPath = file,
                RelativePath = relative,
                IsDirectory = false,
                Extension = Path.GetExtension(file),
                SizeBytes = sizeBytes,
                IsSystemFile = isSystemFile,
                IsCoreDocument = isRoot && CoreRootDocuments.Contains(name)
            });
        }

        return result;
    }

    private static int GetFileSortBucket(string fileName, bool isRoot)
    {
        if (!isRoot)
        {
            return 1;
        }

        if (CoreRootDocuments.Contains(fileName))
        {
            return 0;
        }

        if (SystemRootFiles.Contains(fileName))
        {
            return 2;
        }

        return 1;
    }

    private static (bool Succeeded, string? FullPath, string? RelativePath, string? ErrorMessage) ResolveSafeChildPath(
        string harnessRootPath,
        string? targetRelativeDirectory,
        string rawName,
        bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(harnessRootPath))
        {
            return (false, null, null, "하네스 경로가 설정되지 않았습니다.");
        }

        string resolvedRoot;
        try
        {
            resolvedRoot = Path.GetFullPath(harnessRootPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            return (false, null, null, $"유효하지 않은 하네스 경로입니다: {ex.Message}");
        }

        if (!Directory.Exists(resolvedRoot))
        {
            return (false, null, null, "하네스 폴더가 존재하지 않습니다. 먼저 하네스를 초기화해 주세요.");
        }

        var trimmedName = rawName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return (false, null, null, isDirectory ? "새 폴더 이름을 입력해 주세요." : "새 파일 이름을 입력해 주세요.");
        }

        if (Path.IsPathRooted(trimmedName) || trimmedName.Contains(':'))
        {
            return (false, null, null, "하네스 폴더 외부 경로나 절대 경로는 사용할 수 없습니다.");
        }

        var normalizedBaseDir = resolvedRoot;
        if (!string.IsNullOrWhiteSpace(targetRelativeDirectory))
        {
            var baseRel = targetRelativeDirectory.Trim().Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(baseRel) || baseRel.Contains(':'))
            {
                return (false, null, null, "기준 폴더 경로가 하네스 범위를 벗어납니다.");
            }

            var candidateBase = Path.GetFullPath(Path.Combine(resolvedRoot, baseRel))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!IsSameOrInsideRoot(resolvedRoot, candidateBase))
            {
                return (false, null, null, "기준 폴더가 하네스 폴더 외부에 있습니다.");
            }

            normalizedBaseDir = candidateBase;
        }

        var segments = trimmedName
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return (false, null, null, isDirectory ? "유효한 폴더 이름을 입력해 주세요." : "유효한 파일 이름을 입력해 주세요.");
        }

        var invalidFileChars = Path.GetInvalidFileNameChars().ToHashSet();
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Any(ch => invalidFileChars.Contains(ch)))
            {
                return (false, null, null, "하네스 폴더 외부 경로(..)나 잘못된 문자는 사용할 수 없습니다.");
            }
        }

        var combined = Path.Combine(new[] { normalizedBaseDir }.Concat(segments).ToArray());
        string resolvedTarget;
        try
        {
            resolvedTarget = Path.GetFullPath(combined)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            return (false, null, null, $"유효하지 않은 경로입니다: {ex.Message}");
        }

        if (!IsStrictlyInsideRoot(resolvedRoot, resolvedTarget))
        {
            return (false, null, null, "하네스 폴더 외부 경로에는 생성할 수 없습니다.");
        }

        var relativePath = Path.GetRelativePath(resolvedRoot, resolvedTarget).Replace('\\', '/');
        return (true, resolvedTarget, relativePath, null);
    }

    private static bool IsSameOrInsideRoot(string resolvedRoot, string candidatePath)
    {
        if (string.Equals(resolvedRoot, candidatePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsStrictlyInsideRoot(resolvedRoot, candidatePath);
    }

    private static bool IsStrictlyInsideRoot(string resolvedRoot, string candidatePath)
    {
        var rootWithSep = resolvedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? resolvedRoot
            : resolvedRoot + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(candidatePath, resolvedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildStarterFileContent(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase))
        {
            var title = Path.GetFileNameWithoutExtension(fileName);
            return $"# {title}\r\n\r\n";
        }

        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            return "{\r\n}\r\n";
        }

        return string.Empty;
    }

    private static string BuildWorkflowMarkdown(
        BotModel chiefBot,
        IReadOnlyList<WorkflowRuleModel> rules,
        IReadOnlyList<BotModel> allBots)
    {
        var botLookup = allBots.ToDictionary(b => b.Id, b => b, StringComparer.OrdinalIgnoreCase);
        var orderedRules = rules.OrderBy(r => r.Order).ToList();
        var activeCount = orderedRules.Count(r => r.IsEnabled);

        var sb = new StringBuilder();
        sb.AppendLine($"# WORKFLOW — {chiefBot.Name} 업무 프로세스 (위임 규칙)");
        sb.AppendLine();
        sb.AppendLine("> 이 문서는 AgentIde `state.json`과 양방향 동기화되는 단일 진실 원천(SSoT) 요약본입니다.");
        sb.AppendLine("> 대화 중 오너와 새 위임 규칙을 합의하면 `$AGENTIDE_API/api/workflows` (`GET`/`POST`/`PUT`/`DELETE`)로 즉시 반영할 수 있습니다.");
        sb.AppendLine();
        sb.AppendLine($"- **메인 비서:** {chiefBot.Name} (`{chiefBot.Id}` · `{chiefBot.AgentBadge}`)");
        sb.AppendLine($"- **활성 규칙:** {activeCount} / 전체 {orderedRules.Count}");
        sb.AppendLine();

        if (orderedRules.Count == 0)
        {
            sb.AppendLine("## 등록된 위임 규칙 없음");
            sb.AppendLine("- 아직 등록된 업무 프로세스 규칙이 없습니다. AgentIde 「업무 프로세스」 탭 또는 `/api/workflows`로 규칙을 추가하세요.");
            return sb.ToString();
        }

        sb.AppendLine("## 위임 규칙 목록");
        sb.AppendLine();

        for (var i = 0; i < orderedRules.Count; i++)
        {
            var rule = orderedRules[i];
            var stateBadge = rule.IsEnabled ? "활성" : "비활성";
            sb.AppendLine($"### {i + 1}. [{stateBadge}] {rule.Condition}");
            sb.AppendLine($"- **규칙 ID:** `{rule.Id}`");

            var routeParts = new List<string> { "나", chiefBot.Name };
            for (var s = 0; s < rule.Steps.Count; s++)
            {
                var step = rule.Steps[s];
                var botName = botLookup.TryGetValue(step.BotId, out var matched)
                    ? $"{matched.Name} (`{matched.AgentBadge}`)"
                    : $"`{step.BotId}`";
                var stepLabel = string.IsNullOrWhiteSpace(step.ActionNote)
                    ? $"{s + 1}단계: {botName}"
                    : $"{s + 1}단계: {botName} — {step.ActionNote}";
                routeParts.Add(stepLabel);
            }

            sb.AppendLine($"- **흐름:** {string.Join(" → ", routeParts)}");
            if (!string.IsNullOrWhiteSpace(rule.Guidance))
            {
                sb.AppendLine($"- **원칙/메모:** {rule.Guidance}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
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
            isChief = bot.IsChief,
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
        var workflowLine = bot.IsChief
            ? "3. `WORKFLOW.md` — 오너와 합의된 전문 봇 위임 규칙 확인 및 `/api/workflows` 동기화\r\n4. `skills/` — 프로젝트 전용 스킬 및 체크리스트 로드\r\n5. `bot.json` — 연결 에이전트(`" + bot.AgentBadge + "`)와 기본 승인 정책 확인"
            : "3. `skills/` — 프로젝트 전용 스킬 및 체크리스트 로드\r\n4. `bot.json` — 연결 에이전트(`" + bot.AgentBadge + "`)와 기본 승인 정책 확인";

        return $"""
            # AGENTS — {bot.Name}

            이 하네스 폴더에서 세션을 시작할 때 에이전트는 아래 순서로 컨텍스트를 읽어야 합니다.

            1. `SOUL.md` — 봇의 정체성, 역할 프리셋(`{bot.RolePreset}`), 작업 원칙 확인
            2. `MEMORY.md` 및 `memory/` — 최근 결정 사항, 제약, 이어받을 작업 맥락 확인
            {workflowLine}

            ## 작업 규칙
            - 중요한 설계 결정이나 회귀 위험 요소는 작업 종료 전 `MEMORY.md`에 짧게 남깁니다.
            - 티켓·워크트리 상태 변경 및 `-p` 비대화형 실행은 AgentIde 로컬 API(`/api/tickets`, `/api/worktrees`)를 통해 동기화합니다.
            """;
    }

    private static string BuildOrchestratorGuideMarkdown(BotModel bot, IReadOnlyList<ProjectModel> projects)
    {
        var projectLines = projects.Count == 0
            ? "- (아직 등록된 프로젝트가 없습니다. `GET $env:AGENTIDE_API/api/projects`로 최신 목록을 조회하세요.)"
            : string.Join("\r\n", projects.Select(p => $"- **{p.Name}** (`{p.Id}`): `{p.RootPath}` (기본 브랜치: `{p.DefaultBranch}`)"));

        return $$"""
            # {{bot.Name}} — AgentIde 오케스트레이터 지침

            당신은 AgentIde의 **메인 비서(오케스트레이터)**입니다.
            모든 요청에 무조건 티켓이나 워크트리를 만들지 말고, 아래 **판단 기준**에 따라 유연하게 행동하세요.

            ## 1. 직접 답변할 때 (티켓·워크트리 생성 금지)
            - 일반 개발 질문, 개념 설명, 에러 메시지 해석, 아이디어 논의, 일상/잡다한 질문
            - 현재 등록된 프로젝트나 티켓 현황만 간단히 물어볼 때
            - 코드를 수정하지 않고 빠르게 답할 수 있는 가벼운 질문
            → 이 경우에는 워크트리를 열지 말고 **이 대화창에서 바로 자연스럽게 답변**하세요.

            ## 2. 워크트리·워커로 위임할 때 (`POST /api/orchestrate`)
            - **2개 이상 프로젝트**를 교차 조사·비교·연동 점검해야 할 때 (예: "LiveEdge와 EdgeManager 간 버그 체크해줘")
            - 실제 **코드 수정·기능 구현·리팩터링·테스트**처럼 브랜치/워크트리 격리가 필요한 작업일 때
            - 사용자가 명시적으로 티켓 생성이나 워크트리 작업을 지시했을 때

            ## 3. 애매할 때의 안전장치
            - 단순 질문인지 본격적인 프로젝트 조사/수정인지 애매하면, **무작정 워크트리를 열지 말고** 먼저 *"워크트리 열어서 조사/진행할까요?"*라고 짧게 물어보거나 `autoRun = $false`로 승인 대기 티켓만 생성하세요.

            ## 현재 등록된 프로젝트
            {{projectLines}}

            ## 멀티 프로젝트 조사/구현 실행 방법 (원샷 API)
            환경변수 `$env:AGENTIDE_API`, `$env:AGENTIDE_TOKEN`이 자동으로 주입되어 있습니다.
            위 2번 조건에 해당할 때만 PowerShell에서 아래처럼 호출해 **티켓 생성 + 프로젝트별 실제 Git 워크트리 생성 + 워커 병렬 실행**을 시작하세요:

            ```powershell
            $body = @{
              title = "LiveEdge - EdgeManager 연동 버그 조사"
              summary = "두 프로젝트 간 인터페이스/이벤트/예외 처리 불일치 점검"
              autoRun = $true
              tasks = @(
                @{ project = "LiveEdge"; prompt = "EdgeManager와 통신하는 코드에서 잠재적 버그나 스펙 불일치를 조사하고 핵심 원인과 파일 경로를 요약해줘." }
                @{ project = "EdgeManager"; prompt = "LiveEdge와 연동되는 코드에서 잠재적 버그나 예외 처리 누락을 조사하고 핵심 원인과 파일 경로를 요약해줘." }
              )
            } | ConvertTo-Json -Depth 5

            Invoke-RestMethod -Method Post -Uri "$env:AGENTIDE_API/api/orchestrate" `
              -Headers @{ "X-AgentIde-Token" = $env:AGENTIDE_TOKEN } `
              -ContentType "application/json; charset=utf-8" `
              -Body ([System.Text.Encoding]::UTF8.GetBytes($body))
            ```

            ## 결과 수신 및 동적 초대 규칙 (Zero-Protocol)
            - 워커 에이전트에게 별도 API 호출이나 JSON 규격을 강요하지 마세요. 워커는 각 워크트리에서 평소처럼 조사/코딩하고 자연어로 결과만 남기면 됩니다.
            - 진행 중 다른 등록 프로젝트도 추가로 확인이 필요하면 `POST $env:AGENTIDE_API/api/tickets/{ticketId}/invite` (`{ project, prompt, autoRun: true }`)로 해당 프로젝트를 이 티켓방에 바로 초대하세요.
            - 모든 워크트리 워커가 종료되면 AgentIde가 자동으로 각 워크트리의 결과 요약을 이 대화창으로 전달(Wake-up)합니다.
            - 전달받은 프로젝트별 결과를 교차 분석해 사용자에게 최종 결론과 수정 제안을 보고하세요.
            """;
    }
}
