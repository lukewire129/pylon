using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Pylon.Core.Domain;

namespace Pylon.Core.Plugins.InstructionHealth;

public static class InstructionHealthSeverities
{
    public const string High = "high";
    public const string Warning = "warning";
}

/// <summary>
/// Stable rule codes. The card translates them. Evidence is a short derived sentence, never the file body.
/// </summary>
public static class InstructionHealthRulesCodes
{
    public const string MissingPath = "missing-path";
    public const string OutsidePath = "outside-path";
    public const string Symlink = "symlink";
    public const string UnknownScript = "unknown-script";
    public const string NoSolution = "no-solution";
    public const string Bloated = "bloated";
    public const string HeavyLine = "heavy-line";
    public const string Duplicate = "duplicate";
    public const string Stale = "stale";
    public const string Unreadable = "unreadable";

    public static readonly IReadOnlyList<string> All =
    [
        MissingPath, OutsidePath, Symlink, UnknownScript, NoSolution, Bloated, HeavyLine, Duplicate, Stale, Unreadable
    ];

    public static bool CanFix(string rule) => rule is not (Symlink or Unreadable);
}

/// <summary>How a path mentioned in an instruction file sits inside the worktree. Links are not followed.</summary>
public enum InstructionPathState
{
    Found,
    Missing,
    Linked
}

/// <summary>One registered folder the scanner may read. Paths stay in the core.</summary>
public sealed record InstructionHealthRoot(string ProjectId, string ProjectName, string RootPath, string? WorktreeId);

/// <summary>
/// package.json as the scanner saw it. <see cref="Unreadable"/> means a file was there but was not a normal
/// file we could parse, so script names are not used (a missing script is not reported).
/// </summary>
public readonly record struct InstructionScriptInfo(bool FoundFile, bool Unreadable, IReadOnlySet<string> Names)
{
    public static InstructionScriptInfo None { get; } = new(false, false, new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>One instruction file after the core read it. <see cref="Text"/> is the capped head, not stored in the summary.</summary>
public sealed record InstructionHealthSource(
    string RelativePath,
    string Name,
    string Text,
    long Utf8Bytes,
    bool TruncatedRead,
    bool Binary,
    DateTimeOffset? InstructionAt,
    DateTimeOffset? HeadAt,
    InstructionScriptInfo Scripts);

public sealed record InstructionHealthFile(
    string RelativePath,
    string Name,
    long EstimatedTokens,
    int LineCount,
    int HeaviestLineShare,
    bool TruncatedRead);

public sealed record InstructionHealthFinding(
    string Rule,
    string Severity,
    string RelativePath,
    int Line,
    int? SharePercent,
    string Evidence,
    string DetailKey,
    bool CanFix);

public sealed record InstructionHealthAnalysis(
    IReadOnlyList<InstructionHealthFile> Files,
    IReadOnlyList<InstructionHealthFinding> Findings,
    bool Truncated);

/// <summary>
/// One worktree after a scan. <see cref="RootPath"/> and <see cref="WorktreeId"/> never go into the plugin summary.
/// </summary>
public sealed record InstructionHealthTree(
    string ProjectId,
    string ProjectName,
    string RootPath,
    string? WorktreeId,
    bool Truncated,
    IReadOnlyList<InstructionHealthFile> Files,
    IReadOnlyList<InstructionHealthFinding> Findings);

/// <summary>
/// Rule checks for AGENTS.md and CLAUDE.md. No tokenizer, no network, no process.
/// Open questions, settled on the safe side:
/// tokens are ceil(utf-8 bytes / 4), not a model tokenizer;
/// contradiction detection is not attempted (exact duplicate lines only);
/// Pylon context snapshots are not an input — only these two file names, inside the worktree.
/// </summary>
public static partial class InstructionHealthRules
{
    public const int IdHexLength = 20;
    public const int MaxReadBytes = 256 * 1024;
    public const int MaxRelativeChars = 180;
    public const int MaxEvidenceChars = 160;
    public const int MaxExcerptChars = 80;
    public const int MaxProjectNameChars = 120;
    public const int MaxMentionsPerFile = 50;
    public const int MaxDuplicateFindings = 30;
    public const int BloatTokens = 2_000;
    public const int HighTokens = 8_000;
    public const int BloatLines = 300;
    public const int HighLines = 800;
    public const int HeavySharePercent = 20;
    public const int HeavyMinTokens = 80;
    public const int DuplicateMinChars = 40;
    public const int StaleDays = 90;
    public const int KeyRunShortWords = 4;
    public const int MaxFilesPerTree = 40;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".fsproj", ".md", ".json", ".js", ".jsx", ".ts", ".tsx",
        ".mjs", ".cjs", ".py", ".go", ".rs", ".java", ".kt", ".yml", ".yaml", ".toml", ".xml",
        ".props", ".targets", ".ps1", ".sh", ".html", ".css", ".sql", ".config", ".cshtml", ".razor",
        ".xaml", ".fs", ".vb", ".cpp", ".h", ".hpp", ".c", ".rb", ".php", ".gradle"
    };

    // Characters a file or folder name in an instruction file does not carry: globs, variables, placeholders,
    // assignments, lists, quotes. A token with one of them is a command or an expression, not a path.
    private static readonly char[] NotInPaths =
        ['*', '?', '$', '{', '}', '|', '<', '>', '=', ',', ';', '&', '!', '^', '%', '#', '"', '\'', '`'];

    // "application/json" and its kind: a media type, unless the second part is a file name.
    private static readonly HashSet<string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application", "audio", "font", "image", "message", "model", "multipart", "text", "video"
    };

    // "origin/main", "refs/heads/main": a git ref.
    private static readonly HashSet<string> RefRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "origin", "upstream", "refs", "remotes"
    };

    // "feature/foo", "fix/login": a branch name when it is two parts and the second is not a file name.
    private static readonly HashSet<string> BranchPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "feature", "feat", "fix", "bugfix", "hotfix", "chore"
    };

    // Folders a build or a tool makes. A path through one exists or not depending on what was run last.
    private static readonly HashSet<string> GeneratedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", "build", "out", "target", "coverage", "TestResults",
        "artifacts", ".next", ".venv", "venv", "__pycache__", ".cache", ".gradle"
    };

    // First folder of an absolute path on Linux or macOS. Only used when the worktree has no such folder.
    private static readonly HashSet<string> SystemRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "boot", "dev", "etc", "home", "lib", "lib64", "mnt", "opt", "proc", "root", "run", "sbin",
        "srv", "sys", "tmp", "usr", "var", "Users", "Volumes", "Library", "Applications", "System", "private"
    };

    // "[issue](../../issues/12)" climbs out of the file tree on purpose: it is a link to a page of the hosting site.
    private static readonly HashSet<string> HostingPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "issues", "pull", "pulls", "wiki", "actions", "releases", "discussions", "tree", "blob", "compare",
        "commit", "commits"
    };

    [GeneratedRegex("^doc_[0-9a-f]{20}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileIdPattern();

    [GeneratedRegex("^ins_[0-9a-f]{20}$", RegexOptions.CultureInvariant)]
    private static partial Regex FindingIdPattern();

    [GeneratedRegex(@"\[[^\]]*\]\(([^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"https?://\S+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\b(?:npm|pnpm|yarn|bun)\s+run\s+([A-Za-z0-9:_-]{1,40})\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RunScriptPattern();

    [GeneratedRegex(@"\bnpm\s+(test|start)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NpmAliasPattern();

    [GeneratedRegex(@"\bdotnet\s+(test|build|run)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DotnetPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    // A name that stands for "the file you are about to make": new-skill, my_app, your-module, example.ts, NNNN-title.
    [GeneratedRegex(@"^(?:(?:new|my|your|some)[-_]|(?:example|sample|placeholder|filename)(?:$|[-_.])|x{3,}|n{3,})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderNamePattern();

    // The same in CamelCase: MyComponent.tsx, YourService.cs.
    [GeneratedRegex(@"^(?:My|Your)[A-Z]", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderTypePattern();

    // A drive path anywhere in the text: "C:\Users" or "D:/Work".
    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePathPattern();

    // A path that starts at a root: "/opt/acme", "//server/share". The slash has to start the word. A slash after
    // a name character is the inside of a relative path ("src/Users/UserService.cs", "and/or") or a closing tag.
    [GeneratedRegex(@"(?<![\p{L}\p{N}_.\-/<)\]}*%$@+~])/{1,2}[\p{L}\p{N}_.~-]", RegexOptions.CultureInvariant)]
    private static partial Regex RootedPathPattern();

    // The name may go on after the word, as in AWS_SECRET_ACCESS_KEY= or GITHUB_TOKEN_VALUE:.
    [GeneratedRegex(@"(token|secret|password|passwd|credential|authorization|api[-_]?key)[A-Za-z0-9_-]*\s*[:=]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignmentPattern();

    // GitHub tokens join the prefix with an underscore (ghp_, gho_, github_pat_), the others with a hyphen.
    [GeneratedRegex(@"\b(?:sk-|xox[baprs]-|gh[pousr]_|github_pat_)[A-Za-z0-9_\-]{8,}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SecretPrefixPattern();

    // An AWS access key id: AKIA or ASIA and sixteen more capitals or digits.
    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsKeyIdPattern();

    // 32 or more hex digits on their own, letters and digits both: a hash or an API key. A row of one letter
    // ("aaaa") is filler. The group is atomic so a very long line stays cheap.
    [GeneratedRegex(@"(?<![0-9A-Za-z])(?>[0-9A-Fa-f]{32,})(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex LongHexPattern();

    // A key with no name and no prefix is a long unbroken run of base64 characters (an AWS secret key is 40).
    [GeneratedRegex(@"[A-Za-z0-9+/_-]{32,}", RegexOptions.CultureInvariant)]
    private static partial Regex LongRunPattern();

    // The words inside such a run: an acronym, a word with or without its capital, a number.
    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex RunWordPattern();

    public static bool IsFileId(string? id) => id is not null && FileIdPattern().IsMatch(id);

    public static bool IsFindingId(string? id) => id is not null && FindingIdPattern().IsMatch(id);

    public static string? CanonicalFileName(string fileName)
    {
        if (fileName.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase))
        {
            return "AGENTS.md";
        }

        if (fileName.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase))
        {
            return "CLAUDE.md";
        }

        return null;
    }

    /// <summary>Rough token count. Four UTF-8 bytes per token, rounded up. Not a model tokenizer.</summary>
    public static long EstimateTokens(long utf8Bytes) => utf8Bytes <= 0 ? 0 : (utf8Bytes + 3) / 4;

    /// <summary>Days the instruction lags the latest commit, when that gap is at least <see cref="StaleDays"/>.</summary>
    public static int? StaleAgeDays(DateTimeOffset? instructionAt, DateTimeOffset? headAt)
    {
        if (instructionAt is null || headAt is null)
        {
            return null;
        }

        var days = (headAt.Value - instructionAt.Value).TotalDays;
        if (days < StaleDays)
        {
            return null;
        }

        return (int)Math.Min(days, 100_000);
    }

    public static string FileIdFor(string rootPath, string relativePath)
    {
        var key = WorkspacePath.Normalize(rootPath) + "\n" + relativePath.Replace('\\', '/');
        return "doc_" + Hash20(key);
    }

    public static string FindingIdFor(string fileId, string rule, int line, string detailKey) =>
        "ins_" + Hash20(fileId + "\n" + rule + "\n" + line.ToString(CultureInfo.InvariantCulture) + "\n" + detailKey);

    public static string DisplayName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            trimmed = trimmed.TrimEnd('/', '\\');
            var slash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
            trimmed = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        }

        trimmed = new string(trimmed.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (trimmed.Length == 0)
        {
            trimmed = "project";
        }

        return trimmed.Length <= MaxProjectNameChars ? trimmed : trimmed[..MaxProjectNameChars];
    }

    public static string SafeProjectId(string? id)
    {
        var trimmed = (id ?? "").Trim();
        if (trimmed.Length is 0 or > 80 ||
            trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Any(char.IsControl))
        {
            return "project";
        }

        return trimmed;
    }

    /// <summary>
    /// <paramref name="lookup"/> answers for one path inside the worktree, written from the worktree root with
    /// forward slashes and no "." or ".." part. The rules never ask it about anything else.
    /// </summary>
    public static InstructionHealthAnalysis Analyze(
        IReadOnlyList<InstructionHealthSource> files,
        bool hasSolution,
        Func<string, InstructionPathState> lookup)
    {
        var publishedFiles = new List<InstructionHealthFile>();
        var findings = new List<InstructionHealthFinding>();
        var truncated = files.Count > MaxFilesPerTree;
        var kept = files.Take(MaxFilesPerTree).ToList();
        var lineIndex = new List<(string Normalized, string RelativePath, int Line, string Excerpt)>();

        foreach (var source in kept)
        {
            var lines = SplitLines(source.Binary ? "" : source.Text);
            var fenced = FenceMap(lines);
            var analyzedBytes = source.Binary ? 0 : Encoding.UTF8.GetByteCount(source.Text);
            var (heaviestShare, heaviestLine, heaviestTokens, heaviestText) = Heaviest(lines, analyzedBytes);
            var lineCount = source.Binary ? 0 : lines.Count;
            var tokens = EstimateTokens(source.Utf8Bytes);
            publishedFiles.Add(new InstructionHealthFile(
                source.RelativePath,
                source.Name,
                tokens,
                lineCount,
                heaviestShare,
                source.TruncatedRead));

            if (source.Binary)
            {
                Add(findings, source, InstructionHealthRulesCodes.Unreadable, InstructionHealthSeverities.Warning, 1, null,
                    "텍스트로 읽지 못해 내용 검사는 건너뛰었습니다.", "unreadable");
                AddStale(findings, source);
                continue;
            }

            if (source.TruncatedRead || tokens >= HighTokens || lineCount >= HighLines)
            {
                Add(findings, source, InstructionHealthRulesCodes.Bloated, InstructionHealthSeverities.High, 1, null,
                    BloatEvidence(source, tokens, lineCount), "bloated");
            }
            else if (tokens >= BloatTokens || lineCount >= BloatLines)
            {
                Add(findings, source, InstructionHealthRulesCodes.Bloated, InstructionHealthSeverities.Warning, 1, null,
                    BloatEvidence(source, tokens, lineCount), "bloated");
            }

            if (lineCount > 1 && heaviestShare >= HeavySharePercent && heaviestTokens >= HeavyMinTokens && heaviestLine > 0)
            {
                Add(findings, source, InstructionHealthRulesCodes.HeavyLine, InstructionHealthSeverities.Warning, heaviestLine, heaviestShare,
                    "이 줄이 확인한 내용의 " + heaviestShare.ToString(CultureInfo.InvariantCulture) + "%입니다.", "heavy",
                    HeavyQuote(heaviestText));
            }

            AddStale(findings, source);
            truncated |= AddPaths(findings, source, lines, fenced, lookup);
            AddScripts(findings, source, lines, fenced);
            if (!hasSolution && MentionsDotnet(lines, fenced))
            {
                Add(findings, source, InstructionHealthRulesCodes.NoSolution, InstructionHealthSeverities.Warning, FirstDotnetLine(lines, fenced), null,
                    "dotnet test/build/run을 안내하지만, 워크트리 루트와 바로 아래 폴더에서 솔루션이나 프로젝트를 찾지 못했습니다.",
                    "dotnet");
            }

            CollectDuplicateLines(source.RelativePath, lines, fenced, lineIndex);
        }

        truncated |= AddDuplicates(findings, kept, lineIndex);
        return new InstructionHealthAnalysis(publishedFiles, findings, truncated);
    }

    private static void AddStale(List<InstructionHealthFinding> findings, InstructionHealthSource source)
    {
        var days = StaleAgeDays(source.InstructionAt, source.HeadAt);
        if (days is null)
        {
            return;
        }

        Add(findings, source, InstructionHealthRulesCodes.Stale, InstructionHealthSeverities.Warning, 1, null,
            "이 파일의 마지막 수정이 그 뒤의 코드보다 " + days.Value.ToString(CultureInfo.InvariantCulture) + "일 이릅니다.",
            "stale");
    }

    private static bool AddPaths(
        List<InstructionHealthFinding> findings,
        InstructionHealthSource source,
        List<string> lines,
        bool[] fenced,
        Func<string, InstructionPathState> lookup)
    {
        var folder = source.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[..^1];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        var overflow = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (fenced[i])
            {
                continue;
            }

            foreach (var (token, isLink) in TokensOnLine(lines[i]))
            {
                if (!TryReadMention(token, isLink, out var mention) || !seen.Add(mention.Key))
                {
                    continue;
                }

                count++;
                if (count > MaxMentionsPerFile)
                {
                    overflow = true;
                    break;
                }

                var line = i + 1;
                var (verdict, shown) = Judge(mention, folder, lookup);
                if (verdict == MentionVerdict.Outside)
                {
                    Add(findings, source, InstructionHealthRulesCodes.OutsidePath, InstructionHealthSeverities.High, line, null,
                        "이 줄의 경로가 워크트리 밖을 가리킵니다.", "out:" + Hash20(mention.Key));
                }
                else if (verdict == MentionVerdict.Linked && reported.Add("link:" + shown))
                {
                    Add(findings, source, InstructionHealthRulesCodes.Symlink, InstructionHealthSeverities.Warning, line, null,
                        "`" + shown + "` 경로는 심볼릭 링크라 따라가지 않았습니다.", "path:" + shown);
                }
                else if (verdict == MentionVerdict.Missing && reported.Add("missing:" + shown))
                {
                    Add(findings, source, InstructionHealthRulesCodes.MissingPath, InstructionHealthSeverities.High, line, null,
                        "`" + shown + "` 경로가 워크트리 안에 없습니다.", "path:" + shown);
                }
            }

            if (overflow)
            {
                break;
            }
        }

        return overflow;
    }

    private static void AddScripts(List<InstructionHealthFinding> findings, InstructionHealthSource source, List<string> lines, bool[] fenced)
    {
        if (source.Scripts.Unreadable)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++)
        {
            if (fenced[i])
            {
                continue;
            }

            var line = StripUrls(lines[i]);
            foreach (Match match in RunScriptPattern().Matches(line))
            {
                NoteScript(findings, source, seen, match.Groups[1].Value, i + 1);
            }

            foreach (Match match in NpmAliasPattern().Matches(line))
            {
                NoteScript(findings, source, seen, match.Groups[1].Value, i + 1);
            }
        }
    }

    private static void NoteScript(
        List<InstructionHealthFinding> findings,
        InstructionHealthSource source,
        HashSet<string> seen,
        string name,
        int line)
    {
        if (!seen.Add(name))
        {
            return;
        }

        if (source.Scripts.Names.Any(script => string.Equals(script, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var evidence = source.Scripts.FoundFile
            ? "`npm run " + name + "` 이 package.json에 없습니다."
            : "`npm run " + name + "` 을 안내하지만 package.json이 없습니다.";
        Add(findings, source, InstructionHealthRulesCodes.UnknownScript, InstructionHealthSeverities.High, line, null,
            evidence, "script:" + name.ToLowerInvariant());
    }

    private static bool AddDuplicates(
        List<InstructionHealthFinding> findings,
        List<InstructionHealthSource> files,
        List<(string Normalized, string RelativePath, int Line, string Excerpt)> rows)
    {
        var dropped = false;
        var added = 0;
        foreach (var group in rows.GroupBy(row => row.Normalized, StringComparer.Ordinal))
        {
            var places = group
                .GroupBy(row => row.RelativePath, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            if (places.Count < 2)
            {
                continue;
            }

            foreach (var place in places)
            {
                if (added >= MaxDuplicateFindings)
                {
                    dropped = true;
                    break;
                }

                var other = places.First(row => !string.Equals(row.RelativePath, place.RelativePath, StringComparison.Ordinal));
                var source = files.First(file => string.Equals(file.RelativePath, place.RelativePath, StringComparison.Ordinal));
                var evidence = "같은 문장이 다른 지침 파일에도 있습니다 (" + other.RelativePath + ":" +
                               other.Line.ToString(CultureInfo.InvariantCulture) + ").";
                Add(findings, source, InstructionHealthRulesCodes.Duplicate, InstructionHealthSeverities.Warning, place.Line, null,
                    evidence, "dup:" + Hash20(group.Key), ExcerptSuffix(place.Excerpt));
                added++;
            }

            if (dropped)
            {
                break;
            }
        }

        return dropped;
    }

    private static void CollectDuplicateLines(
        string relativePath,
        List<string> lines,
        bool[] fenced,
        List<(string Normalized, string RelativePath, int Line, string Excerpt)> sink)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (fenced[i])
            {
                continue;
            }

            var normalized = NormalizeInstruction(lines[i]);
            if (normalized is null)
            {
                continue;
            }

            sink.Add((normalized, relativePath, i + 1, Excerpt(lines[i])));
        }
    }

    private static string? NormalizeInstruction(string line)
    {
        var text = line.Trim();
        if (text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal) || text.StartsWith("+ ", StringComparison.Ordinal))
        {
            text = text[2..].Trim();
        }
        else if (text.StartsWith('>'))
        {
            text = text.TrimStart('>').Trim();
        }

        text = WhitespacePattern().Replace(text, " ").Trim();
        if (text.Length < DuplicateMinChars)
        {
            return null;
        }

        // A table separator row ("| --- | --- |") or a horizontal rule is long and says nothing. Every file with a
        // table has the same one, so it is not a sentence that was written twice.
        if (!text.Any(char.IsLetter))
        {
            return null;
        }

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("```", StringComparison.Ordinal))
        {
            return null;
        }

        return text;
    }

    private static void Add(
        List<InstructionHealthFinding> findings,
        InstructionHealthSource source,
        string rule,
        string severity,
        int line,
        int? sharePercent,
        string evidence,
        string detailKey,
        string quote = "")
    {
        // Three tries, so a finding is never lost over its wording: the sentence with the quoted line, the
        // sentence alone, then a fixed sentence with nothing from the file in it.
        var safe = (quote.Length > 0 ? SafeEvidence(evidence + quote) : null)
                   ?? SafeEvidence(evidence)
                   ?? FallbackEvidence(rule, sharePercent);
        if (safe is null || line < 1)
        {
            return;
        }

        findings.Add(new InstructionHealthFinding(
            rule,
            severity,
            source.RelativePath,
            line,
            sharePercent,
            safe,
            detailKey,
            InstructionHealthRulesCodes.CanFix(rule)));
    }

    private static string? FallbackEvidence(string rule, int? sharePercent)
    {
        if (rule == InstructionHealthRulesCodes.HeavyLine && sharePercent is int share)
        {
            return SafeEvidence("이 줄이 확인한 내용의 " + share.ToString(CultureInfo.InvariantCulture) + "%입니다.");
        }

        return rule switch
        {
            InstructionHealthRulesCodes.Duplicate => "같은 문장이 다른 지침 파일에도 있습니다.",
            InstructionHealthRulesCodes.MissingPath => "이 줄의 경로가 워크트리 안에 없습니다.",
            InstructionHealthRulesCodes.Symlink => "이 줄의 경로는 심볼릭 링크라 따라가지 않았습니다.",
            InstructionHealthRulesCodes.UnknownScript => "이 줄에서 안내하는 npm 스크립트가 package.json에 없습니다.",
            _ => null
        };
    }

    /// <summary>
    /// Evidence the plugin may show. Text with an absolute path in it is refused, whatever the drive or the root:
    /// "C:\Users\name", "D:/Work/Acme", "/opt/acme", "//server/share", "~/notes", a URL. So is a path that climbs
    /// with "../". Dots in a sentence ("wait... then") are not a path.
    /// A path written from the worktree root ("src/Users/UserService.cs") is fine to show.
    /// Text that looks like a credential is refused too, and this is the one place every rule's evidence goes
    /// through: a quoted line, a path, a script name.
    /// </summary>
    public static string? SafeEvidence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var clean = new string(text.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (clean.Length > MaxEvidenceChars)
        {
            clean = clean[..(MaxEvidenceChars - 1)].TrimEnd() + "…";
        }

        if (clean.Contains("://", StringComparison.Ordinal) ||
            clean.Contains('\\') ||
            clean.Contains("~/", StringComparison.Ordinal) ||
            clean.Contains("../", StringComparison.Ordinal) ||
            clean.Contains("/..", StringComparison.Ordinal) ||
            DrivePathPattern().IsMatch(clean) ||
            RootedPathPattern().IsMatch(clean) ||
            LooksSecret(clean))
        {
            return null;
        }

        return clean.Length == 0 ? null : clean;
    }

    public static bool LooksSecret(string text) =>
        SecretAssignmentPattern().IsMatch(text) ||
        SecretPrefixPattern().IsMatch(text) ||
        AwsKeyIdPattern().IsMatch(text) ||
        HasLongHex(text) ||
        HasKeyLikeRun(text);

    private static bool HasLongHex(string text)
    {
        foreach (var run in LongHexPattern().EnumerateMatches(text))
        {
            var value = text.AsSpan(run.Index, run.Length);
            if (value.IndexOfAnyInRange('0', '9') >= 0 && value.IndexOfAnyExceptInRange('0', '9') >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True for a run of 32 or more base64 characters that mixes capitals, small letters and digits and is not
    /// made of words. File and folder names are words ("MainShellViewModel", "node_modules"),
    /// so a long path has few pieces of one or two letters. A key has many: "wJalrXUtn" reads w, Jalr, X, Utn.
    /// A piece between digits or separators ("x64", "e2e", "2D") is not counted.
    /// </summary>
    private static bool HasKeyLikeRun(string text)
    {
        foreach (Match run in LongRunPattern().Matches(text))
        {
            var value = run.ValueSpan;
            if (value.IndexOfAnyInRange('A', 'Z') < 0 || value.IndexOfAnyInRange('a', 'z') < 0 || value.IndexOfAnyInRange('0', '9') < 0)
            {
                continue;
            }

            var shortWords = 0;
            foreach (var word in RunWordPattern().EnumerateMatches(value))
            {
                if (word.Length > 2 || char.IsAsciiDigit(value[word.Index]))
                {
                    continue;
                }

                var end = word.Index + word.Length;
                var joined = (word.Index > 0 && char.IsAsciiLetter(value[word.Index - 1])) ||
                             (end < value.Length && char.IsAsciiLetter(value[end]));
                if (joined && ++shortWords >= KeyRunShortWords)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string BloatEvidence(InstructionHealthSource source, long tokens, int lineCount)
    {
        if (source.TruncatedRead)
        {
            return "지침 파일이 커서 앞부분만 확인했습니다. 추정 토큰 " + tokens.ToString(CultureInfo.InvariantCulture) + ".";
        }

        return "지침 파일이 큽니다. 추정 토큰 " + tokens.ToString(CultureInfo.InvariantCulture) +
               ", " + lineCount.ToString(CultureInfo.InvariantCulture) + "줄.";
    }

    /// <summary>The start of the heavy line in quotes, or nothing when any part of the line looks like a credential.</summary>
    private static string HeavyQuote(string lineText) => LooksSecret(lineText) ? "" : ExcerptSuffix(Excerpt(lineText));

    private static string ExcerptSuffix(string excerpt)
    {
        if (excerpt.Length == 0 || LooksSecret(excerpt))
        {
            return "";
        }

        return " \"" + excerpt + "\"";
    }

    private static string Excerpt(string line)
    {
        var text = WhitespacePattern().Replace(line.Trim(), " ");
        if (text.Length > MaxExcerptChars)
        {
            text = text[..(MaxExcerptChars - 1)].TrimEnd() + "…";
        }

        return text;
    }

    private static (int Share, int Line, long Tokens, string Text) Heaviest(List<string> lines, int analyzedBytes)
    {
        if (analyzedBytes <= 0 || lines.Count == 0)
        {
            return (0, 0, 0, "");
        }

        var bestBytes = 0;
        var bestLine = 0;
        var bestText = "";
        for (var i = 0; i < lines.Count; i++)
        {
            var bytes = Encoding.UTF8.GetByteCount(lines[i]);
            if (bytes > bestBytes)
            {
                bestBytes = bytes;
                bestLine = i + 1;
                bestText = lines[i];
            }
        }

        var share = (int)Math.Round(100.0 * bestBytes / analyzedBytes);
        if (share > 100)
        {
            share = 100;
        }

        return (share, bestLine, EstimateTokens(bestBytes), bestText);
    }

    private static bool MentionsDotnet(List<string> lines, bool[] fenced)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!fenced[i] && DotnetPattern().IsMatch(StripUrls(lines[i])))
            {
                return true;
            }
        }

        return false;
    }

    private static int FirstDotnetLine(List<string> lines, bool[] fenced)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!fenced[i] && DotnetPattern().IsMatch(StripUrls(lines[i])))
            {
                return i + 1;
            }
        }

        return 1;
    }

    /// <summary>
    /// Which lines belong to a fenced code block, the fence lines included. One pass over the file.
    /// A block opens with three or more backticks or tildes. It closes only on a line of the same character,
    /// at least as long, with nothing after it, so a longer fence can hold a shorter one and a line such as
    /// "```bash" inside an open block is content. A block that never closes runs to the end of the file.
    /// </summary>
    private static bool[] FenceMap(List<string> lines)
    {
        var fenced = new bool[lines.Count];
        var open = '\0';
        var openLength = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].AsSpan().TrimStart();
            var run = FenceRun(text);
            if (open == '\0')
            {
                // The info string of a backtick fence cannot hold a backtick: "```code``` text" is inline code.
                if (run > 0 && (text[0] == '~' || text[run..].IndexOf('`') < 0))
                {
                    open = text[0];
                    openLength = run;
                    fenced[i] = true;
                }

                continue;
            }

            fenced[i] = true;
            if (run >= openLength && text[0] == open && text[run..].IsWhiteSpace())
            {
                open = '\0';
            }
        }

        return fenced;
    }

    /// <summary>Length of the run of backticks or tildes a line starts with, or 0 when it is shorter than three.</summary>
    private static int FenceRun(ReadOnlySpan<char> text)
    {
        if (text.Length < 3 || text[0] is not ('`' or '~'))
        {
            return 0;
        }

        var length = 1;
        while (length < text.Length && text[length] == text[0])
        {
            length++;
        }

        return length >= 3 ? length : 0;
    }

    private static IEnumerable<(string Token, bool IsLink)> TokensOnLine(string line)
    {
        var codeSpans = new List<(int Open, int Close)>();
        var start = 0;
        while (start < line.Length)
        {
            var open = line.IndexOf('`', start);
            if (open < 0 || open + 1 >= line.Length)
            {
                break;
            }

            var close = line.IndexOf('`', open + 1);
            if (close < 0)
            {
                break;
            }

            codeSpans.Add((open, close));
            var token = line[(open + 1)..close];
            if (token.Length is > 0 and <= 200)
            {
                yield return (token, false);
            }

            start = close + 1;
        }

        foreach (Match match in LinkPattern().Matches(line))
        {
            // "`handlers[name](event/data)`" is code that happens to look like a link.
            if (!codeSpans.Any(span => match.Index > span.Open && match.Index < span.Close))
            {
                yield return (match.Groups[1].Value, true);
            }
        }
    }

    private enum MentionVerdict
    {
        Nothing,
        Missing,
        Linked,
        Outside
    }

    /// <summary>
    /// A token that has the shape of a file or folder path.
    /// <see cref="Absolute"/>: a drive, a network share or the home folder, which is never inside the worktree.
    /// <see cref="Rooted"/>: it starts with one slash, so it is read from the worktree root.
    /// <see cref="Explicit"/>: a Markdown link target or a path written with "./" or "../", which can only be a path.
    /// </summary>
    private readonly record struct PathMention(
        bool Absolute,
        bool Rooted,
        bool Explicit,
        bool IsLink,
        string[] Segments,
        string Key);

    /// <summary>
    /// Shape only, no file system. Most backticked text is not a path: a URL, host:port, a media type, a git ref,
    /// a slash command, an SSH remote, a package name, an option. Those are refused here, whatever the worktree holds.
    /// </summary>
    private static bool TryReadMention(string raw, bool isLink, out PathMention mention)
    {
        mention = default;
        var text = raw.Trim().Trim('"', '\'', '<', '>');
        while (text.Length > 0 && (text[^1] is ',' or ';' ||
                                   (text[^1] == ')' && !text.Contains('(')) ||
                                   (text[^1] == ']' && !text.Contains('['))))
        {
            text = text[..^1];
        }

        if (isLink)
        {
            // "guide.md#setup" and "guide.md?plain=1" name the file guide.md. "#setup" alone names no file.
            var cut = text.IndexOfAny(['#', '?']);
            if (cut >= 0)
            {
                text = text[..cut];
            }
        }

        text = StripLineSuffix(text);
        if (text.Length is < 3 or > MaxRelativeChars || text.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return false;
        }

        if (text.IndexOfAny(NotInPaths) >= 0 ||
            text.Contains("://", StringComparison.Ordinal) ||
            text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var slashText = text.Replace('\\', '/');
        var key = (isLink ? "link:" : "code:") + slashText;
        var parts = slashText.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var isDrive = slashText.Length >= 3 && char.IsAsciiLetter(slashText[0]) && slashText[1] == ':' && slashText[2] == '/';
        // A share is \\server\name. A regular expression such as \\d+\\s starts the same way and is not one.
        var isShare = text.StartsWith(@"\\", StringComparison.Ordinal) &&
                      !text[2..].Contains(@"\\", StringComparison.Ordinal) &&
                      parts.Length >= 2 && parts[0].All(IsNameChar) && parts[1].All(IsNameChar);
        if (isDrive || isShare || slashText.StartsWith("~/", StringComparison.Ordinal))
        {
            mention = new PathMention(true, false, true, isLink, [], key);
            return true;
        }

        // What is left with a colon is host:port, an scp-style remote (git@host:owner/repo.git) or a URI scheme.
        // Two leading slashes are a protocol-relative URL or a comment marker.
        if (slashText.Contains(':') || slashText.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var rooted = slashText[0] == '/';
        var isExplicit = isLink;
        var segments = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part is "." or "..")
            {
                isExplicit = true;
                if (part == "..")
                {
                    segments.Add(part);
                }

                continue;
            }

            // "src/.../Foo.cs" stands for something the writer left out.
            if (part.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }

            segments.Add(part);
        }

        var names = segments.Where(segment => segment != "..").ToList();
        if (names.Count == 0 || names[0].Contains('@'))
        {
            // "../" alone names no file. "@scope/package" and "user@host" are not folders of this repository.
            return false;
        }

        // A file name used as a folder ("AGENTS.md/CLAUDE.md") is two names with a slash between them.
        // "skills/new-skill/SKILL.md" tells the reader what to create, so it is not expected to exist.
        if (names.Take(names.Count - 1).Any(HasKnownExtension) ||
            names.Any(name => PlaceholderNamePattern().IsMatch(name) || PlaceholderTypePattern().IsMatch(name)))
        {
            return false;
        }

        var leafIsFile = HasKnownExtension(names[^1]);
        if (rooted)
        {
            // "/compact" is a slash command. "/../x" is not something a person writes for a repository path.
            if (segments.Count != names.Count || (names.Count == 1 && !leafIsFile))
            {
                return false;
            }
        }
        else if (!isExplicit)
        {
            if (names.Count == 1 && !leafIsFile)
            {
                return false;
            }

            if (RefRoots.Contains(names[0]) ||
                (names.Count == 2 && !leafIsFile && (MediaTypes.Contains(names[0]) || BranchPrefixes.Contains(names[0]))))
            {
                return false;
            }
        }

        mention = new PathMention(false, rooted, isExplicit, isLink, segments.ToArray(), key);
        return true;
    }

    /// <summary>
    /// Decides with the worktree in hand. A path is looked for beside the instruction file and from the worktree root.
    /// "Outside" needs every reading to leave the worktree. "Missing" needs a sign that the text was meant as a
    /// path of this repository: a link, "./" or "../", or a first folder that exists. A doubtful one is not reported.
    /// </summary>
    private static (MentionVerdict Verdict, string Shown) Judge(
        PathMention mention,
        string[] folder,
        Func<string, InstructionPathState> lookup)
    {
        if (mention.Absolute)
        {
            return (MentionVerdict.Outside, "");
        }

        var names = mention.Segments.Where(segment => segment != "..").ToArray();
        var generated = names.Any(GeneratedFolders.Contains);
        if (mention.Rooted)
        {
            var path = string.Join('/', names);
            var state = lookup(path);
            if (state != InstructionPathState.Missing)
            {
                return (state == InstructionPathState.Linked ? MentionVerdict.Linked : MentionVerdict.Nothing, path);
            }

            if (names.Length > 1 && lookup(names[0]) != InstructionPathState.Missing)
            {
                return (generated ? MentionVerdict.Nothing : MentionVerdict.Missing, path);
            }

            // "/etc/passwd" is a file of the machine. "/api/users" is a route and is left alone.
            return (SystemRoots.Contains(names[0]) ? MentionVerdict.Outside : MentionVerdict.Nothing, "");
        }

        // Beside the instruction file first, then from the worktree root. A reading that climbs out is dropped.
        string[][] starts = folder.Length == 0 ? [folder] : [folder, []];
        var readings = new List<(string[] Base, string[] Path)>(2);
        var inside = false;
        foreach (var start in starts)
        {
            if (!TryCombine(start, mention.Segments, out var anchor, out var combined))
            {
                continue;
            }

            inside = true;
            if (combined.Length == 0)
            {
                // "docs/.." is the worktree root itself.
                return (MentionVerdict.Nothing, "");
            }

            if (combined.Sum(segment => segment.Length + 1) - 1 <= MaxRelativeChars)
            {
                readings.Add((anchor, combined));
            }
        }

        if (!inside)
        {
            return (mention.IsLink && HostingPages.Contains(names[0]) ? MentionVerdict.Nothing : MentionVerdict.Outside, "");
        }

        if (readings.Count == 0)
        {
            return (MentionVerdict.Nothing, "");
        }

        foreach (var reading in readings)
        {
            if (lookup(string.Join('/', reading.Path)) == InstructionPathState.Found)
            {
                return (MentionVerdict.Nothing, "");
            }
        }

        foreach (var reading in readings)
        {
            var path = string.Join('/', reading.Path);
            if (lookup(path) == InstructionPathState.Linked)
            {
                return (MentionVerdict.Linked, path);
            }
        }

        if (generated)
        {
            return (MentionVerdict.Nothing, "");
        }

        // The start of the path is real and the rest is gone: a file that was moved, renamed or deleted.
        if (names.Length > 1)
        {
            foreach (var reading in readings)
            {
                if (lookup(Under(reading.Base, names[0])) != InstructionPathState.Missing &&
                    !ReadsAsAlternatives(reading.Base, names, lookup))
                {
                    return (MentionVerdict.Missing, string.Join('/', reading.Path));
                }
            }
        }

        return mention.Explicit
            ? (MentionVerdict.Missing, string.Join('/', readings[0].Path))
            : (MentionVerdict.Nothing, "");
    }

    /// <summary>
    /// "client/server" where both are folders side by side reads as two names, not as a path, unless the last
    /// part is a file name.
    /// </summary>
    private static bool ReadsAsAlternatives(string[] anchor, string[] names, Func<string, InstructionPathState> lookup) =>
        !HasKnownExtension(names[^1]) &&
        names.Skip(1).All(name => lookup(Under(anchor, name)) != InstructionPathState.Missing);

    /// <summary>
    /// Applies <paramref name="segments"/> to <paramref name="start"/>. False when ".." climbs above the worktree root.
    /// <paramref name="anchor"/> is the folder the first real name hangs from.
    /// </summary>
    private static bool TryCombine(string[] start, string[] segments, out string[] anchor, out string[] combined)
    {
        var stack = new List<string>(start);
        anchor = start;
        combined = [];
        var named = false;
        foreach (var segment in segments)
        {
            if (segment != "..")
            {
                if (!named)
                {
                    anchor = stack.ToArray();
                    named = true;
                }

                stack.Add(segment);
                continue;
            }

            if (stack.Count == 0)
            {
                return false;
            }

            stack.RemoveAt(stack.Count - 1);
        }

        combined = stack.ToArray();
        return true;
    }

    private static string Under(string[] folder, string name) =>
        folder.Length == 0 ? name : string.Join('/', folder) + "/" + name;

    private static bool HasKnownExtension(string name) => Extensions.Contains(Path.GetExtension(name));

    private static bool IsNameChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_';

    private static string StripLineSuffix(string text)
    {
        var colon = text.LastIndexOf(':');
        if (colon <= 0)
        {
            return text;
        }

        var suffix = text[(colon + 1)..];
        if (suffix.Length == 0 || !suffix.All(char.IsDigit))
        {
            return text;
        }

        var head = text[..colon];
        var previous = head.LastIndexOf(':');
        if (previous > 0 && head[(previous + 1)..].All(char.IsDigit))
        {
            head = head[..previous];
        }

        return head;
    }

    private static string StripUrls(string line) => UrlPattern().Replace(line, " ");

    private static List<string> SplitLines(string text)
    {
        // A UTF-8 file may start with a byte order mark. It is not part of line 1.
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }

        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var parts = normalized.Split('\n');
        if (parts.Length > 1 && parts[^1].Length == 0)
        {
            return parts.Take(parts.Length - 1).ToList();
        }

        return parts.ToList();
    }

    private static string Hash20(string text)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return hash[..IdHexLength];
    }
}
