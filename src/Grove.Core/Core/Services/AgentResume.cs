using Grove.Core.Core.Chat;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Scratch;

namespace Grove.Core.Core.Services;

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
            ? ForScratch(project.RootPath, userProfile)
            : Decide(project.RunEnded, project.RunAgentType, project.ResumableSessionId, $"proj-{project.Id}", contexts);

    /// <summary>
    /// A scratch pad is a place to talk, so it always starts the agent: the folder's most recently touched Claude
    /// conversation (the chat card and the terminal share it) is resumed, a fresh one starts when there is none.
    /// Only for Grove-made scratch folders; a code folder never picks up "the latest conversation" (see Decide).
    /// </summary>
    private static Launch ForScratch(string folder, string? userProfile)
    {
        var latest = ClaudeSessionCatalog.List(folder, userProfile, max: 1).FirstOrDefault();
        return latest is null
            ? new Launch(AgentTypeMetadata.GetDefaultLaunchCommand(AgentType.Claude, "scratch"), null)
            : new Launch(AgentTypeMetadata.GetResumeLaunchCommand(AgentType.Claude, latest.Id), latest.Id);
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
