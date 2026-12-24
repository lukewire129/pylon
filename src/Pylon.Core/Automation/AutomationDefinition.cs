using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;

namespace Pylon.Core.Automation;

/// <summary>What the agent may do in an unattended run. Nobody is there to answer a permission question.</summary>
public enum AutomationPermission
{
    /// <summary>The file editing tools and the shell are switched off: it can read and answer, nothing else.</summary>
    Read,
    /// <summary>May edit files in the execution folder (including memory). Shell commands follow the user's own agent settings.</summary>
    Edit,
    /// <summary>Every permission check is skipped.</summary>
    Full
}

/// <summary>
/// One automation: the file <c>&lt;name&gt;.md</c> directly under Pylon's automations folder (<c>~/.pylon/automations/</c>).
/// The text under the header is the prompt the agent is run with. <see cref="Hash"/> is what the user approves: any edit
/// of the file (prompt, schedule, permission, agent, bot, or workspace) makes it a new, unapproved automation.
/// Execution context is chosen independently:
/// - <see cref="Workspace"/> set: opens that workspace's terminal and starts the agent there.
/// - <see cref="BotFolder"/> set: runs unattended inside that pinned scratch pad's folder using its SOUL/MEMORY.
/// - Neither set: runs unattended in a standalone memory folder under <c>&lt;StorageRoot&gt;/.memory/&lt;name&gt;/</c>.
/// </summary>
public sealed record AutomationDefinition(
    string StorageRoot,
    string Name,
    string FilePath,
    string Prompt,
    AutomationSchedule Schedule,
    AutomationPermission Permission,
    TimeSpan Timeout,
    string Hash,
    string? Error,
    string? Workspace = null,
    AutomationMissedPolicy MissedPolicy = AutomationMissedPolicy.CatchUp,
    string? CheckPath = null,
    int? MaxRunsPerDay = null,
    string? BotFolder = null,
    string? Agent = null)
{
    public bool IsValid => Error is null;

    /// <summary>Runs in a workspace's terminal rather than unattended.</summary>
    public bool RunsInWorkspace => Workspace is not null;

    /// <summary>Runs unattended inside a pinned scratch pad (assistant bot) folder using its SOUL/MEMORY.</summary>
    public bool UsesBot => !RunsInWorkspace && BotFolder is not null;

    /// <summary>Runs unattended in its own standalone memory folder (no bot or workspace attached).</summary>
    public bool IsStandalone => !RunsInWorkspace && BotFolder is null;

    /// <summary>Key of this automation in Pylon's own records (kept in ~/.pylon/automations.json).</summary>
    public string Key => $"{WorkspacePath.Normalize(StorageRoot).ToLowerInvariant()}|{Name.ToLowerInvariant()}";

    /// <summary>Folder where the agent runs (or where standalone memory lives).</summary>
    public string ExecutionDirectory => RunsInWorkspace
        ? Workspace!
        : UsesBot
            ? BotFolder!
            : AutomationFiles.StandaloneMemoryFolder(StorageRoot, Name);

    /// <summary>Base directory for resolving a relative <see cref="CheckPath"/> script.</summary>
    public string CheckBaseDirectory => RunsInWorkspace
        ? Workspace!
        : UsesBot
            ? BotFolder!
            : StorageRoot;

    /// <summary>Effective agent key: explicit frontmatter <c>agent</c>, else linked bot's agent, else <c>claude</c>.</summary>
    public string ResolveAgent()
    {
        if (!string.IsNullOrWhiteSpace(Agent))
        {
            return AutomationFiles.NormalizeAgentKey(Agent) ?? "claude";
        }

        if (!string.IsNullOrWhiteSpace(BotFolder))
        {
            return AutomationFiles.NormalizeAgentKey(ScratchFolder.ReadInfo(BotFolder)?.Agent) ?? "claude";
        }

        return "claude";
    }

    public string PermissionText => Permission switch
    {
        AutomationPermission.Read => "읽기만 (파일을 고치지 않고 명령도 실행하지 않음)",
        AutomationPermission.Full => "전체 허용 (확인 없이 모든 작업)",
        _ => RunsInWorkspace
            ? "편집 (작업공간의 파일을 고칠 수 있음)"
            : UsesBot
                ? "편집 (비서봇 폴더의 파일을 고칠 수 있음)"
                : "편집 (자동화 폴더의 파일을 고칠 수 있음)"
    };

    /// <summary>Where it runs, in words for the user.</summary>
    public string PlaceText => RunsInWorkspace
        ? $"작업공간 터미널 ({Workspace})"
        : UsesBot
            ? $"비서봇 ({ScratchFolder.DisplayName(BotFolder!)})"
            : "독립 실행 (화면 없이 실행)";
}

/// <summary>What the automation editor holds: everything a file says, as values instead of text.</summary>
public sealed record AutomationDraft(
    string Name,
    AutomationSchedule Schedule,
    AutomationPermission Permission,
    TimeSpan Timeout,
    string? Workspace,
    string Prompt,
    AutomationMissedPolicy MissedPolicy = AutomationMissedPolicy.CatchUp,
    string? CheckPath = null,
    int? MaxRunsPerDay = null,
    string? BotFolder = null,
    string? Agent = null)
{
    public static AutomationDraft From(AutomationDefinition definition) =>
        new(definition.Name, definition.Schedule, definition.Permission, definition.Timeout, definition.Workspace, definition.Prompt,
            definition.MissedPolicy, definition.CheckPath, definition.MaxRunsPerDay, definition.BotFolder, definition.Agent);
}

public static partial class AutomationFiles
{
    public const string FolderName = "automations";
    public const string RunsFolderName = ".runs";
    public const string StandaloneMemoryFolderName = ".memory";
    public const int MaxNameLength = 60;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(60);
    private const int MaxFiles = 100;
    private const long MaxFileBytes = 64 * 1024;

    private static readonly HashSet<char> ForbiddenNameChars = new(
        Path.GetInvalidFileNameChars().Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|']));

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex(@"^(\d{1,3})\s*(m|min|h)$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeoutRegex();

    /// <summary>Legacy folder path inside a bot folder (<c>&lt;botFolder&gt;/automations</c>), used for migration.</summary>
    public static string FolderOf(string botFolder) => Path.Combine(botFolder, FolderName);

    /// <summary>Standalone working/memory directory for an automation without a linked bot or workspace.</summary>
    public static string StandaloneMemoryFolder(string storageRoot, string automationName) =>
        Path.Combine(storageRoot, StandaloneMemoryFolderName, automationName);

    /// <summary>Normalizes a supported unattended automation agent key, or returns null when unrecognized.</summary>
    public static string? NormalizeAgentKey(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "" => null,
            "claude" or "claude-code" => "claude",
            "codex" or "openai-codex" => "codex",
            "agy" or "antigravity" or "antigravity-cli" => "agy",
            _ => null
        };

    /// <summary>
    /// Validates an automation name (used as the markdown filename stem).
    /// Allows Korean, Unicode, uppercase/lowercase ASCII, digits, spaces, '-', '_', etc., while blocking
    /// filesystem-unsafe characters, leading/trailing dots, and Windows reserved device names.
    /// </summary>
    public static bool IsValidName(string? name) => ValidateName(name) is null;

    public static string? ValidateName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "자동화 이름을 적어 주세요.";
        }

        if (trimmed.Length > MaxNameLength)
        {
            return $"자동화 이름은 {MaxNameLength}자 이하로 적어 주세요.";
        }

        if (trimmed.StartsWith('.') || trimmed.EndsWith('.'))
        {
            return "자동화 이름은 '.'으로 시작하거나 끝날 수 없습니다.";
        }

        if (trimmed.Any(ch => char.IsControl(ch) || ForbiddenNameChars.Contains(ch)))
        {
            return @"자동화 이름에 파일명으로 쓸 수 없는 문자(\ / : * ? "" < > |)가 포함되어 있습니다.";
        }

        var baseName = trimmed.Split('.')[0].Trim();
        if (WindowsReservedNames.Contains(baseName))
        {
            return $"'{trimmed}'은(는) Windows 예약어라 이름으로 쓸 수 없습니다.";
        }

        return null;
    }

    /// <summary>Every <c>*.md</c> directly under Pylon's standalone automations folder.</summary>
    public static IReadOnlyList<AutomationDefinition> ScanStandalone(string automationsRoot) =>
        ScanDirectory(storageRoot: automationsRoot, scanFolder: automationsRoot);

    /// <summary>Legacy scan: every <c>*.md</c> directly under <c>&lt;botFolder&gt;/automations</c>.</summary>
    public static IReadOnlyList<AutomationDefinition> Scan(string botFolder) =>
        ScanDirectory(storageRoot: botFolder, scanFolder: FolderOf(botFolder));

    private static IReadOnlyList<AutomationDefinition> ScanDirectory(string storageRoot, string scanFolder)
    {
        var result = new List<AutomationDefinition>();
        try
        {
            if (!Directory.Exists(scanFolder))
            {
                return result;
            }

            foreach (var file in Directory.EnumerateFiles(scanFolder, "*.md").Order(StringComparer.OrdinalIgnoreCase).Take(MaxFiles))
            {
                try
                {
                    var info = new FileInfo(file);
                    result.Add(info.Length > MaxFileBytes
                        ? Invalid(storageRoot, file, $"파일이 너무 큽니다. ({MaxFileBytes / 1024}KB 이하)")
                        : Parse(storageRoot, file, File.ReadAllText(file)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Add(Invalid(storageRoot, file, $"파일을 읽을 수 없습니다: {ex.Message}"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder went away between the check and the listing: nothing to run.
        }

        return result;
    }

    public static AutomationDefinition Parse(string storageRoot, string filePath, string text)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\uFEFF').Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

        AutomationDefinition Fail(string error) =>
            new(storageRoot, name, filePath, string.Empty, AutomationSchedule.Manual, AutomationPermission.Edit, DefaultTimeout, hash, error);

        if (ValidateName(name) is { } nameError)
        {
            return Fail(nameError);
        }

        var schedule = AutomationSchedule.Manual;
        var permission = AutomationPermission.Edit;
        var timeout = DefaultTimeout;
        string? workspace = null;
        string? botFolder = null;
        string? agent = null;
        var missed = AutomationMissedPolicy.CatchUp;
        string? rawCheckPath = null;
        int? maxRunsPerDay = null;
        var body = normalized;

        // Optional header: lines of "key: value" between two "---" lines.
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
            if (end < 0)
            {
                return Fail("머리말을 닫는 '---' 줄이 없습니다.");
            }

            foreach (var raw in lines[1..end])
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    return Fail($"머리말의 '{line}' 줄을 읽을 수 없습니다. '항목: 값' 꼴로 적습니다.");
                }

                var key = line[..colon].Trim().ToLowerInvariant();
                var value = line[(colon + 1)..].Trim();
                switch (key)
                {
                    case "schedule":
                        if (!AutomationSchedule.TryParse(value, out schedule, out var scheduleError))
                        {
                            return Fail(scheduleError);
                        }

                        break;

                    case "permission":
                        switch (value.ToLowerInvariant())
                        {
                            case "read": permission = AutomationPermission.Read; break;
                            case "edit": permission = AutomationPermission.Edit; break;
                            case "full": permission = AutomationPermission.Full; break;
                            default: return Fail("permission은 read, edit, full 중 하나입니다.");
                        }

                        break;

                    case "timeout":
                        if (TimeoutRegex().Match(value) is not { Success: true } t)
                        {
                            return Fail("timeout은 10m, 1h 처럼 적습니다.");
                        }

                        var amount = int.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture);
                        timeout = t.Groups[2].Value.StartsWith('h') || t.Groups[2].Value.StartsWith('H')
                            ? TimeSpan.FromHours(amount)
                            : TimeSpan.FromMinutes(amount);
                        if (timeout < TimeSpan.FromMinutes(1) || timeout > MaxTimeout)
                        {
                            return Fail($"timeout은 1분에서 {MaxTimeout.TotalMinutes:0}분 사이여야 합니다.");
                        }

                        break;

                    case "workspace":
                        if (value.Length == 0)
                        {
                            break;
                        }

                        if (value.Any(char.IsControl) || !Path.IsPathFullyQualified(value))
                        {
                            return Fail(@"workspace에는 작업공간 폴더의 전체 경로를 적습니다. (예: C:\src\my-app)");
                        }

                        workspace = value;
                        break;

                    case "bot":
                        if (value.Length == 0)
                        {
                            break;
                        }

                        if (value.Any(char.IsControl) || !Path.IsPathFullyQualified(value))
                        {
                            return Fail(@"bot에는 비서봇(고정 낙서장) 폴더의 전체 경로를 적습니다.");
                        }

                        botFolder = value;
                        break;

                    case "agent":
                        if (value.Length == 0)
                        {
                            break;
                        }

                        if (NormalizeAgentKey(value) is not { } normalizedAgent)
                        {
                            return Fail("agent는 claude, codex, agy 중 하나입니다.");
                        }

                        agent = normalizedAgent;
                        break;

                    case "missed":
                        if (!AutomationMissedPolicyText.TryParse(value, out missed, out var missedError))
                        {
                            return Fail(missedError);
                        }

                        break;

                    case "check":
                        if (value.Length > 0)
                        {
                            rawCheckPath = value.Trim();
                        }

                        break;

                    case "max-runs":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var maxRuns) || maxRuns < 1 || maxRuns > 100)
                        {
                            return Fail("max-runs는 1에서 100 사이의 정수입니다.");
                        }

                        maxRunsPerDay = maxRuns;
                        break;

                    default:
                        // A misspelt "schedule" must not turn into "run never" without a word.
                        return Fail($"머리말에 모르는 항목이 있습니다: {key} (schedule, permission, timeout, agent, bot, workspace, missed, check, max-runs만 됩니다)");
                }
            }

            body = string.Join('\n', lines[(end + 1)..]).Trim();
        }

        if (workspace is not null && botFolder is not null)
        {
            return Fail("workspace와 bot은 함께 지정할 수 없습니다.");
        }

        string? checkPath = null;
        if (rawCheckPath is not null)
        {
            var checkBase = workspace ?? botFolder ?? storageRoot;
            if (AutomationCheckRunner.ResolveCheckPath(checkBase, rawCheckPath) is null)
            {
                return Fail("check에는 실행 폴더 안의 상대 경로만 적습니다. (예: checks/should-run.ps1)");
            }

            checkPath = rawCheckPath;
        }

        if (body.Length == 0)
        {
            return Fail("실행할 내용(프롬프트)이 비어 있습니다.");
        }

        return new AutomationDefinition(storageRoot, name, filePath, body, schedule, permission, timeout, hash, null,
            workspace, missed, checkPath, maxRunsPerDay, botFolder, agent);
    }

    /// <summary>The file text for what the user set in the automation editor. Parse reads it back to the same values.</summary>
    public static string Compose(AutomationDraft draft)
    {
        var text = new StringBuilder()
            .Append("---\n")
            .Append("schedule: ").Append(draft.Schedule.ToText()).Append('\n')
            .Append("permission: ").Append(draft.Permission.ToString().ToLowerInvariant()).Append('\n');
        if (draft.Timeout != DefaultTimeout)
        {
            text.Append("timeout: ").Append(((int)draft.Timeout.TotalMinutes).ToString(CultureInfo.InvariantCulture)).Append("m\n");
        }

        if (NormalizeAgentKey(draft.Agent) is { } normalizedAgent)
        {
            text.Append("agent: ").Append(normalizedAgent).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(draft.Workspace))
        {
            text.Append("workspace: ").Append(draft.Workspace.Trim()).Append('\n');
        }
        else if (!string.IsNullOrWhiteSpace(draft.BotFolder))
        {
            text.Append("bot: ").Append(draft.BotFolder.Trim()).Append('\n');
        }

        if (draft.MissedPolicy != AutomationMissedPolicy.CatchUp)
        {
            text.Append("missed: ").Append(AutomationMissedPolicyText.ToText(draft.MissedPolicy)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(draft.CheckPath))
        {
            text.Append("check: ").Append(draft.CheckPath.Trim()).Append('\n');
        }

        if (draft.MaxRunsPerDay is { } maxRuns)
        {
            text.Append("max-runs: ").Append(maxRuns.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return text.Append("---\n\n").Append(draft.Prompt.Replace("\r\n", "\n").Trim()).Append('\n').ToString();
    }

    /// <summary>
    /// Writes an automation directly under <paramref name="automationsRoot"/>. With <paramref name="previousName"/>
    /// it replaces that file (renaming it when the name changed).
    /// </summary>
    public static (AutomationDefinition? Definition, string? Error) SaveStandalone(string automationsRoot, AutomationDraft draft, string? previousName) =>
        SaveInto(storageRoot: automationsRoot, targetFolder: automationsRoot, draft, previousName);

    /// <summary>Legacy helper: writes into <c>&lt;botFolder&gt;/automations</c>.</summary>
    public static (AutomationDefinition? Definition, string? Error) Save(string botFolder, AutomationDraft draft, string? previousName) =>
        SaveInto(storageRoot: botFolder, targetFolder: FolderOf(botFolder), draft, previousName);

    private static (AutomationDefinition? Definition, string? Error) SaveInto(string storageRoot, string targetFolder, AutomationDraft draft, string? previousName)
    {
        var name = (draft.Name ?? string.Empty).Trim();
        if (ValidateName(name) is { } nameError)
        {
            return (null, nameError);
        }

        if (string.IsNullOrWhiteSpace(draft.Prompt))
        {
            return (null, "할 일을 적어 주세요.");
        }

        if (draft.Timeout < TimeSpan.FromMinutes(1) || draft.Timeout > MaxTimeout)
        {
            return (null, $"제한 시간은 1분에서 {MaxTimeout.TotalMinutes:0}분 사이여야 합니다.");
        }

        var file = Path.Combine(targetFolder, name + ".md");
        var renamed = previousName is not null && !string.Equals(previousName, name, StringComparison.OrdinalIgnoreCase);
        if ((previousName is null || renamed) && File.Exists(file))
        {
            return (null, $"'{name}' 자동화가 이미 있습니다. 다른 이름을 써 주세요.");
        }

        var text = Compose(draft with { Name = name });
        var definition = Parse(storageRoot, file, text);
        if (!definition.IsValid)
        {
            return (null, definition.Error);
        }

        try
        {
            Directory.CreateDirectory(targetFolder);
            File.WriteAllText(file, text, new UTF8Encoding(false));
            if (renamed)
            {
                var previousFile = Path.Combine(targetFolder, previousName + ".md");
                if (File.Exists(previousFile))
                {
                    File.Delete(previousFile);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"파일을 저장하지 못했습니다: {ex.Message}");
        }

        return (definition, null);
    }

    private static AutomationDefinition Invalid(string storageRoot, string filePath, string error) =>
        new(storageRoot, Path.GetFileNameWithoutExtension(filePath), filePath, string.Empty, AutomationSchedule.Manual,
            AutomationPermission.Edit, DefaultTimeout, string.Empty, error);
}
