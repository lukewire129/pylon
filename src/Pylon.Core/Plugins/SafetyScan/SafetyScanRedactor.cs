using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Last pass before summary.json is written. Findings are not supposed to carry secret values;
/// this still replaces anything that looks like one, so a bug cannot publish it.
/// </summary>
public static class SafetyScanRedactor
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex[] ValuePatterns =
    [
        Compile(@"\bAKIA[0-9A-Z]{16}\b", ignoreCase: false),
        Compile(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b", ignoreCase: false),
        Compile(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", ignoreCase: false),
        Compile(@"\bsk-[A-Za-z0-9]{20,}\b", ignoreCase: false),
        Compile(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", ignoreCase: false),
        Compile(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", ignoreCase: false),
        Compile(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]{0,400}?-----END [A-Z ]*PRIVATE KEY-----", ignoreCase: false),
    ];

    public static bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var pattern in ValuePatterns)
        {
            try
            {
                if (pattern.IsMatch(text))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Treat a timeout as a secret so the summary is not published.
                return true;
            }
        }

        return false;
    }

    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var scrubbed = text;
        foreach (var pattern in ValuePatterns)
        {
            try
            {
                scrubbed = pattern.Replace(scrubbed, "[redacted]");
            }
            catch (RegexMatchTimeoutException)
            {
                return text;
            }
        }

        return scrubbed;
    }

    private static Regex Compile(string pattern, bool ignoreCase) =>
        new(
            pattern,
            RegexOptions.CultureInvariant | RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
            MatchTimeout);
}
