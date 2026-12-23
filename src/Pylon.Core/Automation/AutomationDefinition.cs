using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;

namespace Pylon.Core.Automation;

/// <summary>What the agent may do in an unattended run. Nobody is there to answer a permission question.</summary>
public enum AutomationPermission
{
    /// <summary>The file editing tools and the shell are switched off: it can read and answer, nothing else.</summary>
    Read,
    /// <summary>May edit files in the bot's folder (its memory included). Shell commands follow the user's own agent settings.</summary>
    Edit,
    /// <summary>Every permission check is skipped.</summary>
    Full
}

/// <summary>
/// One automation of a bot: the file <c>automations/&lt;name&gt;.md</c> in the bot's folder. The text under the
/// header is the prompt the bot is run with. <see cref="Hash"/> is what the user approves: any edit of the file
/// (prompt, schedule, permission or workspace) makes it a new, unapproved automation.
/// <see cref="Workspace"/> is optional: when it names a workspace folder, the run opens that workspace's terminal
/// and starts the agent there instead of running it unattended in the bot's folder.
/// </summary>
public sealed record AutomationDefinition(
    string BotFolder,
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
    int? MaxRunsPerDay = null)
{
    public bool IsValid => Error is null;

    /// <summary>Runs in a workspace's terminal rather than unattended in the bot's folder.</summary>
    public bool RunsInWorkspace => Workspace is not null;

    /// <summary>Key of this automation in Pylon's own records (kept outside the bot folder).</summary>
    public string Key => $"{WorkspacePath.Normalize(BotFolder).ToLowerInvariant()}|{Name.ToLowerInvariant()}";

    public string PermissionText => Permission switch
    {
        AutomationPermission.Read => "읽기만 (파일을 고치지 않고 명령도 실행하지 않음)",
        AutomationPermission.Full => "전체 허용 (확인 없이 모든 작업)",
        _ => RunsInWorkspace ? "편집 (작업공간의 파일을 고칠 수 있음)" : "편집 (봇 폴더의 파일을 고칠 수 있음)"
    };

    /// <summary>Where it runs, in words for the user.</summary>
    public string PlaceText => RunsInWorkspace
        ? $"작업공간 터미널 ({Workspace})"
        : "봇 폴더 (화면 없이 실행)";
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
    int? MaxRunsPerDay = null)
{
    public static AutomationDraft From(AutomationDefinition definition) =>
        new(definition.Name, definition.Schedule, definition.Permission, definition.Timeout, definition.Workspace, definition.Prompt,
            definition.MissedPolicy, definition.CheckPath, definition.MaxRunsPerDay);
}

public static partial class AutomationFiles
{
    public const string FolderName = "automations";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(60);
    private const int MaxFiles = 30;
    private const long MaxFileBytes = 64 * 1024;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^(\d{1,3})\s*(m|min|h)$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeoutRegex();

    public static string FolderOf(string botFolder) => Path.Combine(botFolder, FolderName);

    /// <summary>Every <c>*.md</c> directly under the bot's <c>automations</c> folder, by name. A file that cannot be used is listed with its error.</summary>
    public static IReadOnlyList<AutomationDefinition> Scan(string botFolder)
    {
        var folder = FolderOf(botFolder);
        var result = new List<AutomationDefinition>();
        try
        {
            if (!Directory.Exists(folder))
            {
                return result;
            }

            foreach (var file in Directory.EnumerateFiles(folder, "*.md").Order(StringComparer.OrdinalIgnoreCase).Take(MaxFiles))
            {
                try
                {
                    var info = new FileInfo(file);
                    result.Add(info.Length > MaxFileBytes
                        ? Invalid(botFolder, file, $"파일이 너무 큽니다. ({MaxFileBytes / 1024}KB 이하)")
                        : Parse(botFolder, file, File.ReadAllText(file)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Add(Invalid(botFolder, file, $"파일을 읽을 수 없습니다: {ex.Message}"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder went away between the check and the listing: nothing to run.
        }

        return result;
    }

    public static AutomationDefinition Parse(string botFolder, string filePath, string text)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('﻿').Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

        AutomationDefinition Fail(string error) =>
            new(botFolder, name, filePath, string.Empty, AutomationSchedule.Manual, AutomationPermission.Edit, DefaultTimeout, hash, error);

        if (!NameRegex().IsMatch(name))
        {
            return Fail("파일 이름은 영문 소문자, 숫자, '-'만 쓸 수 있습니다. (40자 이하)");
        }

        var schedule = AutomationSchedule.Manual;
        var permission = AutomationPermission.Edit;
        var timeout = DefaultTimeout;
        string? workspace = null;
        var missed = AutomationMissedPolicy.CatchUp;
        string? checkPath = null;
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

                    case "missed":
                        if (!AutomationMissedPolicyText.TryParse(value, out missed, out var missedError))
                        {
                            return Fail(missedError);
                        }

                        break;

                    case "check":
                        if (value.Length == 0)
                        {
                            break;
                        }

                        if (AutomationCheckRunner.ResolveCheckPath(botFolder, value) is null)
                        {
                            return Fail("check에는 봇 폴더 안의 상대 경로만 적습니다. (예: checks/should-run.ps1)");
                        }

                        checkPath = value.Trim();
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
                        return Fail($"머리말에 모르는 항목이 있습니다: {key} (schedule, permission, timeout, workspace, missed, check, max-runs만 됩니다)");
                }
            }

            body = string.Join('\n', lines[(end + 1)..]).Trim();
        }

        if (body.Length == 0)
        {
            return Fail("실행할 내용(프롬프트)이 비어 있습니다.");
        }

        return new AutomationDefinition(botFolder, name, filePath, body, schedule, permission, timeout, hash, null, workspace, missed, checkPath, maxRunsPerDay);
    }

    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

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

        if (!string.IsNullOrWhiteSpace(draft.Workspace))
        {
            text.Append("workspace: ").Append(draft.Workspace.Trim()).Append('\n');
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
    /// Writes the automation the user set in the editor into the bot's automations folder. With a
    /// <paramref name="previousName"/> it replaces that file (renaming it when the name changed).
    /// Returns the definition as read back from the file, or the reason it was not written.
    /// </summary>
    public static (AutomationDefinition? Definition, string? Error) Save(string botFolder, AutomationDraft draft, string? previousName)
    {
        var name = (draft.Name ?? string.Empty).Trim();
        if (!IsValidName(name))
        {
            return (null, "이름은 영문 소문자, 숫자, '-'만 쓸 수 있습니다. (40자 이하, 첫 글자는 영문이나 숫자)");
        }

        if (string.IsNullOrWhiteSpace(draft.Prompt))
        {
            return (null, "할 일을 적어 주세요.");
        }

        if (draft.Timeout < TimeSpan.FromMinutes(1) || draft.Timeout > MaxTimeout)
        {
            return (null, $"제한 시간은 1분에서 {MaxTimeout.TotalMinutes:0}분 사이여야 합니다.");
        }

        var folder = FolderOf(botFolder);
        var file = Path.Combine(folder, name + ".md");
        var renamed = previousName is not null && !string.Equals(previousName, name, StringComparison.OrdinalIgnoreCase);
        if ((previousName is null || renamed) && File.Exists(file))
        {
            return (null, $"'{name}' 자동화가 이미 있습니다. 다른 이름을 써 주세요.");
        }

        var text = Compose(draft with { Name = name });
        var definition = Parse(botFolder, file, text);
        if (!definition.IsValid)
        {
            return (null, definition.Error);
        }

        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, text, new UTF8Encoding(false));
            if (renamed)
            {
                File.Delete(Path.Combine(folder, previousName + ".md"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"파일을 저장하지 못했습니다: {ex.Message}");
        }

        return (definition, null);
    }

    private static AutomationDefinition Invalid(string botFolder, string filePath, string error) =>
        new(botFolder, Path.GetFileNameWithoutExtension(filePath), filePath, string.Empty, AutomationSchedule.Manual,
            AutomationPermission.Edit, DefaultTimeout, string.Empty, error);
}
