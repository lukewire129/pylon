namespace Pylon.Core.Services;

/// <summary>
/// Turns what a person (or an agent) typed into one daemon terminal session. Tried in order, the first stage
/// that matches anything decides: exact key, exact working directory, unique key prefix, exact display name
/// or folder name, then a substring of key / display name / directory / agent name. More than one match at
/// that stage is reported as ambiguous instead of guessing, because the result decides whose terminal receives
/// typed input.
/// </summary>
public static class DaemonSessionResolver
{
    public sealed record Resolution(DaemonSessionInfo? Session, IReadOnlyList<DaemonSessionInfo> Candidates)
    {
        public bool IsAmbiguous => Session is null && Candidates.Count > 1;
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
        var stages = new Func<DaemonSessionInfo, bool>[]
        {
            s => Eq(s.SessionKey, q),
            s => Eq(NormalizeDir(s.WorkingDirectory), qDir),
            s => s.SessionKey.StartsWith(q, StringComparison.OrdinalIgnoreCase),
            s => (!string.IsNullOrWhiteSpace(s.DisplayName) && Eq(s.DisplayName.Trim(), q))
                 || Eq(LastSegment(s.WorkingDirectory), q),
            s => s.SessionKey.Contains(q, StringComparison.OrdinalIgnoreCase)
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
