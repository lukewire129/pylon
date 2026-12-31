using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

/// <summary>
/// Checks whether an agent CLI still has a recorded session, so Pylon never launches
/// `--resume &lt;id&gt;` for a conversation that was deleted (the CLI would just print an error).
/// When the agent's store can't be found at all, the session is assumed to exist (no false negatives).
/// </summary>
public static class AgentSessionLocator
{
    private static readonly TimeSpan MissingCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, string> FoundPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Missing = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex CodexRolloutPrefix = new(
        @"^rollout-\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly EnumerationOptions CodexScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive
    };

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
        if (FoundPaths.TryGetValue(cacheKey, out var cachedPath))
        {
            if (File.Exists(cachedPath) || Directory.Exists(cachedPath))
            {
                return true;
            }

            FoundPaths.TryRemove(cacheKey, out _);
        }

        if (Missing.TryGetValue(cacheKey, out var checkedAt) && DateTimeOffset.UtcNow - checkedAt < MissingCacheTtl)
        {
            return false;
        }

        bool exists;
        string? foundPath;
        try
        {
            (exists, foundPath) = Probe(agentType, id, userProfile);
        }
        catch
        {
            exists = true; // Unreadable store: don't drop the session.
            foundPath = null;
        }

        if (exists)
        {
            if (!string.IsNullOrWhiteSpace(foundPath))
            {
                FoundPaths[cacheKey] = foundPath;
            }

            Missing.TryRemove(cacheKey, out _);
        }
        else
        {
            FoundPaths.TryRemove(cacheKey, out _);
            Missing[cacheKey] = DateTimeOffset.UtcNow;
        }

        return exists;
    }

    /// <summary>Returns the id when its session still exists, otherwise null.</summary>
    public static string? KeepIfExists(AgentType agentType, string? sessionId) =>
        SessionExists(agentType, sessionId) ? sessionId!.Trim() : null;

    /// <summary>
    /// The session to resume for a Pylon folder: the recorded id, or — when that conversation has no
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

    private static (bool Exists, string? FoundPath) Probe(AgentType agentType, string id, string? userProfile)
    {
        var home = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        switch (agentType)
        {
            case AgentType.Claude:
            {
                var root = Path.Combine(home, ".claude", "projects");
                if (!Directory.Exists(root)) return (true, null);
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var candidate = Path.Combine(dir, id + ".jsonl");
                    if (File.Exists(candidate))
                    {
                        return (true, candidate);
                    }
                }

                return (false, null);
            }

            case AgentType.Codex:
            {
                var root = Path.Combine(home, ".codex", "sessions");
                if (!Directory.Exists(root)) return (true, null);
                var match = FindCodexSessionFile(root, id);
                return (match is not null, match);
            }

            case AgentType.Agy:
            {
                var root = Path.Combine(home, ".gemini", "antigravity-cli", "brain");
                if (!Directory.Exists(root)) return (true, null);
                var candidate = Path.Combine(root, id);
                return Directory.Exists(candidate) ? (true, candidate) : (false, null);
            }

            case AgentType.Grok:
            {
                var root = Path.Combine(home, ".grok", "sessions");
                if (!Directory.Exists(root)) return (true, null);
                var match = FindGrokSessionPath(root, id);
                return (match is not null, match);
            }

            default:
                return (true, null);
        }
    }

    private static string? FindGrokSessionPath(string root, string id)
    {
        var directJsonl = Path.Combine(root, id + ".jsonl");
        if (File.Exists(directJsonl)) return directJsonl;

        var directJson = Path.Combine(root, id + ".json");
        if (File.Exists(directJson)) return directJson;

        var directDir = Path.Combine(root, id);
        if (Directory.Exists(directDir)) return directDir;

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var nestedJsonl = Path.Combine(dir, id + ".jsonl");
            if (File.Exists(nestedJsonl)) return nestedJsonl;

            var nestedJson = Path.Combine(dir, id + ".json");
            if (File.Exists(nestedJson)) return nestedJson;
        }

        return null;
    }

    private static string? FindCodexSessionFile(string root, string id)
    {
        var direct = Path.Combine(root, id + ".jsonl");
        if (File.Exists(direct))
        {
            return direct;
        }

        if (TryExtractUuidV7DateUtc(id, out var utcDate))
        {
            for (var dayOffset = -1; dayOffset <= 1; dayOffset++)
            {
                var day = utcDate.AddDays(dayOffset);
                var dayDir = Path.Combine(root, day.Year.ToString("0000"), day.Month.ToString("00"), day.Day.ToString("00"));
                if (!Directory.Exists(dayDir))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dayDir, $"*{id}.jsonl"))
                {
                    if (IsExactCodexSessionMatch(Path.GetFileName(file), id))
                    {
                        return file;
                    }
                }
            }
        }

        foreach (var file in Directory.EnumerateFiles(root, $"*{id}.jsonl", CodexScanOptions))
        {
            if (IsExactCodexSessionMatch(Path.GetFileName(file), id))
            {
                return file;
            }
        }

        return null;
    }

    private static bool TryExtractUuidV7DateUtc(string id, out DateTime utcDate)
    {
        utcDate = default;
        if (!Guid.TryParse(id, out var guid))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!guid.TryWriteBytes(bytes, bigEndian: true, out _))
        {
            return false;
        }

        // RFC 9562 UUIDv7 has version 7 in the high nibble of byte 6.
        if ((bytes[6] & 0xF0) != 0x70)
        {
            return false;
        }

        long ms = ((long)bytes[0] << 40)
                  | ((long)bytes[1] << 32)
                  | ((long)bytes[2] << 24)
                  | ((long)bytes[3] << 16)
                  | ((long)bytes[4] << 8)
                  | bytes[5];
        if (ms <= 0 || ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return false;
        }

        utcDate = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.Date;
        return true;
    }

    private static bool IsExactCodexSessionMatch(string fileName, string id)
    {
        if (!fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = fileName[..^6];
        if (string.Equals(stem, id, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefixMatch = CodexRolloutPrefix.Match(stem);
        if (prefixMatch.Success)
        {
            var extractedId = stem[prefixMatch.Length..];
            return string.Equals(extractedId, id, StringComparison.OrdinalIgnoreCase);
        }

        return stem.Length > id.Length &&
               stem[^(id.Length + 1)] == '-' &&
               stem.EndsWith(id, StringComparison.OrdinalIgnoreCase);
    }
}
