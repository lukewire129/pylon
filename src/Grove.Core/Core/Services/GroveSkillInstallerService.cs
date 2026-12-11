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
        description: "Look at, talk to, or run commands in another Grove terminal (another worktree or card), and open another card beside yours or in a new worktree, with the `grove agent` and `grove card` CLI. Use only when the user explicitly asks to check on, hand work to, ask, run something in, or split work off to another Grove terminal, card or agent. Requires GROVE_SESSION=1."
        ---
        <!-- managed-by: grove — rewritten by `grove skill install`; edit a copy under another name instead -->

        # Grove: work with other terminals and cards

        Grove keeps every terminal alive in one background daemon, and the desktop app shows them as cards. With the
        `grove` CLI you can read another terminal, type into it, run a command in it, and open more cards.

        Before anything else, confirm you are inside a Grove terminal:

        ```bash
        test "${GROVE_SESSION:-}" = 1
        ```

        If that fails, say you are not in a Grove terminal and stop. `GROVE_TERMINAL_KEY` is your own session key; never
        message yourself.

        ## Learn the current CLI

        The installed `grove` is the authority for syntax. Run `grove --help`, which lists `grove agent ...` and
        `grove card open ...` with their options. Do not rely on remembered flags.

        - `grove agent list | read | send | run | wait` works on terminals that already exist. A `<target>` is a session
          key, a working directory, a folder name or a unique part of one. If it matches several terminals the command
          lists them and fails: use the full key.
        - `grove card open` creates a new card and prints its `key`. Use `--json` to read it reliably. Keep that key and use
          it as the `<target>` from then on; cards in the same folder cannot be told apart by folder name.

        ## Pick the right tool

        - **An agent** (claude, codex): `send` it a message. `send` refuses a terminal with no agent detected.
        - **A plain shell** (tests, builds, servers): `run` a command in it. `run` refuses a terminal where an agent runs.
          Open one with `grove card open --dir <side> --shell`.
        - **Work that edits files**: give it its own worktree with `grove card open --branch <name>`. It starts the agent
          in a new branch and worktree, in its own workspace (it shows up in the sidebar, not beside your card), and it does
          not take the screen from the person.

        ## Where a new card goes

        - Use the side the user asked for. If they named none, look at what is open and pick one yourself, rather than
          asking: a card you open should not squeeze the others.
        - A card already lying on that side is reused: nothing new starts and you get its key. If a non-terminal card is
          there, the command says so; choose another side.
        - A card opened with `--dir` runs in the same folder as you. Give it reading, reviewing or testing work, or work
          on files you are not editing. Never let two agents edit the same files at once.
        - Do not create a worktree, or a card in another place, unless the user asked for that.
        - The agent defaults to the one you are. Only claude and codex can be started this way.

        ## Hand work over

        - `--handoff <file>` starts the new agent with a first prompt that points at that file. Write the file yourself
          first: the goal, what has been decided, the files involved, and what you want back. Do not paste the whole
          conversation. Without it the agent starts empty and you `send` it the task.
        - The other agent does not see your conversation. Make every message self-contained: name the files, the goal, and
          what you want back.
        - To pass one card's result to another: `read` the first, then `send` the second a message with what matters. If
          `read` does not show the whole answer, ask the first agent to write it to a file and send the path; do not ask
          for a file in the first message.

        ## Read before you act, and wait properly

        1. `grove agent list` first; do not guess a key.
        2. `grove agent read <target>` before you send, to see whether the other agent is idle, working, or waiting on a
           question.
        3. Never answer an approval or permission prompt on another agent's behalf. If the terminal shows one, tell the
           user.
        4. A card you just opened takes a moment to start: `grove agent wait <key>`, then `read`, then `send`.
        5. After sending, `grove agent wait <target>` returns when the terminal has been quiet for a while. That does not
           mean it finished: the agent may be stuck on a question or an approval. Always `read` before deciding.
        6. For a command in a shell, `grove agent wait <target> --match "<text>"` waits until that text is on the screen.
           Pick text the command line itself does not contain (the typed command is on the screen too), and read the
           output to judge success: you do not get an exit code.
        7. A timeout does not prove the input was not delivered. `read` first; do not send the same thing again blindly.
        8. `read` shows the terminal screen, not a transcript; older output may have scrolled away.

        ## Safety

        - Only close or stop what you opened.
        - Use `send --force` on a terminal without an agent only if the user asked for it; prefer `run` for shells.
        - `grove card` needs the Grove desktop app or the Grove TUI to be running and to show your own card; `grove agent` needs the daemon.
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
