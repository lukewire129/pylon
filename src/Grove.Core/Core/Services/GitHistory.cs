namespace Grove.Core.Core.Services;

/// <summary>One commit of <c>git log</c>. <see cref="Refs"/> are the branch/tag names pointing at it (HEAD included).</summary>
public sealed record GitCommitInfo(
    string Hash,
    string ShortHash,
    string Subject,
    string Author,
    DateTimeOffset Date,
    IReadOnlyList<string> Refs);

/// <summary>A file a commit touched, against its first parent. <see cref="OldPath"/> is set for renames.</summary>
public sealed record GitCommitFile(string StatusCode, string Path, string? OldPath);

public static class GitHistoryParser
{
    // Field/record separators that never appear in commit subjects or names.
    public const char FieldSeparator = '\u001f';
    public const char RecordSeparator = '\u001e';

    /// <summary>The <c>git log --format</c> that <see cref="ParseLog"/> reads.</summary>
    public const string LogFormat = "%H%x1f%h%x1f%s%x1f%an%x1f%aI%x1f%D%x1e";

    public static IReadOnlyList<GitCommitInfo> ParseLog(string output)
    {
        var commits = new List<GitCommitInfo>();
        foreach (var record in output.Split(RecordSeparator))
        {
            var fields = record.Trim('\r', '\n').Split(FieldSeparator);
            if (fields.Length < 6 || fields[0].Length == 0)
            {
                continue;
            }

            var date = DateTimeOffset.TryParse(fields[4], out var parsed) ? parsed : DateTimeOffset.MinValue;
            commits.Add(new GitCommitInfo(fields[0], fields[1], fields[2], fields[3], date, ParseRefs(fields[5])));
        }

        return commits;
    }

    /// <summary>"HEAD -> main, tag: v1, origin/main" → ["HEAD", "main", "v1", "origin/main"].</summary>
    private static IReadOnlyList<string> ParseRefs(string decoration)
    {
        var refs = new List<string>();
        foreach (var part in decoration.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var arrow = part.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrow >= 0)
            {
                refs.Add(part[..arrow]);
                refs.Add(part[(arrow + 4)..]);
            }
            else
            {
                refs.Add(part.StartsWith("tag: ", StringComparison.Ordinal) ? part[5..] : part);
            }
        }

        return refs;
    }

    /// <summary>Reads <c>git diff-tree --name-status</c> lines: "M\tpath", "R100\told\tnew".</summary>
    public static IReadOnlyList<GitCommitFile> ParseNameStatus(string output)
    {
        var files = new List<GitCommitFile>();
        foreach (var line in output.Split('\n'))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length < 2 || fields[0].Length == 0)
            {
                continue;
            }

            var code = fields[0][..1];
            files.Add(fields.Length >= 3 && code is "R" or "C"
                ? new GitCommitFile(code, fields[2], fields[1])
                : new GitCommitFile(code, fields[1], null));
        }

        return files;
    }
}
