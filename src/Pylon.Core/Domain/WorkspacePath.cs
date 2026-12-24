namespace Pylon.Core.Domain;

/// <summary>
/// The one way Pylon compares folders (app, TUI, daemon, hooks). Paths come from many places — saved state,
/// hook payloads, terminal titles, the daemon — with different slashes, trailing separators and casing.
/// </summary>
public static class WorkspacePath
{
    /// <summary>Full path without a trailing separator ("C:\" stays a root). Empty for a blank path.</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            // "C:" alone means the drive root here, not Windows' "current folder on drive C".
            return trimmed + Path.DirectorySeparatorChar;
        }

        try
        {
            trimmed = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            // Not a valid path (e.g. from a hook payload): compare it as written.
        }

        var withoutTrailing = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return withoutTrailing.Length == 2 && withoutTrailing[1] == ':'
            ? withoutTrailing + Path.DirectorySeparatorChar
            : (withoutTrailing.Length == 0 ? trimmed : withoutTrailing);
    }

    public static bool IsSame(string? a, string? b)
    {
        var left = Normalize(a);
        return left.Length > 0 && string.Equals(left, Normalize(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or a folder inside it ("C:\repo2" is not inside "C:\repo").</summary>
    public static bool IsSameOrUnder(string? path, string? root)
    {
        var dir = Normalize(path);
        var top = Normalize(root);
        if (dir.Length == 0 || top.Length == 0)
        {
            return false;
        }

        if (string.Equals(dir, top, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = top.EndsWith(Path.DirectorySeparatorChar) ? top : top + Path.DirectorySeparatorChar;
        return dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Daemon session keys for workspace terminals, shared by the app and the TUI so both find the same session.
/// </summary>
public static class TerminalSessionKey
{
    private const string FolderPrefix = "pwsh:";
    private const string WorktreePrefix = "wt-resume:";
    private const string AutomationMarker = ":auto:";

    /// <summary>A plain terminal opened in a folder.</summary>
    public static string ForFolder(string directory) => FolderPrefix + WorkspacePath.Normalize(directory).ToLowerInvariant();

    /// <summary>A worktree's own terminal (resumes its agent).</summary>
    public static string ForWorktree(string worktreeId) => WorktreePrefix + worktreeId;

    /// <summary>
    /// A dedicated terminal for one automation run in a workspace. Distinct from the folder's own
    /// <see cref="ForFolder"/> session so an open user terminal is never reused or typed into.
    /// </summary>
    public static string ForAutomation(string directory, string automationName, string runId) =>
        $"{ForFolder(directory)}{AutomationMarker}{SanitizeAutomationName(automationName)}:{SanitizeAutomationName(runId)}";

    public static bool IsAutomation(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Contains(AutomationMarker, StringComparison.OrdinalIgnoreCase);

    public static bool TryGetAutomationName(string? key, out string automationName)
    {
        automationName = string.Empty;
        if (!IsAutomation(key))
        {
            return false;
        }

        var marker = key!.IndexOf(AutomationMarker, StringComparison.OrdinalIgnoreCase);
        var rest = key[(marker + AutomationMarker.Length)..];
        var split = rest.IndexOf(':');
        automationName = split < 0 ? rest : rest[..split];
        return automationName.Length > 0;
    }

    /// <summary>The folder or worktree key an automation session belongs to.</summary>
    public static string BaseKey(string key)
    {
        var auto = key.IndexOf(AutomationMarker, StringComparison.OrdinalIgnoreCase);
        if (auto > 0)
        {
            key = key[..auto];
        }

        var split = key.IndexOf(":split", StringComparison.OrdinalIgnoreCase);
        return split > 0 ? key[..split] : key;
    }

    private static string SanitizeAutomationName(string value)
    {
        var trimmed = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed.Length == 0)
        {
            return "run";
        }

        var chars = trimmed.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray();
        return new string(chars);
    }

    public static bool TryGetWorktreeId(string? key, out string worktreeId)
    {
        worktreeId = string.Empty;
        if (key is null || !key.StartsWith(WorktreePrefix, StringComparison.OrdinalIgnoreCase) || key.Length == WorktreePrefix.Length)
        {
            return false;
        }

        worktreeId = key[WorktreePrefix.Length..];
        return true;
    }
}
