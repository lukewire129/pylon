namespace Pylon.Core.Services;

public sealed record NestedLaunchCheckResult(
    bool IsBlocked,
    string? TerminalKey,
    string? Message);

/// <summary>
/// Prevents launching a Pylon TUI (or attaching a terminal to itself) from inside an existing
/// Pylon-managed terminal session, avoiding recursive PTY feedback loops and tab/layout conflicts.
/// </summary>
public static class PylonNestedSessionGuard
{
    public const string SessionEnvVar = "PYLON_SESSION";
    public const string TerminalKeyEnvVar = "PYLON_TERMINAL_KEY";
    public const string WorktreeIdEnvVar = "PYLON_WORKTREE_ID";
    public const string AllowNestedEnvVar = "PYLON_ALLOW_NESTED";
    public const string AllowNestedFlag = "--allow-nested";

    private static readonly string[] DetachedEnvVarsToStrip =
    [
        SessionEnvVar,
        TerminalKeyEnvVar,
        WorktreeIdEnvVar,
        AllowNestedEnvVar
    ];

    public static NestedLaunchCheckResult CheckTuiLaunch(
        IReadOnlyList<string>? args,
        Func<string, string?>? getEnv = null)
    {
        var readEnv = getEnv ?? Environment.GetEnvironmentVariable;
        var terminalKey = NormalizeNonEmpty(readEnv(TerminalKeyEnvVar));
        var sessionMarker = NormalizeNonEmpty(readEnv(SessionEnvVar));

        var insidePylonSession =
            terminalKey is not null ||
            (sessionMarker is not null && !IsFalsy(sessionMarker));

        if (!insidePylonSession)
        {
            return new NestedLaunchCheckResult(false, null, null);
        }

        var allowByFlag = args is not null && args.Any(a =>
            string.Equals(a?.Trim(), AllowNestedFlag, StringComparison.OrdinalIgnoreCase));
        var allowByEnv = IsTruthy(readEnv(AllowNestedEnvVar));

        if (allowByFlag || allowByEnv)
        {
            return new NestedLaunchCheckResult(false, terminalKey, null);
        }

        var sessionDetail = terminalKey is not null ? $" (session: {terminalKey})" : string.Empty;
        var message =
            $"pylon: nested Pylon TUI is disabled inside an existing Pylon terminal{sessionDetail}.\n" +
            $"Running Pylon inside a Pylon terminal causes recursive attach loops and tab/layout conflicts.\n" +
            $"Pass '{AllowNestedFlag}' or set {AllowNestedEnvVar}=1 to override.";

        return new NestedLaunchCheckResult(true, terminalKey, message);
    }

    public static bool IsSelfSessionAttach(
        string? targetSessionKey,
        Func<string, string?>? getEnv = null)
    {
        var target = NormalizeNonEmpty(targetSessionKey);
        if (target is null)
        {
            return false;
        }

        var readEnv = getEnv ?? Environment.GetEnvironmentVariable;
        var currentKey = NormalizeNonEmpty(readEnv(TerminalKeyEnvVar));
        return currentKey is not null &&
               string.Equals(currentKey, target, StringComparison.OrdinalIgnoreCase);
    }

    public static void StripPylonSessionMarkers(IDictionary<string, string?> environment)
    {
        foreach (var name in DetachedEnvVarsToStrip)
        {
            environment.Remove(name);
        }
    }

    private static string? NormalizeNonEmpty(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool IsTruthy(string? value)
    {
        var trimmed = value?.Trim();
        return string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFalsy(string? value)
    {
        var trimmed = value?.Trim();
        return string.Equals(trimmed, "0", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "no", StringComparison.OrdinalIgnoreCase);
    }
}
