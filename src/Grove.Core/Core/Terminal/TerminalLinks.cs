using System.Globalization;
using System.Text.RegularExpressions;

namespace Grove.Core.Core.Terminal;

/// <summary>Finds the URL or file path under a screen cell, for Ctrl+click in the terminal.</summary>
public static class TerminalLinks
{
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""'`]+", RegexOptions.Compiled);

    // Drive path, or a relative/unix path that has a leading ./ ../ ~/ / or a file extension in its last segment
    // (so "and/or" or "1/2" in prose are not links). Optional :line[:col] suffix.
    private static readonly Regex PathRegex = new(
        @"(?<![\w/\\.:~-])(?:[A-Za-z]:[\\/][^\s<>""'`|*?:]*|(?:\.{1,2}|~)?[\\/][^\s<>""'`|*?:]+|[\w.@-]+(?:[\\/][^\s<>""'`|*?:]+)+)(?::\d+){0,2}",
        RegexOptions.Compiled);

    private static readonly Regex LineSuffix = new(@"(?::\d+){1,2}$", RegexOptions.Compiled);
    private static readonly Regex HasExtension = new(@"\.[A-Za-z0-9]{1,8}(?::\d+){0,2}$", RegexOptions.Compiled);

    /// <param name="col">Cell column; a wide (Korean) character occupies two cells.</param>
    public static string? FindAt(VtScreenBuffer screen, int row, int col)
    {
        if (row < 0 || row >= screen.Rows || col < 0 || col >= screen.Cols)
        {
            return null;
        }

        // GetRowText has one text element per non-continuation cell.
        var element = 0;
        for (var c = 0; c <= col; c++)
        {
            if (!screen.IsWideContinuation(row, c))
            {
                element++;
            }
        }

        var text = screen.GetRowText(row);
        var starts = StringInfo.ParseCombiningCharacters(text);
        return element - 1 < starts.Length ? FindAt(text, starts[element - 1]) : null;
    }

    /// <param name="index">Index into <paramref name="text"/> (UTF-16 position).</param>
    public static string? FindAt(string text, int index)
    {
        if (index < 0 || index >= text.Length)
        {
            return null;
        }

        var urlSpans = new List<(int Start, int End)>();
        foreach (Match m in UrlRegex.Matches(text))
        {
            var value = TrimTrailing(m.Value);
            urlSpans.Add((m.Index, m.Index + value.Length));
            if (index >= m.Index && index < m.Index + value.Length)
            {
                return value;
            }
        }

        foreach (Match m in PathRegex.Matches(text))
        {
            var value = TrimTrailing(m.Value);
            if (index < m.Index || index >= m.Index + value.Length ||
                urlSpans.Any(s => m.Index < s.End && m.Index + value.Length > s.Start) ||
                !LooksLikePath(value))
            {
                continue;
            }

            return value;
        }

        return null;
    }

    /// <summary>
    /// What to hand to the shell for a <see cref="FindAt(string,int)"/> result: URLs as-is, files without
    /// the :line[:col] suffix, resolved against <paramref name="workingDirectory"/>. Null when the file doesn't exist.
    /// </summary>
    public static string? ToOpenTarget(string match, string? workingDirectory)
    {
        if (match.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            match.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return match;
        }

        var path = LineSuffix.Replace(match, string.Empty);
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        if (!Path.IsPathRooted(path) || (path.Length > 0 && path[0] is '/' or '\\' && !Path.IsPathFullyQualified(path)))
        {
            if (string.IsNullOrEmpty(workingDirectory))
            {
                return null;
            }

            path = Path.Combine(workingDirectory, path.TrimStart('/', '\\'));
        }

        try
        {
            path = Path.GetFullPath(path);
            return File.Exists(path) || Directory.Exists(path) ? path : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool LooksLikePath(string value)
    {
        if (value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':')
        {
            return true;
        }

        if (value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith(".\\", StringComparison.Ordinal) ||
            value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith("..\\", StringComparison.Ordinal) ||
            value.StartsWith("~/", StringComparison.Ordinal))
        {
            return true;
        }

        return HasExtension.IsMatch(value);
    }

    private static string TrimTrailing(string value)
    {
        while (value.Length > 0)
        {
            var last = value[^1];
            var unbalancedClose = last == ')' && !value.Contains('(');
            if (last is '.' or ',' or ';' or '\'' or '"' or ':' or '!' or ']' or '>' or '}' || unbalancedClose)
            {
                value = value[..^1];
                continue;
            }

            break;
        }

        return value;
    }
}
