using System.Security.Cryptography;
using System.Text;
using Pylon.Core.Chat;
using Pylon.Core.Domain;

namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// A registered folder the ledger may attribute usage to. <see cref="Path"/> is used for matching
/// and is never written into the summary the plugin reads.
/// </summary>
public sealed record UsageLedgerPlace(string ProjectId, string? WorktreeId, string Name, string Path);

/// <summary>
/// One session's counts for the current week. A sub-agent's transcript is folded into the session
/// that started it, and <see cref="SubagentCount"/> says how many were. Identifiers of the place
/// stay here so the core can group by place and remember where a click goes. They are not part of
/// the plugin summary, and neither is <see cref="Id"/>.
/// </summary>
public sealed record UsageLedgerObserved(
    string Id,
    string Agent,
    string Place,
    string? ProjectId,
    string? WorktreeId,
    long InputCount,
    long OutputCount,
    long? CacheReadCount,
    long? CacheCreateCount,
    int TurnCount,
    DateTimeOffset? LastAt,
    long UntimedCount,
    long[] DayCounts,
    int SubagentCount = 0);

public sealed record UsageLedgerFacts(bool UsageAvailable, bool Truncated, IReadOnlyList<UsageLedgerObserved> Sessions);

/// <summary>
/// Reads local agent session transcripts the core already knows how to find
/// (<c>.claude/projects</c>, <c>.codex/sessions</c>, <c>.gemini/antigravity-cli/brain</c>)
/// and keeps usage numbers only. Credential files are not on this list and are not opened.
/// </summary>
public static class UsageLedgerScan
{
    public const int MaxFiles = 300;
    public const int HeadBytes = 8 * 1024 * 1024;
    public const int TailBytes = 1024 * 1024;
    public const int MaxDepth = 6;

    private static readonly (string Agent, string Relative)[] Roots =
    [
        ("claude", Path.Combine(".claude", "projects")),
        ("codex", Path.Combine(".codex", "sessions")),
        ("agy", Path.Combine(".gemini", "antigravity-cli", "brain"))
    ];

    public static string IdFor(string agent, string relativePath)
    {
        var key = agent.Trim().ToLowerInvariant() + "\n" + relativePath.Replace('\\', '/');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return "ul_" + hash[..20];
    }

    /// <summary>
    /// Id of a place row. It is a hash, so the project and worktree ids stay out of the plugin's files.
    /// </summary>
    public static string PlaceIdFor(string projectId, string? worktreeId) =>
        IdFor("place", projectId + "\n" + (worktreeId ?? ""));

    public static UsageLedgerFacts Collect(
        string? home,
        IReadOnlyList<UsageLedgerPlace> places,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(home) || !Directory.Exists(home))
        {
            return new UsageLedgerFacts(false, false, []);
        }

        var rootPath = Path.GetFullPath(home);
        var foundRoot = false;
        var files = new List<SessionFile>();
        foreach (var (agent, relative) in Roots)
        {
            var root = Path.Combine(rootPath, relative);
            if (!Directory.Exists(root))
            {
                continue;
            }

            if (!IsInside(rootPath, root))
            {
                continue;
            }

            foundRoot = true;
            Walk(root, root, agent, 0, files);
        }

        if (!foundRoot)
        {
            return new UsageLedgerFacts(false, false, []);
        }

        var weekStart = UsageLedgerWeek.WeekStart(now, zone);
        var candidates = OneFormPerConversation(files)
            .Where(file => file.Modified >= weekStart.AddHours(-36))
            .OrderByDescending(file => file.Modified)
            .ToList();
        var truncated = candidates.Count > MaxFiles;
        if (truncated)
        {
            candidates = candidates.Take(MaxFiles).ToList();
        }

        var sessions = new List<UsageLedgerObserved>();
        // Where each session sits in the list, so a sub-agent's file can be added to its parent.
        var bySession = new Dictionary<string, int>(StringComparer.Ordinal);
        // Responses already counted in this scan. A resumed session repeats them in its new file.
        var counted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in candidates)
        {
            UsageLedgerObserved? session;
            try
            {
                session = ReadSession(file, places, now, zone, counted, out var filePartial);
                truncated |= filePartial;
            }
            catch (IOException)
            {
                truncated = true;
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                truncated = true;
                continue;
            }

            if (session is null)
            {
                continue;
            }

            if (bySession.TryGetValue(session.Id, out var index))
            {
                sessions[index] = Merge(sessions[index], session);
            }
            else
            {
                bySession[session.Id] = sessions.Count;
                sessions.Add(session);
            }
        }

        return new UsageLedgerFacts(true, truncated, sessions);
    }

    private sealed record SessionFile(string Agent, string FullPath, string RelativePath, DateTimeOffset Modified);

    private const string ClaudeSubagentFolder = "subagents";

    /// <summary>
    /// Claude keeps a sub-agent's transcript under the session that started it:
    /// <c>&lt;project&gt;/&lt;session&gt;/subagents/agent-*.jsonl</c>, beside <c>&lt;project&gt;/&lt;session&gt;.jsonl</c>.
    /// Both get the same key, so the sub-agent's counts are added to that session instead of
    /// becoming a row of their own. Every other file is its own session.
    /// </summary>
    private static string SessionKey(SessionFile file)
    {
        var normalized = file.RelativePath.Replace('\\', '/');
        if (file.Agent != "claude")
        {
            return normalized;
        }

        var parts = normalized.Split('/');
        if (IsClaudeSubagent(parts))
        {
            return parts[0] + "/" + parts[1];
        }

        return parts.Length == 2 && parts[1].EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            ? parts[0] + "/" + parts[1][..^".jsonl".Length]
            : normalized;
    }

    private static bool IsSubagent(SessionFile file) =>
        file.Agent == "claude" && IsClaudeSubagent(file.RelativePath.Replace('\\', '/').Split('/'));

    private static bool IsClaudeSubagent(string[] parts) =>
        parts.Length >= 4 && string.Equals(parts[2], ClaudeSubagentFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Two files of one session. A count one of them did not report stays unknown for the session.</summary>
    private static UsageLedgerObserved Merge(UsageLedgerObserved first, UsageLedgerObserved second)
    {
        var days = new long[UsageLedgerWeek.Days];
        for (var i = 0; i < days.Length; i++)
        {
            days[i] = first.DayCounts[i] + second.DayCounts[i];
        }

        return first with
        {
            InputCount = first.InputCount + second.InputCount,
            OutputCount = first.OutputCount + second.OutputCount,
            CacheReadCount = first.CacheReadCount + second.CacheReadCount,
            CacheCreateCount = first.CacheCreateCount + second.CacheCreateCount,
            TurnCount = first.TurnCount + second.TurnCount,
            LastAt = Later(first.LastAt, second.LastAt),
            UntimedCount = first.UntimedCount + second.UntimedCount,
            DayCounts = days,
            SubagentCount = first.SubagentCount + second.SubagentCount
        };
    }

    private static DateTimeOffset? Later(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null || right is null)
        {
            return left ?? right;
        }

        return right > left ? right : left;
    }

    private const string AgyWholeTranscript = "transcript.jsonl";

    /// <summary>
    /// Antigravity keeps one conversation in four forms: <c>transcript.jsonl</c>,
    /// <c>transcript_full.jsonl</c>, and both again as chunk files. Each form repeats the same steps,
    /// so summing every file counts a conversation about four times. When a conversation folder has
    /// <c>transcript.jsonl</c>, only that file is read. A folder without one keeps all its files.
    /// </summary>
    private static List<SessionFile> OneFormPerConversation(List<SessionFile> files)
    {
        var withWhole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file.Agent == "agy" && IsAgyWholeTranscript(file))
            {
                withWhole.Add(FirstSegment(file.RelativePath));
            }
        }

        if (withWhole.Count == 0)
        {
            return files;
        }

        return files
            .Where(file => file.Agent != "agy" ||
                           !withWhole.Contains(FirstSegment(file.RelativePath)) ||
                           IsAgyWholeTranscript(file))
            .ToList();
    }

    private static bool IsAgyWholeTranscript(SessionFile file) =>
        string.Equals(Path.GetFileName(file.RelativePath), AgyWholeTranscript, StringComparison.OrdinalIgnoreCase);

    private static void Walk(string agentRoot, string directory, string agent, int depth, List<SessionFile> files)
    {
        if (depth > MaxDepth || !IsInside(agentRoot, directory))
        {
            return;
        }

        DirectoryInfo info;
        try
        {
            info = new DirectoryInfo(directory);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return;
            }
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        IEnumerable<FileSystemInfo> children;
        try
        {
            children = info.EnumerateFileSystemInfos();
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (var child in children)
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint) || IsSensitiveName(child.Name, directory: child is DirectoryInfo))
            {
                continue;
            }

            if (!IsInside(agentRoot, child.FullName))
            {
                continue;
            }

            if (child is DirectoryInfo)
            {
                Walk(agentRoot, child.FullName, agent, depth + 1, files);
                continue;
            }

            if (!child.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = Path.GetRelativePath(agentRoot, child.FullName);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                continue;
            }

            DateTimeOffset modified;
            try
            {
                modified = new DateTimeOffset(child.LastWriteTimeUtc, TimeSpan.Zero);
            }
            catch (IOException)
            {
                continue;
            }

            files.Add(new SessionFile(agent, child.FullName, relative, modified));
        }
    }

    /// <summary>
    /// File names that look like credentials are skipped. Directory names are skipped only when the
    /// directory itself is a credential folder, so a project path that merely contains the word
    /// "token" is still readable.
    /// </summary>
    private static bool IsSensitiveName(string name, bool directory)
    {
        var lower = name.ToLowerInvariant();
        if (directory)
        {
            return lower is "credentials" or ".credentials" or "auth" ||
                   lower.Contains("credential", StringComparison.Ordinal) ||
                   lower.Contains("password", StringComparison.Ordinal);
        }

        return lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower is "auth.json" or ".credentials.json";
    }

    private static bool IsInside(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(path);
        return full.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
               full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static UsageLedgerObserved? ReadSession(
        SessionFile file,
        IReadOnlyList<UsageLedgerPlace> places,
        DateTimeOffset now,
        TimeZoneInfo zone,
        HashSet<string> counted,
        out bool partial)
    {
        partial = false;
        var lines = ReadLines(file.FullPath, out partial);
        DateTimeOffset? earliest = null;
        string? cwd = null;
        var deltas = new List<UsageLedgerLine>();
        var snapshots = new List<UsageLedgerLine>();
        var responses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!UsageLedgerRead.TryParse(line, out var parsed))
            {
                continue;
            }

            if (parsed.At is { } at && (earliest is null || at < earliest))
            {
                earliest = at;
            }

            if (cwd is null && parsed.Cwd is not null)
            {
                cwd = parsed.Cwd;
            }

            if (!parsed.HasUsage)
            {
                continue;
            }

            if (parsed.Snapshot)
            {
                snapshots.Add(parsed);
                continue;
            }

            if (parsed.ResponseKey is { } key)
            {
                if (counted.Contains(key))
                {
                    continue;
                }

                if (responses.TryGetValue(key, out var index))
                {
                    // The same response again. Keep the larger report: a line written mid-stream is smaller.
                    if (parsed.Input + parsed.Output > deltas[index].Input + deltas[index].Output)
                    {
                        deltas[index] = parsed;
                    }

                    continue;
                }

                responses[key] = deltas.Count;
            }

            deltas.Add(parsed);
        }

        counted.UnionWith(responses.Keys);
        var place = file.Agent == "claude"
            ? MatchEncoded(FirstSegment(file.RelativePath), places)
            : MatchCwd(cwd, places);
        var observed = snapshots.Count > 0
            ? FromSnapshots(file, place, snapshots, earliest, now, zone)
            : FromDeltas(file, place, deltas, now, zone);
        return observed is { InputCount: 0, OutputCount: 0 } ? null : observed;
    }

    private static UsageLedgerObserved? FromDeltas(
        SessionFile file,
        UsageLedgerPlace? place,
        List<UsageLedgerLine> deltas,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        if (deltas.Count == 0)
        {
            return null;
        }

        var anyTime = deltas.Exists(line => line.At is not null);
        long input = 0;
        long output = 0;
        long cacheRead = 0;
        long cacheCreate = 0;
        var readKnown = true;
        var createKnown = true;
        var turns = 0;
        DateTimeOffset? last = null;
        var days = new long[UsageLedgerWeek.Days];
        long untimed = 0;

        foreach (var line in deltas)
        {
            if (anyTime)
            {
                if (line.At is not { } at || UsageLedgerWeek.DayIndex(at, now, zone) is not { } day)
                {
                    continue;
                }

                Add(line, ref input, ref output, ref cacheRead, ref cacheCreate, ref readKnown, ref createKnown);
                days[day] += line.Input + line.Output;
                turns++;
                if (last is null || at > last)
                {
                    last = at;
                }
            }
            else if (UsageLedgerWeek.DayIndex(file.Modified, now, zone) is not null)
            {
                Add(line, ref input, ref output, ref cacheRead, ref cacheCreate, ref readKnown, ref createKnown);
                untimed += line.Input + line.Output;
                turns++;
            }
        }

        if (turns == 0)
        {
            return null;
        }

        return Finish(file, place, input, output, readKnown ? cacheRead : null, createKnown ? cacheCreate : null, turns, last, untimed, days);
    }

    private static UsageLedgerObserved? FromSnapshots(
        SessionFile file,
        UsageLedgerPlace? place,
        List<UsageLedgerLine> snapshots,
        DateTimeOffset? earliest,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var timed = snapshots.Where(line => line.At is not null).OrderBy(line => line.At).ToList();
        if (timed.Count != snapshots.Count)
        {
            // A cumulative counter with no time, mixed with timed samples, cannot be split by week.
            if (timed.Count > 0)
            {
                return null;
            }

            if (UsageLedgerWeek.DayIndex(file.Modified, now, zone) is null)
            {
                return null;
            }

            var last = snapshots[^1];
            var untimedTotal = last.Input + last.Output;
            return Finish(file, place, last.Input, last.Output, last.CacheRead, last.CacheCreate, 1, null, untimedTotal, new long[UsageLedgerWeek.Days]);
        }

        UsageLedgerLine? before = null;
        UsageLedgerLine? inside = null;
        foreach (var line in timed)
        {
            if (UsageLedgerWeek.IsBeforeWeek(line.At!.Value, now, zone))
            {
                before = line;
            }
            else if (UsageLedgerWeek.DayIndex(line.At.Value, now, zone) is not null)
            {
                inside = line;
            }
        }

        if (inside is null)
        {
            return null;
        }

        long input;
        long output;
        long? cacheRead;
        long? cacheCreate;
        if (before is null)
        {
            if (earliest is not null && UsageLedgerWeek.IsBeforeWeek(earliest.Value, now, zone))
            {
                return null;
            }

            input = inside.Value.Input;
            output = inside.Value.Output;
            cacheRead = inside.Value.CacheRead;
            cacheCreate = inside.Value.CacheCreate;
        }
        else
        {
            input = Math.Max(0, inside.Value.Input - before.Value.Input);
            output = Math.Max(0, inside.Value.Output - before.Value.Output);
            cacheRead = Subtract(inside.Value.CacheRead, before.Value.CacheRead);
            cacheCreate = Subtract(inside.Value.CacheCreate, before.Value.CacheCreate);
        }

        var days = new long[UsageLedgerWeek.Days];
        long untimed = 0;
        var insideDay = UsageLedgerWeek.DayIndex(inside.Value.At!.Value, now, zone);
        var earliestDay = earliest is null ? null : UsageLedgerWeek.DayIndex(earliest.Value, now, zone);
        var total = input + output;
        if (before is null && insideDay is { } day && earliestDay == day)
        {
            days[day] = total;
        }
        else
        {
            // The counter does not say which day the counts belong to.
            untimed = total;
        }

        var turns = timed.Count(line => UsageLedgerWeek.DayIndex(line.At!.Value, now, zone) is not null);
        return Finish(file, place, input, output, cacheRead, cacheCreate, Math.Max(1, turns), inside.Value.At, untimed, days);
    }

    private static void Add(
        UsageLedgerLine line,
        ref long input,
        ref long output,
        ref long cacheRead,
        ref long cacheCreate,
        ref bool readKnown,
        ref bool createKnown)
    {
        input += line.Input;
        output += line.Output;
        if (line.CacheRead is { } read)
        {
            cacheRead += read;
        }
        else
        {
            readKnown = false;
        }

        if (line.CacheCreate is { } created)
        {
            cacheCreate += created;
        }
        else
        {
            createKnown = false;
        }
    }

    private static long? Subtract(long? later, long? earlier)
    {
        if (later is null || earlier is null)
        {
            return null;
        }

        return Math.Max(0, later.Value - earlier.Value);
    }

    private static UsageLedgerObserved Finish(
        SessionFile file,
        UsageLedgerPlace? place,
        long input,
        long output,
        long? cacheRead,
        long? cacheCreate,
        int turns,
        DateTimeOffset? lastAt,
        long untimed,
        long[] days) =>
        new(
            IdFor(file.Agent, SessionKey(file)),
            file.Agent,
            place?.Name ?? "",
            place?.ProjectId,
            place?.WorktreeId,
            input,
            output,
            cacheRead,
            cacheCreate,
            turns,
            lastAt,
            untimed,
            days,
            IsSubagent(file) ? 1 : 0);

    private static UsageLedgerPlace? MatchEncoded(string encodedDirectory, IReadOnlyList<UsageLedgerPlace> places)
    {
        if (string.IsNullOrWhiteSpace(encodedDirectory))
        {
            return null;
        }

        UsageLedgerPlace? best = null;
        var bestLength = -1;
        foreach (var place in places)
        {
            if (string.IsNullOrWhiteSpace(place.Path))
            {
                continue;
            }

            var key = ClaudeSessionCatalog.EncodeProjectDirectory(place.Path);
            if (!string.Equals(key, encodedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (key.Length > bestLength || (key.Length == bestLength && place.WorktreeId is not null && best?.WorktreeId is null))
            {
                best = place;
                bestLength = key.Length;
            }
        }

        return best;
    }

    private static UsageLedgerPlace? MatchCwd(string? cwd, IReadOnlyList<UsageLedgerPlace> places)
    {
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }

        UsageLedgerPlace? best = null;
        var bestLength = -1;
        foreach (var place in places)
        {
            if (!WorkspacePath.IsSameOrUnder(cwd, place.Path))
            {
                continue;
            }

            var length = WorkspacePath.Normalize(place.Path).Length;
            if (length > bestLength || (length == bestLength && place.WorktreeId is not null && best?.WorktreeId is null))
            {
                best = place;
                bestLength = length;
            }
        }

        return best;
    }

    private static string FirstSegment(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var slash = normalized.IndexOf('/');
        return slash < 0 ? normalized : normalized[..slash];
    }

    private static List<string> ReadLines(string path, out bool partial)
    {
        partial = false;
        var lines = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        if (length > HeadBytes + TailBytes)
        {
            partial |= ReadRange(stream, 0, HeadBytes, skipPartialFirst: false, lines);
            var tailStart = Math.Max(HeadBytes, length - TailBytes);
            if (tailStart < length)
            {
                partial |= ReadRange(stream, tailStart, length - tailStart, skipPartialFirst: true, lines);
            }

            partial = true;
            return lines;
        }

        partial = ReadRange(stream, 0, length, skipPartialFirst: false, lines);
        return lines;
    }

    private static bool ReadRange(FileStream stream, long start, long count, bool skipPartialFirst, List<string> lines)
    {
        stream.Position = start;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);
        var remaining = count;
        var skipping = skipPartialFirst;
        var skippedLongLine = false;
        while (remaining > 0)
        {
            var line = ReadLineBounded(reader, UsageLedgerRead.MaxLineChars, ref remaining, out var tooLong, out var eof);
            if (eof)
            {
                break;
            }

            if (tooLong)
            {
                skippedLongLine = true;
            }

            if (skipping)
            {
                skipping = false;
                continue;
            }

            if (!tooLong && line is { Length: > 0 })
            {
                lines.Add(line);
            }
        }

        return skippedLongLine;
    }

    private static string? ReadLineBounded(StreamReader reader, int maxChars, ref long remaining, out bool tooLong, out bool eof)
    {
        tooLong = false;
        eof = false;
        if (remaining <= 0)
        {
            eof = true;
            return null;
        }

        var builder = new StringBuilder();
        while (remaining > 0)
        {
            var next = reader.Read();
            if (next < 0)
            {
                eof = builder.Length == 0 && !tooLong;
                return eof ? null : builder.ToString();
            }

            var ch = (char)next;
            remaining -= Utf8Bytes(ch);
            if (ch == '\n')
            {
                return builder.ToString().TrimEnd('\r');
            }

            if (builder.Length < maxChars)
            {
                builder.Append(ch);
            }
            else
            {
                tooLong = true;
            }
        }

        return tooLong ? null : builder.ToString().TrimEnd('\r');
    }

    /// <summary>
    /// Bytes one decoded character took in the file. The head and tail ranges are byte ranges, so
    /// counting characters would let the head of a file with non-ASCII text run into its tail and
    /// read those lines twice. A surrogate is half of a four-byte character. U+FFFD usually stands
    /// for one byte that was not valid UTF-8, and counting it low only reads a little further.
    /// </summary>
    private static int Utf8Bytes(char ch) => (int)ch switch
    {
        < 0x80 => 1,
        < 0x800 => 2,
        0xFFFD => 1,
        _ => char.IsSurrogate(ch) ? 2 : 3
    };
}
