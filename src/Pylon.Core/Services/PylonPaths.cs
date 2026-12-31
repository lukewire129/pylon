using System.Text.RegularExpressions;

namespace Pylon.Core.Services;

/// <summary>
/// Centralizes Pylon user-data paths (~/.pylon/...) and Work folder naming validation.
/// </summary>
public static partial class PylonPaths
{
    public const string RootFolderName = ".pylon";

    public static string UserRootDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), RootFolderName);

    public static string DefaultStateFilePath => Path.Combine(UserRootDirectory, "state.json");
    public static string DefaultBotsDirectory => Path.Combine(UserRootDirectory, "bots");
    public static string DefaultWorksDirectory => Path.Combine(UserRootDirectory, "works");
    public static string DefaultContextsDirectory => Path.Combine(UserRootDirectory, "contexts");
    public static string DefaultScratchDirectory => Path.Combine(UserRootDirectory, "scratch");
    public static string DefaultAutomationsDirectory => Path.Combine(UserRootDirectory, "automations");
    public static string DefaultDelegationsFilePath => Path.Combine(UserRootDirectory, "delegations.json");
    public static string DefaultDelegationHandoffsDirectory => Path.Combine(DefaultContextsDirectory, "delegations");
    public static string RuntimeInfoFilePath => Path.Combine(UserRootDirectory, "runtime.json");
    public static string DaemonRuntimeInfoFilePath => Path.Combine(UserRootDirectory, "daemon-runtime.json");

    /// <summary>
    /// Resolves the delegations.json path corresponding to an explicit <c>--state-path</c> override.
    /// </summary>
    public static string ResolveDelegationsFilePath(string? stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            return DefaultDelegationsFilePath;
        }

        var trimmed = stateFilePath.Trim();
        var full = Path.GetFullPath(trimmed);
        if (Directory.Exists(full) ||
            trimmed.EndsWith(Path.DirectorySeparatorChar) ||
            trimmed.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return Path.Combine(full, "delegations.json");
        }

        var dir = Path.GetDirectoryName(full);
        return string.IsNullOrWhiteSpace(dir)
            ? DefaultDelegationsFilePath
            : Path.Combine(dir, "delegations.json");
    }

    /// <summary>
    /// Resolves the handoff context directory colocated with the given delegations.json store path.
    /// </summary>
    public static string ResolveDelegationHandoffsDirectory(string? delegationsFilePath)
    {
        if (string.IsNullOrWhiteSpace(delegationsFilePath))
        {
            return DefaultDelegationHandoffsDirectory;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(delegationsFilePath.Trim()));
        return string.IsNullOrWhiteSpace(dir)
            ? DefaultDelegationHandoffsDirectory
            : Path.Combine(dir, "contexts", "delegations");
    }

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex("^[A-Za-z0-9_-]+$", RegexOptions.Compiled)]
    private static partial Regex ValidAsciiFolderRegex();

    public static string GenerateTimestampFolderName(DateTimeOffset? now = null)
        => (now ?? DateTimeOffset.Now).ToString("yyyyMMddHHmmssfff");

    /// <summary>
    /// Validates a user-supplied Work folder name (ASCII letters, digits, '-', '_' only; no Korean/spaces/special/reserved names).
    /// When blank, auto-generates yyyyMMddHHmmssfff (17-digit timestamp with 3-digit milliseconds).
    /// </summary>
    public static (bool IsValid, string FolderName, string? ErrorMessage) ValidateOrGenerateWorkFolderName(
        string? rawInput,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return (true, GenerateTimestampFolderName(now), null);
        }

        var trimmed = rawInput.Trim();
        if (trimmed.Length > 64)
        {
            return (false, string.Empty, "작업 폴더 이름은 64자 이하로 입력해 주세요.");
        }

        if (!ValidAsciiFolderRegex().IsMatch(trimmed))
        {
            return (false, string.Empty, "작업 폴더 이름은 영문, 숫자, '-', '_'만 사용할 수 있습니다. (한글·공백·특수문자 불가, 비워두면 자동 생성)");
        }

        if (WindowsReservedNames.Contains(trimmed))
        {
            return (false, string.Empty, $"'{trimmed}'은(는) Windows 예약 폴더명으로 사용할 수 없습니다.");
        }

        return (true, trimmed, null);
    }

    public static bool IsValidWorkFolderName(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        return trimmed.Length <= 64
            && ValidAsciiFolderRegex().IsMatch(trimmed)
            && !WindowsReservedNames.Contains(trimmed);
    }

    public static string BuildSafeAsciiSegment(string? raw, string fallbackPrefix = "item")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return $"{fallbackPrefix}-{GenerateTimestampFolderName()}";
        }

        var chars = new List<char>(raw.Length);
        var prevDash = false;
        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                chars.Add(char.ToLowerInvariant(ch));
                prevDash = false;
                continue;
            }

            if ((ch is '-' or '_' or '.' or '/' or '\\' or ' ') && !prevDash && chars.Count > 0)
            {
                chars.Add('-');
                prevDash = true;
            }
        }

        var segment = new string(chars.ToArray()).Trim('-', '_');
        if (string.IsNullOrWhiteSpace(segment) || WindowsReservedNames.Contains(segment))
        {
            return $"{fallbackPrefix}-{GenerateTimestampFolderName()}";
        }

        return segment.Length > 64 ? segment[..64].TrimEnd('-', '_') : segment;
    }

    /// <summary>
    /// Builds the default worktree directory under ~/.pylon/works/{workFolder}/{projectSegment}/{worktreeSegment}.
    /// </summary>
    public static string BuildDefaultWorktreePath(
        string? workFolderName,
        string? projectName,
        string? worktreeName,
        string? worksRootOverride = null)
    {
        var worksRoot = string.IsNullOrWhiteSpace(worksRootOverride)
            ? DefaultWorksDirectory
            : Path.GetFullPath(worksRootOverride.Trim());

        var workSeg = IsValidWorkFolderName(workFolderName)
            ? workFolderName!.Trim()
            : "_unassigned";

        var projectSeg = BuildSafeAsciiSegment(projectName, "project");
        var wtSeg = BuildSafeAsciiSegment(worktreeName, "wt");

        return Path.Combine(worksRoot, workSeg, projectSeg, wtSeg);
    }
}
