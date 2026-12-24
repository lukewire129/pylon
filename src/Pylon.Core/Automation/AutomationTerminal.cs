using Pylon.Core.Domain;

namespace Pylon.Core.Automation;

/// <summary>
/// Opens a workspace's terminal and types the agent command into it (implemented by the main window).
/// Called from the automation loop's thread.
/// </summary>
public interface IAutomationTerminal
{
    /// <summary>Null when a new terminal tab was opened and the command started; otherwise why not, for the user.</summary>
    Task<string?> StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken);
}

/// <summary>
/// An automation with a <c>workspace</c> runs where the user works: Pylon opens that workspace's terminal and
/// starts the bot's agent in it with the automation's text. Pylon goes only that far; it does not wait for the agent
/// or judge its result. What happens next is in that terminal, the same as an agent the user started by hand.
/// </summary>
public static class AutomationTerminalLaunch
{
    /// <summary>
    /// The command typed into the workspace's PowerShell terminal. The automation's text is never in it:
    /// the agent is told to read the prompt file, so nothing the bot or the user wrote is parsed by the shell.
    /// Null for an agent that cannot be started with a first message.
    /// </summary>
    public static string? BuildLaunchCommand(string? agent, AutomationPermission permission, string promptFilePath)
    {
        if (string.IsNullOrWhiteSpace(promptFilePath) || promptFilePath.Any(char.IsControl))
        {
            return null;
        }

        var message = $"Pylon 자동화로 시작한 작업입니다. 먼저 이 파일을 읽고 그 안내에 따라 진행하세요: {promptFilePath}";
        var quoted = "'" + message.Replace("'", "''") + "'";
        return (agent ?? "claude").Trim().ToLowerInvariant() switch
        {
            "" or "claude" or "claude-code" => permission switch
            {
                AutomationPermission.Read => $"claude --permission-mode plan {quoted}",
                AutomationPermission.Full => $"claude --dangerously-skip-permissions {quoted}",
                _ => $"claude --permission-mode acceptEdits {quoted}"
            },
            "codex" or "openai-codex" => permission switch
            {
                AutomationPermission.Read => $"codex --sandbox read-only {quoted}",
                AutomationPermission.Full => $"codex --dangerously-bypass-approvals-and-sandbox {quoted}",
                _ => $"codex --sandbox workspace-write {quoted}"
            },
            _ => null
        };
    }

    /// <summary>What the agent in the workspace reads first: context, then the automation's own text.</summary>
    public static string BuildPrompt(AutomationDefinition definition, string? botName = null)
    {
        if (!string.IsNullOrWhiteSpace(botName) && !string.IsNullOrWhiteSpace(definition.BotFolder))
        {
            return $"""
                # Pylon 자동화: {definition.Name}

                봇 '{botName}'의 자동화가 정해진 때에 이 작업공간의 터미널에서 너를 시작했다. 사용자는 지금 보고 있지 않을 수 있으니
                꼭 필요한 것이 아니면 되묻지 말고 끝까지 한다. 마지막에는 사용자가 나중에 읽을 결과를 짧게 정리해서 답한다.

                봇이 기억하는 것이 필요하면 `{Path.Combine(definition.BotFolder, Scratch.ScratchFolder.MemoryDirectoryName, "MEMORY.md")}`를 읽는다. (고치지 않는다)

                ---

                {definition.Prompt}
                """;
        }

        return $"""
            # Pylon 자동화: {definition.Name}

            Pylon 자동화가 정해진 때에 이 작업공간의 터미널에서 너를 시작했다. 사용자는 지금 보고 있지 않을 수 있으니
            꼭 필요한 것이 아니면 되묻지 말고 끝까지 한다. 마지막에는 사용자가 나중에 읽을 결과를 짧게 정리해서 답한다.

            ---

            {definition.Prompt}
            """;
    }
}
