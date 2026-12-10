using System.Collections.Concurrent;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

/// <summary>
/// Checks whether an agent CLI still has a recorded session, so Grove never launches
/// `--resume &lt;id&gt;` for a conversation that was deleted (the CLI would just print an error).
/// When the agent's store can't be found at all, the session is assumed to exist (no false negatives).
/// </summary>
public static class AgentSessionLocator
{
    private static readonly TimeSpan MissingCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Found = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Missing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test hook: overrides the user profile directory the agent stores are read from.</summary>
    public static string? UserProfileOverride { get; set; }

    public static bool SessionExists(AgentType agentType, string? sessionId) =>
        SessionExists(agentType, sessionId, UserProfileOverride);

    public static bool SessionExists(AgentType agentType, string? sessionId, string? userProfile)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        var id = sessionId.Trim();
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains('*') || id.Contains('?'))
        {
            return false;
        }

        var cacheKey = $"{agentType}:{userProfile}:{id}";
        if (Found.ContainsKey(cacheKey))
        {
            return true;
        }

        if (Missing.TryGetValue(cacheKey, out var checkedAt) && DateTimeOffset.UtcNow - checkedAt < MissingCacheTtl)
        {
            return false;
        }

        bool exists;
        try
        {
            exists = Probe(agentType, id, userProfile);
        }
        catch
        {
            exists = true; // Unreadable store: don't drop the session.
        }

        if (exists)
        {
            Found[cacheKey] = DateTimeOffset.UtcNow;
            Missing.TryRemove(cacheKey, out _);
        }
        else
        {
            Missing[cacheKey] = DateTimeOffset.UtcNow;
        }

        return exists;
    }

    /// <summary>Returns the id when its session still exists, otherwise null.</summary>
    public static string? KeepIfExists(AgentType agentType, string? sessionId) =>
        SessionExists(agentType, sessionId) ? sessionId!.Trim() : null;

    /// <summary>
    /// The session to resume for a Grove folder: the recorded id, or — when that conversation has no
    /// transcript (older builds let a started-but-never-prompted agent overwrite the record) — the last
    /// conversation the Stop hook saved in the folder's context snapshot. Shared by the app and the TUI.
    /// </summary>
    public static string? ResolveResumable(
        AgentType agent,
        string? recordedSessionId,
        string contextKey,
        IWorktreeContextService contexts,
        string? userProfile = null)
    {
        userProfile ??= UserProfileOverride;
        if (SessionExists(agent, recordedSessionId, userProfile))
        {
            return recordedSessionId!.Trim();
        }

        WorktreeContextSnapshot? snapshot;
        try
        {
            snapshot = contexts.GetSnapshot(contextKey);
        }
        catch
        {
            snapshot = null;
        }

        return snapshot is not null &&
               (string.IsNullOrWhiteSpace(snapshot.LastAgentType) ||
                string.Equals(snapshot.LastAgentType.Trim(), agent.ToString(), StringComparison.OrdinalIgnoreCase)) &&
               SessionExists(agent, snapshot.LastSessionId, userProfile)
            ? snapshot.LastSessionId!.Trim()
            : null;
    }

    private static bool Probe(AgentType agentType, string id, string? userProfile)
    {
        var home = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        switch (agentType)
        {
            case AgentType.Claude:
            {
                var root = Path.Combine(home, ".claude", "projects");
                if (!Directory.Exists(root)) return true;
                return Directory.EnumerateDirectories(root).Any(dir => File.Exists(Path.Combine(dir, id + ".jsonl")));
            }

            case AgentType.Codex:
            {
                var root = Path.Combine(home, ".codex", "sessions");
                if (!Directory.Exists(root)) return true;
                return Directory.EnumerateFiles(root, "*" + id + ".jsonl", SearchOption.AllDirectories).Any();
            }

            case AgentType.Agy:
            {
                var root = Path.Combine(home, ".gemini", "antigravity-cli", "brain");
                if (!Directory.Exists(root)) return true;
                return Directory.Exists(Path.Combine(root, id));
            }

            default:
                return true;
        }
    }
}
