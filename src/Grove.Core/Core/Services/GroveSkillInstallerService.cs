using System.Text;

namespace Grove.Core.Core.Services;

public enum GroveSkillOutcome
{
    Installed,
    Updated,
    UpToDate,
    /// <summary>The agent is not installed on this machine.</summary>
    AgentMissing,
    /// <summary>A skill with the same name exists that Grove did not write; it is left alone.</summary>
    Conflict,
    Removed,
    NotInstalled,
    Failed
}

public sealed record GroveSkillTargetStatus(
    string Agent,
    string SkillFilePath,
    bool AgentPresent,
    bool IsInstalled,
    bool IsCurrent);

public sealed record GroveSkillResult(string Agent, string SkillFilePath, GroveSkillOutcome Outcome, string Message)
{
    public bool Succeeded => Outcome is not (GroveSkillOutcome.Conflict or GroveSkillOutcome.Failed);
}

/// <summary>The skill text Grove puts into agents' skill folders.</summary>
public static class GroveSkillContent
{
    public const string SkillName = "grove-agents";

    /// <summary>Written into every installed copy so Grove can tell its own file from a user's.</summary>
    public const string ManagedMarker = "managed-by: grove";

    public const string Markdown = """
        ---
        name: grove-agents
        description: "Look at, or send a message to, an agent running in another Grove terminal (another worktree or split) with the `grove agent` CLI. Use only when the user explicitly asks to check on, hand work to, or ask another Grove terminal or agent. Requires GROVE_SESSION=1."
        ---
        <!-- managed-by: grove — rewritten by `grove skill install`; edit a copy under another name instead -->

        # Grove: talk to another terminal

        Grove keeps every terminal alive in one background daemon. `grove agent` lets you read what another
        terminal shows and type into it, without attaching to it.

        Before anything else, confirm you are inside a Grove terminal:

        ```bash
        test "${GROVE_SESSION:-}" = 1
        ```

        If that fails, say you are not in a Grove terminal and stop. `GROVE_TERMINAL_KEY` (when set) is your own
        session key; never message yourself.

        ## Commands

        ```bash
        grove agent list [--json]                       # sessions: key, agent, running, working directory (* = you)
        grove agent read <target> [--lines N] [--raw]   # recent output as plain text (default 200 lines)
        grove agent send <target> <text...> [--no-enter] [--force]
        grove agent wait <target> [--quiet SEC] [--timeout SEC]   # returns when the terminal has been silent for SEC (default 5, max wait 300)
        ```

        `<target>` can be a session key, a working directory, a folder name (usually the worktree name), or a
        unique part of any of those. If it matches more than one terminal, the command lists them and exits with
        an error: pick one by its full key.

        `send` types the text and presses Enter in one write. `--no-enter` only types it. Use `-` as the text to
        read it from stdin, which is the way to send several lines. By default `send` refuses a terminal where no
        agent is detected (it would run the text as a shell command); `--force` overrides that, only when the
        user asked for it.

        ## How to use it well

        1. `grove agent list` first; do not guess a key.
        2. `grove agent read <target>` before you send, to see whether the other agent is idle, working, or
           waiting on a question.
        3. Never answer an approval or permission prompt on another agent's behalf. If the terminal shows one,
           tell the user.
        4. Make the message self-contained. The other agent does not see your conversation: name the files,
           the goal, and what you want back.
        5. After sending, run `grove agent wait <target>`, then `grove agent read <target>` for the reply.
           `wait` only means the terminal went quiet: the agent may be finished, or stuck on a question or an
           approval prompt, so always read before deciding. Exit codes: 0 quiet, 3 terminal exited, 4 timeout.
        6. `read` shows the terminal screen text, not a transcript. Long or older output may have scrolled
           away; ask the other agent to write what you need to a file and read that file instead.
        """;

    /// <summary>The file as written to disk: dedented raw literal, normalised newlines, trailing newline.</summary>
    public static string FileText => Markdown.Replace("\r\n", "\n").TrimEnd() + "\n";
}

/// <summary>
/// Installs the Grove skill into every installed agent's skills folder
/// (Claude Code, Codex CLI, Antigravity, OpenCode). Existing skills Grove did not write are never overwritten,
/// and the shared <c>~/.agents/skills</c> folder is skipped on purpose: several agents read it, so the skill
/// would show up twice.
/// </summary>
public sealed class GroveSkillInstallerService
{
    private sealed record Target(string Agent, string RootDirectory, string CliName);

    private readonly string _userProfileDir;
    private readonly Func<string, bool> _isOnPath;

    public GroveSkillInstallerService(string? userProfileOverride = null, Func<string, bool>? isExecutableOnPath = null)
    {
        _userProfileDir = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride.Trim();
        _isOnPath = isExecutableOnPath ?? GrovePluginInstallerService.IsExecutableOnPath;
    }

    private IReadOnlyList<Target> Targets =>
    [
        new("claude", Path.Combine(_userProfileDir, ".claude"), "claude"),
        new("codex", Path.Combine(_userProfileDir, ".codex"), "codex"),
        new("agy", Path.Combine(_userProfileDir, ".gemini", "antigravity"), "agy"),
        new("opencode", Path.Combine(_userProfileDir, ".config", "opencode"), "opencode"),
    ];

    public string SkillFilePath(string agent) =>
        Path.Combine(Resolve(agent).RootDirectory, "skills", GroveSkillContent.SkillName, "SKILL.md");

    private Target Resolve(string agent) =>
        Targets.First(t => string.Equals(t.Agent, agent, StringComparison.OrdinalIgnoreCase));

    private bool IsAgentPresent(Target t) => Directory.Exists(t.RootDirectory) || _isOnPath(t.CliName);

    public IReadOnlyList<GroveSkillTargetStatus> GetStatus() =>
        Targets.Select(t =>
        {
            var path = SkillFilePath(t.Agent);
            var exists = File.Exists(path);
            return new GroveSkillTargetStatus(
                t.Agent,
                path,
                IsAgentPresent(t),
                exists && IsManaged(path),
                exists && IsManaged(path) && ReadText(path) == GroveSkillContent.FileText);
        }).ToList();

    /// <summary>Installs (or updates) the skill for every agent present on this machine.</summary>
    public IReadOnlyList<GroveSkillResult> Install()
    {
        var results = new List<GroveSkillResult>();
        foreach (var t in Targets)
        {
            var path = SkillFilePath(t.Agent);
            if (!IsAgentPresent(t))
            {
                results.Add(new(t.Agent, path, GroveSkillOutcome.AgentMissing, "에이전트가 설치되어 있지 않아 건너뜀"));
                continue;
            }

            results.Add(Write(t.Agent, path, createIfMissing: true));
        }

        return results;
    }

    /// <summary>Rewrites only copies Grove already installed whose text is stale. Never creates new ones.</summary>
    public IReadOnlyList<GroveSkillResult> RefreshInstalled() =>
        Targets
            .Select(t => (t.Agent, Path: SkillFilePath(t.Agent)))
            .Where(x => File.Exists(x.Path) && IsManaged(x.Path))
            .Select(x => Write(x.Agent, x.Path, createIfMissing: false))
            .ToList();

    public IReadOnlyList<GroveSkillResult> Uninstall()
    {
        var results = new List<GroveSkillResult>();
        foreach (var t in Targets)
        {
            var path = SkillFilePath(t.Agent);
            if (!File.Exists(path))
            {
                results.Add(new(t.Agent, path, GroveSkillOutcome.NotInstalled, "설치되어 있지 않음"));
                continue;
            }

            if (!IsManaged(path))
            {
                results.Add(new(t.Agent, path, GroveSkillOutcome.Conflict, "Grove가 설치한 파일이 아니어서 그대로 둠"));
                continue;
            }

            try
            {
                File.Delete(path);
                var dir = Path.GetDirectoryName(path)!;
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }

                results.Add(new(t.Agent, path, GroveSkillOutcome.Removed, "스킬 제거 완료"));
            }
            catch (Exception ex)
            {
                results.Add(new(t.Agent, path, GroveSkillOutcome.Failed, $"스킬 제거 실패: {ex.Message}"));
            }
        }

        return results;
    }

    private static GroveSkillResult Write(string agent, string path, bool createIfMissing)
    {
        try
        {
            var existed = File.Exists(path);
            if (!existed && !createIfMissing)
            {
                return new(agent, path, GroveSkillOutcome.NotInstalled, "설치되어 있지 않음");
            }

            if (existed && !IsManaged(path))
            {
                return new(agent, path, GroveSkillOutcome.Conflict, "같은 이름의 스킬이 이미 있고 Grove가 만든 것이 아니어서 덮어쓰지 않음");
            }

            if (existed && ReadText(path) == GroveSkillContent.FileText)
            {
                return new(agent, path, GroveSkillOutcome.UpToDate, "이미 최신 스킬이 설치되어 있음");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, GroveSkillContent.FileText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return existed
                ? new(agent, path, GroveSkillOutcome.Updated, "스킬 갱신 완료")
                : new(agent, path, GroveSkillOutcome.Installed, "스킬 설치 완료");
        }
        catch (Exception ex)
        {
            return new(agent, path, GroveSkillOutcome.Failed, $"스킬 설치 실패: {ex.Message}");
        }
    }

    private static string ReadText(string path) =>
        File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n");

    private static bool IsManaged(string path)
    {
        try
        {
            return ReadText(path).Contains(GroveSkillContent.ManagedMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}
