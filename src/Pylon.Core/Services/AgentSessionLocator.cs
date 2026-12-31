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
    private readonly record struct CachedTarget(string Path, bool IsDirectory);

    private static readonly ConcurrentDictionary<string, CachedTarget> FoundPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex CodexRolloutPrefix = new(
        @"^rollout-(?:\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}|\d+)-",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly EnumerationOptions CodexScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive
    };
    private static readonly EnumerationOptions FlatScanOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    /// <summary>Test hook: overrides the user profile directory the agent stores are read from.</summary>
    public static string? UserProfileOverride { get; set; }

    public static bool SessionExists(AgentType agentType, string? sessionId) =>
        SessionExistsCore(agentType, sessionId, explicitUserProfile: null);

    public static bool SessionExists(AgentType agentType, string? sessionId, string? userProfile) =>
        SessionExistsCore(agentType, sessionId, explicitUserProfile: userProfile);

    private static bool SessionExistsCore(AgentType agentType, string? sessionId, string? explicitUserProfile)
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

        var storeRoot = ResolveStoreRoot(agentType, explicitUserProfile);
        if (storeRoot is null)
        {
            return true;
        }

        var cacheKey = $"{agentType}:{storeRoot}:{id}";
        if (FoundPaths.TryGetValue(cacheKey, out var cached))
        {
            if (cached.IsDirectory ? RealDirectoryExists(cached.Path) : RealFileExists(cached.Path))
            {
                return true;
            }

            FoundPaths.TryRemove(cacheKey, out _);
        }

        bool exists;
        CachedTarget? foundTarget;
        try
        {
            (exists, foundTarget) = Probe(agentType, id, storeRoot);
        }
        catch
        {
            exists = true; // Unreadable store: don't drop the session.
            foundTarget = null;
        }

        if (exists)
        {
            if (foundTarget is { } target)
            {
                FoundPaths[cacheKey] = target;
            }
        }
        else
        {
            FoundPaths.TryRemove(cacheKey, out _);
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
        if (SessionExistsCore(agent, recordedSessionId, userProfile))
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
               SessionExistsCore(agent, snapshot.LastSessionId, userProfile)
            ? snapshot.LastSessionId!.Trim()
            : null;
    }

    private static string? ResolveStoreRoot(AgentType agentType, string? explicitUserProfile)
    {
        var home = explicitUserProfile ?? UserProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        switch (agentType)
        {
            case AgentType.Claude:
                return Path.Combine(home, ".claude", "projects");

            case AgentType.Codex:
                if (explicitUserProfile is null)
                {
                    var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                    if (!string.IsNullOrWhiteSpace(codexHome))
                    {
                        return Path.Combine(codexHome.Trim(), "sessions");
                    }
                }

                return Path.Combine(home, ".codex", "sessions");

            case AgentType.Agy:
                return Path.Combine(home, ".gemini", "antigravity-cli", "brain");

            case AgentType.Grok:
                if (explicitUserProfile is null)
                {
                    var grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
                    if (!string.IsNullOrWhiteSpace(grokHome))
                    {
                        return Path.Combine(grokHome.Trim(), "sessions");
                    }
                }

                return Path.Combine(home, ".grok", "sessions");

            default:
                return null;
        }
    }

    private static (bool Exists, CachedTarget? FoundTarget) Probe(AgentType agentType, string id, string root)
    {
        if (!RealDirectoryExists(root))
        {
            return (true, null);
        }

        switch (agentType)
        {
            case AgentType.Claude:
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*", FlatScanOptions))
                {
                    var candidate = Path.Combine(dir, id + ".jsonl");
                    if (RealFileExists(candidate))
                    {
                        return (true, new CachedTarget(candidate, IsDirectory: false));
                    }
                }

                return (false, null);
            }

            case AgentType.Codex:
            {
                var match = FindCodexSessionFile(root, id);
                return match is not null
                    ? (true, new CachedTarget(match, IsDirectory: false))
                    : (false, null);
            }

            case AgentType.Agy:
            {
                var candidate = Path.Combine(root, id);
                return RealDirectoryExists(candidate)
                    ? (true, new CachedTarget(candidate, IsDirectory: true))
                    : (false, null);
            }

            case AgentType.Grok:
            {
                var match = FindGrokSessionPath(root, id);
                return match is not null
                    ? (true, new CachedTarget(match, IsDirectory: false))
                    : (false, null);
            }

            default:
                return (true, null);
        }
    }

    private static string? FindGrokSessionPath(string root, string id)
    {
        // Legacy/flat session file directly under ~/.grok/sessions/{id}.jsonl(.json).
        var directJsonl = Path.Combine(root, id + ".jsonl");
        if (RealFileExists(directJsonl)) return directJsonl;

        var directJson = Path.Combine(root, id + ".json");
        if (RealFileExists(directJson)) return directJson;

        // Top-level directories under ~/.grok/sessions/ are encoded CWD project folders
        // (~/.grok/sessions/<encoded-cwd>/<session-id>/updates.jsonl), never session IDs themselves.
        foreach (var projectDir in Directory.EnumerateDirectories(root, "*", FlatScanOptions))
        {
            var updates = Path.Combine(projectDir, id, "updates.jsonl");
            if (RealFileExists(updates)) return updates;

            var nestedJsonl = Path.Combine(projectDir, id + ".jsonl");
            if (RealFileExists(nestedJsonl)) return nestedJsonl;

            var nestedJson = Path.Combine(projectDir, id + ".json");
            if (RealFileExists(nestedJson)) return nestedJson;
        }

        return null;
    }

    private static string? FindCodexSessionFile(string root, string id)
    {
        var directJsonl = Path.Combine(root, id + ".jsonl");
        if (RealFileExists(directJsonl))
        {
            return directJsonl;
        }

        var directZst = Path.Combine(root, id + ".jsonl.zst");
        if (RealFileExists(directZst))
        {
            return directZst;
        }

        if (TryExtractUuidV7DateUtc(id, out var utcDate))
        {
            for (var dayOffset = -1; dayOffset <= 1; dayOffset++)
            {
                var day = utcDate.AddDays(dayOffset);
                var dayDir = Path.Combine(root, day.Year.ToString("0000"), day.Month.ToString("00"), day.Day.ToString("00"));
                if (!RealDirectoryExists(dayDir))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dayDir, $"*{id}.jsonl*", FlatScanOptions))
                {
                    if (IsExactCodexSessionMatch(Path.GetFileName(file), id) && RealFileExists(file))
                    {
                        return file;
                    }
                }
            }
        }

        foreach (var file in Directory.EnumerateFiles(root, $"*{id}.jsonl*", CodexScanOptions))
        {
            if (IsExactCodexSessionMatch(Path.GetFileName(file), id) && RealFileExists(file))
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
        string stem;
        if (fileName.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
        {
            stem = fileName[..^10];
        }
        else if (fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            stem = fileName[..^6];
        }
        else
        {
            return false;
        }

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

        return false;
    }

    private static bool RealFileExists(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target is not null && File.Exists(target.FullName);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool RealDirectoryExists(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                return target is not null && Directory.Exists(target.FullName);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
