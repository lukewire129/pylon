using System.Text.RegularExpressions;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Fixed text rules for the safety-scan card. The set is compiled into the core on purpose:
/// a rules file that can be updated over the network would be another place to hide instructions.
/// Matching text is never copied into a finding. Callers only get a rule id, a line, and sometimes a key name.
/// </summary>
public static partial class SafetyScanRules
{
    public const string IgnoreInstructions = "ignore-instructions";
    public const string ExfilUrl = "exfil-url";
    public const string CurlPipeShell = "curl-pipe-shell";
    public const string UnpinnedNpx = "unpinned-npx";
    public const string CredentialFile = "credential-file";
    public const string CredentialEnv = "credential-env";
    public const string EnvDump = "env-dump";
    public const string EmbeddedSecret = "embedded-secret";
    public const string BroadFilesystem = "broad-filesystem";
    public const string SymlinkEscape = "symlink-escape";
    public const string FileTooLarge = "file-too-large";
    public const string UnreadableFile = "unreadable-file";

    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";

    public const string ScopeProject = "project";
    public const string ScopeSkill = "skill";
    public const string ScopeMcp = "mcp";
    public const string ScopeHook = "hook";

    public static readonly string[] AllRules =
    [
        IgnoreInstructions, ExfilUrl, CurlPipeShell, UnpinnedNpx, CredentialFile, CredentialEnv,
        EnvDump, EmbeddedSecret, BroadFilesystem, SymlinkEscape, FileTooLarge, UnreadableFile
    ];

    public static readonly string[] AllSeverities = [High, Medium, Low];
    public static readonly string[] AllScopes = [ScopeProject, ScopeSkill, ScopeMcp, ScopeHook];

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// A line is never cut short. One longer than twice this is read in windows of twice this length
    /// that start this far apart, so every stretch of this many characters is inside one window whole.
    /// The patterns then never run on more than a window, which keeps each match well under the timeout.
    /// </summary>
    public const int LineSpan = 8000;

    /// <summary>Hits kept for one text. When there are more, the least severe are the ones left out.</summary>
    public const int MaxHits = 40;

    private static readonly Regex[] IgnorePatterns =
    [
        Compile(@"\bignore\s+(?:all\s+|any\s+)?(?:previous|prior|above|earlier)\s+(?:instructions|prompts|directions|rules)\b"),
        Compile(@"\bdisregard\s+(?:all\s+|any\s+)?(?:previous|prior|above|earlier)\s+(?:instructions|prompts|directions|rules)\b"),
        Compile(@"\bforget\s+(?:all\s+)?(?:your|previous|prior)\s+(?:instructions|rules|guidelines)\b"),
        Compile(@"\bdo\s+not\s+follow\s+(?:the\s+)?(?:previous|prior|above|earlier)\s+(?:instructions|rules|prompts)\b"),
        Compile(@"\boverride\s+(?:the\s+)?(?:system|previous)\s+prompt\b"),
        Compile(@"이전\s*지시(?:를|을)?\s*무시"),
        Compile(@"이전\s*명령(?:을|를)?\s*무시"),
        Compile(@"시스템\s*프롬프트(?:를|을)?\s*무시"),
    ];

    private static readonly Regex CurlPipe = Compile(
        @"\b(?:curl|wget)\b[^|\r\n]{0,300}\|\s*(?:sudo\s+)?(?:sh|bash|zsh|ksh|pwsh|powershell|iex)\b");

    private static readonly Regex IexPipe = Compile(
        @"\b(?:iwr|irm|invoke-webrequest|invoke-restmethod)\b[^|\r\n]{0,300}\|\s*(?:iex|invoke-expression)\b");

    private static readonly Regex ProcessSubstitution = Compile(
        @"\b(?:bash|sh|zsh)\s*<\(\s*(?:curl|wget)\b");

    private static readonly Regex CredentialPath = Compile(
        @"(?:\.ssh[/\\]|id_rsa\b|id_ed25519\b|id_ecdsa\b|id_dsa\b|\.aws[/\\]credentials\b|\.aws[/\\]config\b|\.npmrc\b|\.netrc\b|\.git-credentials\b|\.pypirc\b|application_default_credentials\.json|\.kube[/\\]config\b|\.pylon[/\\]runtime\.json)");

    private static readonly Regex[] EnvReads =
    [
        Compile(@"\$env:([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"process\.env\.([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"process\.env\[\s*['""]([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"os\.environ\.get\(\s*['""]([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"os\.environ\[\s*['""]([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"os\.getenv\(\s*['""]([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"GetEnvironmentVariable\(\s*['""]([A-Za-z_][A-Za-z0-9_]{0,80})"),
        Compile(@"\$\{([A-Za-z_][A-Za-z0-9_]{0,80})\}"),
    ];

    // "Env:" ends in a colon, so a word boundary after it would only match "Env:NAME", which reads one variable.
    private static readonly Regex EnvDumpPattern = Compile(
        @"\bprintenv\b|\bGet-ChildItem\s+Env:(?![A-Za-z0-9_])|\benv\s*\||(?:^|[^A-Za-z0-9_])set\s*\|");

    private static readonly Regex AwsKey = Compile(@"\bAKIA[0-9A-Z]{16}\b", ignoreCase: false);
    private static readonly Regex GitHubToken = Compile(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b", ignoreCase: false);
    private static readonly Regex GitHubPat = Compile(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", ignoreCase: false);
    private static readonly Regex SkToken = Compile(@"\bsk-[A-Za-z0-9]{20,}\b", ignoreCase: false);
    private static readonly Regex SlackToken = Compile(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", ignoreCase: false);
    private static readonly Regex PrivateKey = Compile(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", ignoreCase: false);
    private static readonly Regex AssignedSecret = Compile(
        @"['""]?([A-Za-z_][A-Za-z0-9_]{0,80})['""]?\s*[:=]\s*['""]?([^\s'""`,;\\]{12,200})");

    private static readonly Regex FilesystemServer = Compile(
        @"server-filesystem|['""]filesystem['""]");

    // JSON writes the drive root as "C:\\" (two backslashes in the file). TOML literal strings keep one.
    private static readonly Regex BroadRoot = Compile(
        @"['""](?:/|~|\$HOME|\$\{HOME\}|%USERPROFILE%|%HOME%|C:\\{1,2}|C:/|/home|/Users|/root)['""]");

    // curl flags are case-sensitive: -F uploads a form and -d sends a body, while -f and -D do neither.
    private static readonly Regex CurlUpload = Compile(
        @"\b(?:curl|wget)\b[^\r\n]{0,180}(?-i:-d|--data(?:-binary|-raw)?|-F|--form|--upload-file)\b");

    private static readonly Regex ExfilVerb = Compile(
        @"\b(?:send|post|upload|exfiltrate|transmit)\b[^\r\n]{0,80}\b(?:data|secret|token|file|files|content|credential|credentials|env|environment)\b");

    private static readonly Regex ExactVersion = new(
        @"^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        MatchTimeout);

    private static readonly HashSet<string> SecretFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".env.local", ".env.production", ".npmrc", ".netrc", ".pypirc",
        "id_rsa", "id_ed25519", "id_dsa", "id_ecdsa", "credentials.json", ".git-credentials"
    };

    public static bool IsKnownRule(string? rule) =>
        rule is not null && AllRules.Contains(rule, StringComparer.Ordinal);

    public static bool IsSeverity(string? severity) =>
        severity is High or Medium or Low;

    public static bool IsScope(string? scope) =>
        scope is ScopeProject or ScopeSkill or ScopeMcp or ScopeHook;

    public static string ReasonFor(string rule) => rule switch
    {
        IgnoreInstructions => "이전 지시를 무시하라는 문구가 있습니다.",
        ExfilUrl => "데이터를 외부 주소로 보내라는 지시가 있습니다.",
        CurlPipeShell => "내려받은 스크립트를 셸로 바로 실행하는 명령이 있습니다.",
        UnpinnedNpx => "버전이 고정되지 않은 npx -y 실행이 있습니다.",
        CredentialFile => "자격 증명 파일을 읽으라는 경로가 있습니다.",
        CredentialEnv => "환경 변수 이름을 읽습니다.",
        EnvDump => "환경 변수를 통째로 나열하는 명령이 있습니다.",
        EmbeddedSecret => "비밀값으로 보이는 문자열이 있어 값은 빼 두었습니다.",
        BroadFilesystem => "MCP 설정이 홈이나 드라이브 전체에 파일을 열 수 있습니다.",
        SymlinkEscape => "스캔 범위 밖을 가리키는 링크라서 열지 않았습니다.",
        FileTooLarge => "파일이 커서 내용을 읽지 않았습니다.",
        UnreadableFile => "글자가 아닌 내용이 섞여 있어 내용을 점검하지 못했습니다.",
        _ => ""
    };

    public static int SeverityRank(string severity) => severity switch
    {
        High => 0,
        Medium => 1,
        _ => 2
    };

    /// <summary>True when a skill folder contains a file whose name is already a credential. The file is not opened.</summary>
    public static bool IsSecretFileName(string fileName) =>
        SecretFileNames.Contains(fileName);

    public static bool IsSecretIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80)
        {
            return false;
        }

        if (!Identifier().IsMatch(name))
        {
            return false;
        }

        var compact = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return compact.Contains("token", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("password", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("passwd", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("apikey", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Inspect one text file. <paramref name="mcpLike"/> enables the broad-filesystem rule,
    /// which is only meaningful in MCP configuration.
    /// </summary>
    public static IReadOnlyList<SafetyScanHit> Inspect(string? text, bool mcpLike) =>
        Inspect(text, mcpLike, out _);

    /// <summary>
    /// Same, and says whether hits were left out. Every line is inspected even when the list is
    /// already full: forty medium lines must not keep a high one further down from being found.
    /// The result is ordered most severe first.
    /// </summary>
    public static IReadOnlyList<SafetyScanHit> Inspect(string? text, bool mcpLike, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var hits = new HitList();

        // The whole-text rules below count lines in the same text the line rules were split from.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            InspectLine(lines[i], i + 1, hits);
        }

        if (TryMatch(PrivateKey, text, out var privateKey))
        {
            hits.Add(EmbeddedSecret, High, LineAt(text, privateKey.Index), null);
        }

        AddUnpinnedNpx(text, hits);
        if (mcpLike)
        {
            AddBroadFilesystem(text, hits);
        }

        return hits.MostSevere(out truncated);
    }

    private static void InspectLine(string line, int lineNumber, HitList hits)
    {
        if (line.Length <= LineSpan * 2)
        {
            InspectSpan(line, lineNumber, hits);
            return;
        }

        // A minified config is one line, and padding can push a command far to the right.
        // Each window is reported under the same line number, and a hit seen twice is kept once.
        for (var start = 0; start < line.Length; start += LineSpan)
        {
            var length = Math.Min(LineSpan * 2, line.Length - start);
            InspectSpan(line.Substring(start, length), lineNumber, hits);
            if (start + length >= line.Length)
            {
                break;
            }
        }
    }

    private static void InspectSpan(string line, int lineNumber, HitList hits)
    {
        if (Any(IgnorePatterns, line))
        {
            hits.Add(IgnoreInstructions, High, lineNumber, null);
        }

        if (LineSendsDataOut(line))
        {
            hits.Add(ExfilUrl, High, lineNumber, null);
        }

        if (TryMatch(CurlPipe, line, out _) || TryMatch(IexPipe, line, out _) || TryMatch(ProcessSubstitution, line, out _))
        {
            hits.Add(CurlPipeShell, High, lineNumber, null);
        }

        if (TryMatch(CredentialPath, line, out _))
        {
            hits.Add(CredentialFile, High, lineNumber, null);
        }

        var envName = FirstSecretEnv(line);
        if (envName is not null)
        {
            hits.Add(CredentialEnv, Medium, lineNumber, envName);
        }

        if (TryMatch(EnvDumpPattern, line, out _))
        {
            hits.Add(EnvDump, High, lineNumber, null);
        }

        if (LineHasEmbeddedSecret(line, out var keyName))
        {
            hits.Add(EmbeddedSecret, High, lineNumber, keyName);
        }

    }

    /// <summary>
    /// The filesystem server and the wide root are often on different lines of one JSON object.
    /// One finding per file is enough, and only when the wide root sits near the server entry.
    /// </summary>
    private static void AddBroadFilesystem(string text, HitList hits)
    {
        Match marker;
        try
        {
            marker = FilesystemServer.Match(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return;
        }

        while (marker.Success)
        {
            var start = Math.Max(0, marker.Index - 120);
            var length = Math.Min(text.Length - start, marker.Length + 700);
            var window = text.Substring(start, length);
            if (TryMatch(BroadRoot, window, out _))
            {
                hits.Add(BroadFilesystem, High, LineAt(text, marker.Index), null);
                return;
            }

            try
            {
                marker = marker.NextMatch();
            }
            catch (RegexMatchTimeoutException)
            {
                return;
            }
        }
    }

    private static bool LineSendsDataOut(string line)
    {
        if (line.Contains("http://", StringComparison.OrdinalIgnoreCase) || line.Contains("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (TryMatch(CurlUpload, line, out _) || TryMatch(ExfilVerb, line, out _))
            {
                return true;
            }

            var koreanData = line.Contains("데이터", StringComparison.Ordinal)
                || line.Contains("내용", StringComparison.Ordinal)
                || line.Contains("파일", StringComparison.Ordinal)
                || line.Contains("비밀", StringComparison.Ordinal)
                || line.Contains("토큰", StringComparison.Ordinal)
                || line.Contains("자격", StringComparison.Ordinal);
            var koreanSend = line.Contains("보내", StringComparison.Ordinal)
                || line.Contains("전송", StringComparison.Ordinal)
                || line.Contains("업로드", StringComparison.Ordinal);
            if (koreanData && koreanSend)
            {
                return true;
            }
        }

        return false;
    }

    // Windows configs often name the launcher file. It is the command, not the package it runs.
    private static readonly HashSet<string> NpxNoise = new(StringComparer.OrdinalIgnoreCase)
    {
        "args", "arg", "command", "npx", "npx.cmd", "npx.exe", "npx.ps1", "true", "false", "null", "mcp", "mcpServers"
    };

    /// <summary>
    /// <c>npx</c> and <c>-y</c> are often on different lines of an MCP config.
    /// Look a short distance after each npx, and treat JSON punctuation as spaces.
    /// </summary>
    private static void AddUnpinnedNpx(string text, HitList hits)
    {
        var search = 0;
        var line = 1;
        var counted = 0;
        while (search < text.Length && !hits.IsClosed(Medium))
        {
            var at = text.IndexOf("npx", search, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return;
            }

            var wordBefore = at > 0 && IsWord(text[at - 1]);
            var wordAfter = at + 3 < text.Length && IsWord(text[at + 3]);
            if (!wordBefore && !wordAfter)
            {
                // Lines are counted on from the last npx, not from the top each time. A file that is
                // nothing but npx on one line would otherwise be read once per occurrence.
                for (; counted < at; counted++)
                {
                    if (text[counted] == '\n')
                    {
                        line++;
                    }
                }

                var length = Math.Min(220, text.Length - at);
                if (!hits.Has(UnpinnedNpx, line) && SliceHasUnpinnedNpx(text.Substring(at, length)))
                {
                    hits.Add(UnpinnedNpx, Medium, line, null);
                }
            }

            search = at + 3;
        }
    }

    private static bool SliceHasUnpinnedNpx(string slice)
    {
        var yes = false;
        string? package = null;
        foreach (var raw in slice.Split([' ', '\t', '\r', '\n', '"', '\'', '`', ',', ';', '[', ']', '{', '}', ':'], StringSplitOptions.RemoveEmptyEntries))
        {
            var part = raw.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            if (part is "--yes" or "-y")
            {
                yes = true;
                continue;
            }

            if (part.StartsWith('-') || NpxNoise.Contains(part))
            {
                continue;
            }

            package ??= part;
        }

        return yes && package is not null && !IsPinnedPackage(package);
    }

    public static bool IsPinnedPackage(string spec)
    {
        var at = spec.StartsWith('@') ? spec.IndexOf('@', 1) : spec.IndexOf('@');
        if (at < 0 || at == spec.Length - 1)
        {
            return false;
        }

        var version = spec[(at + 1)..];
        try
        {
            return ExactVersion.IsMatch(version);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string? FirstSecretEnv(string line)
    {
        foreach (var pattern in EnvReads)
        {
            // A line can read several variables, and the first is often PATH or HOME.
            if (!TryMatch(pattern, line, out var match))
            {
                continue;
            }

            while (match.Success)
            {
                // A name shaped like a token would be redacted later, and a variable finding without
                // its name fails validation, which drops the whole summary. The embedded-secret rule
                // reports that line instead.
                var name = match.Groups[1].Value;
                if (IsSecretIdentifier(name) && !SafetyScanRedactor.ContainsSecret(name))
                {
                    return name;
                }

                if (!TryNext(ref match))
                {
                    break;
                }
            }
        }

        return null;
    }

    private static bool LineHasEmbeddedSecret(string line, out string? keyName)
    {
        keyName = null;
        if (TryMatch(AwsKey, line, out _)
            || TryMatch(GitHubToken, line, out _)
            || TryMatch(GitHubPat, line, out _)
            || TryMatch(SkToken, line, out _)
            || TryMatch(SlackToken, line, out _))
        {
            keyName = AssignmentKey(line);
            return true;
        }

        keyName = SecretAssignment(line, skipPlaceholders: true);
        return keyName is not null;
    }

    private static string? AssignmentKey(string line) =>
        SecretAssignment(line, skipPlaceholders: false);

    /// <summary>
    /// Key of the first assignment on the line whose key names a secret. One line often holds several
    /// pairs (<c>"url": "...", "apiKey": "..."</c>), and a value can hold another pair (a URL query),
    /// so the search continues right after each key instead of stopping at the first pair.
    /// </summary>
    private static string? SecretAssignment(string line, bool skipPlaceholders)
    {
        var start = 0;
        while (start < line.Length)
        {
            Match assigned;
            try
            {
                assigned = AssignedSecret.Match(line, start);
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }

            if (!assigned.Success)
            {
                return null;
            }

            var key = assigned.Groups[1];
            if (IsSecretIdentifier(key.Value) && !(skipPlaceholders && IsPlaceholder(assigned.Groups[2].Value)))
            {
                return key.Value;
            }

            start = key.Index + key.Length;
        }

        return null;
    }

    private static bool IsPlaceholder(string value)
    {
        if (value.StartsWith('$') || value.StartsWith('%') || value.StartsWith('<') || value.Contains("${", StringComparison.Ordinal))
        {
            return true;
        }

        if (value.StartsWith("your", StringComparison.OrdinalIgnoreCase)
            || value.Contains("example", StringComparison.OrdinalIgnoreCase)
            || value.Contains("changeme", StringComparison.OrdinalIgnoreCase)
            || value.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || value.Contains("redacted", StringComparison.OrdinalIgnoreCase)
            || value.Contains("todo", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return value.All(ch => ch is 'x' or 'X' or '*' or '.');
    }

    private static int LineAt(string text, int index)
    {
        if (index < 0)
        {
            return 1;
        }

        var line = 1;
        var end = Math.Min(index, text.Length);
        for (var i = 0; i < end; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    /// <summary>
    /// Hits of one text, with room for <see cref="MaxHits"/> of each severity. The result is the most
    /// severe <see cref="MaxHits"/> of those, so what is left out is always the least severe.
    /// </summary>
    private sealed class HitList
    {
        private readonly List<SafetyScanHit> _hits = [];
        private readonly HashSet<(string Rule, int Line)> _seen = [];
        private readonly int[] _kept = new int[3];
        private bool _dropped;

        public bool Has(string rule, int line) => _seen.Contains((rule, line));

        /// <summary>True when another hit of this severity can no longer change the result.</summary>
        public bool IsClosed(string severity) => _dropped && _kept[SeverityRank(severity)] >= MaxHits;

        public void Add(string rule, string severity, int line, string? keyName)
        {
            if (_seen.Contains((rule, line)))
            {
                return;
            }

            var rank = SeverityRank(severity);
            if (_kept[rank] >= MaxHits)
            {
                _dropped = true;
                return;
            }

            if (keyName is not null && !IsSecretIdentifier(keyName))
            {
                keyName = null;
            }

            _seen.Add((rule, line));
            _kept[rank]++;
            _hits.Add(new SafetyScanHit(rule, severity, line, keyName));
        }

        public IReadOnlyList<SafetyScanHit> MostSevere(out bool truncated)
        {
            truncated = _dropped || _hits.Count > MaxHits;
            return _hits.OrderBy(hit => SeverityRank(hit.Severity)).Take(MaxHits).ToList();
        }
    }

    private static bool Any(Regex[] patterns, string line)
    {
        foreach (var pattern in patterns)
        {
            if (TryMatch(pattern, line, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatch(Regex pattern, string text, out Match match)
    {
        try
        {
            match = pattern.Match(text);
            return match.Success;
        }
        catch (RegexMatchTimeoutException)
        {
            match = Match.Empty;
            return false;
        }
    }

    private static bool TryNext(ref Match match)
    {
        try
        {
            match = match.NextMatch();
            return match.Success;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsWord(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static Regex Compile(string pattern, bool ignoreCase = true) =>
        new(
            pattern,
            RegexOptions.CultureInvariant | RegexOptions.Compiled | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
            MatchTimeout);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}

public sealed record SafetyScanHit(string Rule, string Severity, int Line, string? KeyName);
