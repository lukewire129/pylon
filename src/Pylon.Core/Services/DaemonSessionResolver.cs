namespace Pylon.Core.Services;

/// <summary>
/// Turns what a person (or an agent) typed into one daemon terminal session. Tried in order, the first stage
/// that matches anything decides: exact key, exact working directory, exact "project/pane" address (e.g.
/// "pylon/review", "pylon/2"), exact custom pane alias, unique key prefix, exact display name or folder name,
/// then a substring match. More than one match at that stage is reported as ambiguous instead of guessing,
/// because the result decides whose terminal receives typed input.
/// </summary>
public static class DaemonSessionResolver
{
    public sealed record Resolution(DaemonSessionInfo? Session, IReadOnlyList<DaemonSessionInfo> Candidates)
    {
        public bool IsAmbiguous => Session is null && Candidates.Count > 1;
    }

    /// <summary>
    /// Cleans a user-provided pane alias so it is safe in <c>project/pane</c> addresses (no slashes or control chars).
    /// Returns null when blank so the pane falls back to its default numeric slot ("1", "2", ...).
    /// </summary>
    public static string? NormalizePaneName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = new string(raw.Trim()
            .Where(c => !char.IsControl(c) && c is not '/' and not '\\')
            .ToArray())
            .Trim();
        if (cleaned.Length > 32)
        {
            cleaned = cleaned[..32].TrimEnd();
        }

        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    /// <summary>
    /// Formats a pane header/address label: <c>project/pane</c> when a custom pane name is set or multiple panes
    /// exist for the project, otherwise just <c>project</c>.
    /// </summary>
    public static string FormatPaneAddress(string baseName, string? customPaneName, int paneIndex, int paneCount)
    {
        var cleanBase = string.IsNullOrWhiteSpace(baseName) ? "terminal" : baseName.Trim();
        var cleanPane = NormalizePaneName(customPaneName);
        if (!string.IsNullOrWhiteSpace(cleanPane))
        {
            return $"{cleanBase}/{cleanPane}";
        }

        return paneCount > 1 ? $"{cleanBase}/{Math.Max(1, paneIndex)}" : cleanBase;
    }

    /// <summary>
    /// Computes the human-addressable name for each session (e.g. "pylon" for a lone pane, "pylon/1" &amp; "pylon/2"
    /// for unnamed split panes, or "pylon/review" when a pane name is set).
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildAddresses(IReadOnlyList<DaemonSessionInfo> sessions)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sessions.Count == 0)
        {
            return result;
        }

        var groups = sessions
            .GroupBy(BaseNameOf, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var ordered = group.OrderBy(s => s.CreatedAt).ThenBy(s => s.SessionKey, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var s = ordered[i];
                var address = FormatPaneAddress(group.Key, s.PaneName, paneIndex: i + 1, paneCount: ordered.Count);
                result[s.SessionKey] = address;
            }
        }

        return result;
    }

    public static Resolution Resolve(IReadOnlyList<DaemonSessionInfo> sessions, string? query)
    {
        var none = new Resolution(null, Array.Empty<DaemonSessionInfo>());
        if (string.IsNullOrWhiteSpace(query))
        {
            return none;
        }

        var q = query.Trim();
        var qDir = NormalizeDir(q);
        var addresses = BuildAddresses(sessions);
        // Accept both "project/pane" and "project:pane" (when not a Windows drive letter or full SessionKey).
        var qSlash = q.Replace('\\', '/');
        var qColonAsSlash = LooksLikeProjectColonPane(q) ? q.Replace(':', '/') : null;

        bool MatchesAddress(DaemonSessionInfo s, string target)
        {
            if (addresses.TryGetValue(s.SessionKey, out var addr) && Eq(addr, target))
            {
                return true;
            }

            // Also match "<folder>/<pane>" even if DisplayName differs from folder name.
            var folder = LastSegment(s.WorkingDirectory);
            var paneToken = addresses.TryGetValue(s.SessionKey, out var a) && a.IndexOf('/') is var slash and >= 0
                ? a[(slash + 1)..]
                : NormalizePaneName(s.PaneName);
            return !string.IsNullOrWhiteSpace(folder) && !string.IsNullOrWhiteSpace(paneToken) &&
                   Eq($"{folder}/{paneToken}", target);
        }

        var stages = new Func<DaemonSessionInfo, bool>[]
        {
            s => Eq(s.SessionKey, q),
            s => Eq(NormalizeDir(s.WorkingDirectory), qDir),
            s => MatchesAddress(s, qSlash) || (qColonAsSlash is not null && MatchesAddress(s, qColonAsSlash)),
            s => NormalizePaneName(s.PaneName) is { } pn && Eq(pn, q),
            s => s.SessionKey.StartsWith(q, StringComparison.OrdinalIgnoreCase),
            s => (!string.IsNullOrWhiteSpace(s.DisplayName) && Eq(s.DisplayName.Trim(), q))
                 || Eq(LastSegment(s.WorkingDirectory), q),
            s => s.SessionKey.Contains(q, StringComparison.OrdinalIgnoreCase)
                 || (addresses.TryGetValue(s.SessionKey, out var addr) && addr.Contains(qSlash, StringComparison.OrdinalIgnoreCase))
                 || (!string.IsNullOrWhiteSpace(s.PaneName) && s.PaneName.Contains(q, StringComparison.OrdinalIgnoreCase))
                 || (!string.IsNullOrWhiteSpace(s.DisplayName) && s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                 || s.WorkingDirectory.Contains(q, StringComparison.OrdinalIgnoreCase)
                 || (s.ActiveAgent?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false),
        };

        foreach (var stage in stages)
        {
            var hits = sessions.Where(stage).ToList();
            if (hits.Count == 1)
            {
                return new Resolution(hits[0], hits);
            }

            if (hits.Count > 1)
            {
                return new Resolution(null, hits);
            }
        }

        return none;
    }

    private static string BaseNameOf(DaemonSessionInfo session)
    {
        if (!string.IsNullOrWhiteSpace(session.DisplayName))
        {
            return session.DisplayName.Trim();
        }

        var folder = LastSegment(session.WorkingDirectory);
        return string.IsNullOrWhiteSpace(folder) ? session.SessionKey : folder;
    }

    private static bool LooksLikeProjectColonPane(string q)
    {
        var idx = q.IndexOf(':');
        return idx > 1 && idx < q.Length - 1 && q.IndexOf(':', idx + 1) < 0 && !q.Contains('\\') && !q.Contains('/');
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeDir(string path) =>
        path.Trim().Replace('/', '\\').TrimEnd('\\');

    private static string LastSegment(string path)
    {
        var normalized = NormalizeDir(path);
        var i = normalized.LastIndexOf('\\');
        return i >= 0 ? normalized[(i + 1)..] : normalized;
    }
}
