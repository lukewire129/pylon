using Pylon.Core.Chat;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;

namespace Pylon.Core.Services;

/// <summary>
/// What a workspace terminal starts with, decided the same way in the app and the TUI:
/// the agent was ended by the user (quit, or its terminal closed) -> a plain terminal;
/// otherwise its last conversation is resumed (app/PC closed while it was running).
/// Nothing resumable (no recorded session, or its conversation is gone) -> a plain terminal.
/// </summary>
public static class AgentResume
{
    public readonly record struct Launch(string? Command, string? SessionId)
    {
        public static readonly Launch PlainTerminal = new(null, null);
    }

    public static Launch For(WorktreeModel worktree, IWorktreeContextService contexts) =>
        Decide(worktree.RunEnded, worktree.RunAgentType, worktree.RunSessionId, worktree.Id, contexts);

    public static Launch For(ProjectModel project, IWorktreeContextService contexts, string? userProfile = null) =>
        ScratchFolder.IsScratch(project.RootPath)
            ? ForScratch(project, contexts, userProfile)
            : Decide(project.RunEnded, project.RunAgentType, project.ResumableSessionId, $"proj-{project.Id}", contexts);

    /// <summary>
    /// A scratch pad is a place to talk, so it starts its configured agent (stored in .memory/bot.json):
    /// for Claude, the folder's most recently touched conversation is resumed or a fresh one starts;
    /// for Codex/Agy/Copilot, a recorded Pylon session is resumed if available or a fresh one starts;
    /// for "shell", a plain terminal opens.
    /// Only for Pylon-made scratch folders; a code folder never picks up "the latest conversation" (see Decide).
    /// </summary>
    private static Launch ForScratch(ProjectModel project, IWorktreeContextService contexts, string? userProfile)
    {
        var folder = project.RootPath;
        var configuredAgent = ScratchFolder.ReadInfo(folder)?.Agent?.Trim();
        if (CardOpenRules.IsShell(configuredAgent))
        {
            return Launch.PlainTerminal;
        }

        if (!AgentTypeMetadata.TryParseAgentType(configuredAgent, out var agentType))
        {
            agentType = AgentType.Claude;
        }

        if (agentType == AgentType.ScriptOnly)
        {
            return Launch.PlainTerminal;
        }

        if (agentType == AgentType.Claude)
        {
            var latest = ClaudeSessionCatalog.List(folder, userProfile, max: 1).FirstOrDefault();
            return latest is null
                ? new Launch(AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Claude, "scratch"), null)
                : new Launch(AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, latest.Id), latest.Id);
        }

        if (!project.RunEnded && !string.IsNullOrWhiteSpace(project.ResumableSessionId))
        {
            var resumable = AgentSessionLocator.ResolveResumable(agentType, project.ResumableSessionId, $"proj-{project.Id}", contexts);
            if (resumable is not null)
            {
                return new Launch(AgentTypeMetadata.GetResumeLaunchCommand(agentType, resumable), resumable);
            }
        }

        return new Launch(AgentTypeMetadata.GetDefaultLaunchCommand(agentType, "scratch"), null);
    }

    private static Launch Decide(bool ended, AgentType? agent, string? recordedSessionId, string contextKey, IWorktreeContextService contexts)
    {
        // Without the agent type there's no telling whose session id this is: don't guess one.
        if (ended || agent is not { } type || string.IsNullOrWhiteSpace(recordedSessionId))
        {
            return Launch.PlainTerminal;
        }

        var sessionId = AgentSessionLocator.ResolveResumable(type, recordedSessionId, contextKey, contexts);
        return sessionId is null
            ? Launch.PlainTerminal
            : new Launch(AgentTypeMetadata.GetResumeLaunchCommand(type, sessionId), sessionId);
    }
}
