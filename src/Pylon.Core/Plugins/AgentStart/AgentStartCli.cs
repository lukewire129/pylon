using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.AgentStart;

/// <summary>
/// Detects the Claude and Codex CLIs that plugin cards can start.
/// A Pylon terminal launches <c>claude</c> / <c>codex</c> by name, so detection has to accept
/// every Windows shim those commands resolve to. npm installs <c>claude.cmd</c> / <c>codex.cmd</c>,
/// and a lookup that only checks <c>*.exe</c> reports the agent as missing even when it is installed.
/// </summary>
public static class AgentStartCli
{
    public static IReadOnlyList<AgentType> SupportedAgents { get; } = [AgentType.Claude, AgentType.Codex];

    public const string NoneInstalledMessage = "claude 또는 codex가 설치되어 있지 않습니다.";

    /// <summary>True when the CLI for <paramref name="agent"/> can be started from a Pylon terminal.</summary>
    public static bool IsInstalled(AgentType agent) =>
        IsInstalled(agent, EnvironmentPath.Refresh());

    /// <summary>
    /// Same check against an explicit PATH. Tests pass a temp PATH so the result does not depend on the machine.
    /// </summary>
    public static bool IsInstalled(AgentType agent, string pathEnvironment)
    {
        var command = CommandName(agent);
        return command is not null && IsCommandOnPath(command, pathEnvironment);
    }

    public static IReadOnlyList<AgentType> InstalledAgents(Func<AgentType, bool> isInstalled) =>
        SupportedAgents.Where(isInstalled).ToList();

    internal static string? CommandName(AgentType agent) => agent switch
    {
        AgentType.Claude => "claude",
        AgentType.Codex => "codex",
        _ => null
    };

    internal static bool IsCommandOnPath(string commandName, string pathEnvironment)
    {
        if (string.IsNullOrWhiteSpace(pathEnvironment))
        {
            return false;
        }

        foreach (var dir in pathEnvironment.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (CommandExistsIn(dir, commandName))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool CommandExistsIn(string? directory, string commandName)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(commandName))
        {
            return false;
        }

        try
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                return false;
            }

            foreach (var extension in ExecutableExtensions())
            {
                if (File.Exists(Path.Combine(trimmed, commandName + extension)))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A malformed PATH entry is ignored.
        }

        return false;
    }

    /// <summary>
    /// Same set <see cref="PylonPluginInstallerService.IsExecutableOnPath"/> uses, so plugin start
    /// agrees with the rest of the app about whether a CLI is present.
    /// </summary>
    private static string[] ExecutableExtensions() =>
        OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ".ps1", ""]
            : [""];
}
