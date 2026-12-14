using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Services;

/// <summary>
/// The <c>.pylon/setup.ps1</c> that would run for a new worktree, identified by the
/// raw bytes in that checkout. The hash is the version: a line-ending change is a new version.
/// </summary>
public sealed record WorktreeSetupScriptSnapshot(
    string FullPath,
    string RelativePath,
    string ContentHash,
    string Preview,
    bool IsReadable,
    string? ReadError);

/// <summary>
/// What the caller should do with setup. <see cref="WorktreeSetupDecision.Command"/> is set
/// only when something may start immediately. An unapproved script never puts a command there.
/// </summary>
public enum WorktreeSetupAction
{
    /// <summary>No saved command and no script.</summary>
    DoNothing,

    /// <summary>Run the setup command the user saved on the project. It is not repo script content.</summary>
    RunSavedCommand,

    /// <summary>Run the worktree script. Its bytes match the version already approved for the project.</summary>
    RunApprovedScript,

    /// <summary>The worktree script is new or changed. Ask before running it.</summary>
    NeedsConfirmation,

    /// <summary>Nothing can ask the user, and this script version is not approved. Do not run it.</summary>
    SkipUnapproved,

    /// <summary>The path exists but its bytes are not safe to treat as an approved version (link, too large, or unreadable).</summary>
    SkipUnreadable,

    /// <summary>The user declined the prompt.</summary>
    Declined,

    /// <summary>The file changed while the prompt was open, so the version the user saw is not the version on disk.</summary>
    ChangedWhileAsking
}

/// <summary>
/// Inputs for <see cref="WorktreeSetupConfirmation.Decide"/>.
/// <paramref name="CanPrompt"/> is false for hosts with no confirmation UI (CLI, TUI, hooks, local API).
/// </summary>
public sealed record WorktreeSetupRequest(
    string? UserSetupCommand,
    WorktreeSetupScriptSnapshot? Script,
    string? ApprovedScriptHash,
    bool CanPrompt);

/// <summary>
/// <see cref="Command"/> may be started immediately.
/// <see cref="CommandIfApproved"/> is the script command to use only after the user accepts
/// <see cref="WorktreeSetupAction.NeedsConfirmation"/>. It is not itself permission to run.
/// </summary>
public sealed record WorktreeSetupDecision(
    WorktreeSetupAction Action,
    string? Command,
    string? CommandIfApproved,
    WorktreeSetupScriptSnapshot? Script,
    bool DiffersFromApprovedVersion,
    string? ApprovedHash);

/// <summary>The question shown before an unapproved <c>.pylon/setup.ps1</c> runs.</summary>
public sealed record WorktreeSetupPrompt(
    string Title,
    string Message,
    string WorktreeName,
    string BranchName,
    string RelativePath,
    string FullPath,
    string ContentHash,
    string? ApprovedHash,
    bool DiffersFromApprovedVersion,
    string Preview);

/// <summary>
/// Decides whether a new worktree may run <c>.pylon/setup.ps1</c>.
/// PowerShell is started in the new worktree, so the bytes that would execute are that
/// checkout's copy — a PR or someone else's branch — not the copy in the project root.
/// The user approves a SHA-256 once; the same bytes may run again without a prompt, and any
/// other bytes must be confirmed again. A caller that cannot prompt skips unapproved scripts.
/// A setup command saved on the project is the user's own setting and is not this script.
/// CLI, TUI, hook, local API, and agent-start worktree creation do not launch the script.
/// </summary>
public static class WorktreeSetupConfirmation
{
    public const string RelativeScriptPath = ".pylon/setup.ps1";

    /// <summary>PowerShell command run with the worktree as the working directory, after approval.</summary>
    public const string ScriptCommand = "& \".pylon\\setup.ps1\"";

    public const int MaxScriptBytes = 1024 * 1024;
    public const int PreviewMaxLines = 20;
    public const int PreviewMaxChars = 600;

    public static bool IsContentHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length != 64)
        {
            return false;
        }

        foreach (var ch in value.Trim())
        {
            var isHex = ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads <c>.pylon/setup.ps1</c> inside <paramref name="worktreePath"/>.
    /// Returns null when that checkout has no such file. A link, an oversized file, or a file
    /// that cannot be read is returned as an unreadable snapshot so the caller does not run it.
    /// </summary>
    public static WorktreeSetupScriptSnapshot? ReadScript(string? worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath))
        {
            return null;
        }

        string root;
        string scriptPath;
        try
        {
            root = Path.GetFullPath(worktreePath.Trim());
            scriptPath = Path.GetFullPath(Path.Combine(root, ".pylon", "setup.ps1"));
        }
        catch
        {
            return null;
        }

        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!scriptPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(scriptPath))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(scriptPath);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return Unreadable(scriptPath, "링크라서 실행하지 않습니다.");
            }

            if (info.Length > MaxScriptBytes)
            {
                return Unreadable(scriptPath, "1MB를 넘겨 실행하지 않습니다.");
            }

            var bytes = File.ReadAllBytes(scriptPath);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new WorktreeSetupScriptSnapshot(
                scriptPath,
                RelativeScriptPath,
                hash,
                BuildPreview(bytes),
                IsReadable: true,
                ReadError: null);
        }
        catch (Exception)
        {
            return Unreadable(scriptPath, "읽지 못했습니다.");
        }
    }

    public static WorktreeSetupDecision Decide(WorktreeSetupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var saved = request.UserSetupCommand?.Trim();
        if (!string.IsNullOrEmpty(saved))
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.RunSavedCommand,
                Command: saved,
                CommandIfApproved: null,
                Script: null,
                DiffersFromApprovedVersion: false,
                ApprovedHash: null);
        }

        var script = request.Script;
        if (script is null)
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.DoNothing,
                Command: null,
                CommandIfApproved: null,
                Script: null,
                DiffersFromApprovedVersion: false,
                ApprovedHash: null);
        }

        if (!script.IsReadable || !IsContentHash(script.ContentHash))
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.SkipUnreadable,
                Command: null,
                CommandIfApproved: null,
                Script: script,
                DiffersFromApprovedVersion: false,
                ApprovedHash: NormalizeHash(request.ApprovedScriptHash));
        }

        var approved = NormalizeHash(request.ApprovedScriptHash);
        var matches = approved is not null &&
            string.Equals(approved, script.ContentHash, StringComparison.OrdinalIgnoreCase);
        var differs = approved is not null && !matches;

        if (matches)
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.RunApprovedScript,
                Command: ScriptCommand,
                CommandIfApproved: null,
                Script: script,
                DiffersFromApprovedVersion: false,
                ApprovedHash: approved);
        }

        if (request.CanPrompt)
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.NeedsConfirmation,
                Command: null,
                CommandIfApproved: ScriptCommand,
                Script: script,
                DiffersFromApprovedVersion: differs,
                ApprovedHash: approved);
        }

        return new WorktreeSetupDecision(
            WorktreeSetupAction.SkipUnapproved,
            Command: null,
            CommandIfApproved: null,
            Script: script,
            DiffersFromApprovedVersion: differs,
            ApprovedHash: approved);
    }

    /// <summary>
    /// Applies the user's answer. A decline or a file that no longer matches the prompted hash
    /// yields no command. Acceptance of the same bytes yields <see cref="WorktreeSetupAction.RunApprovedScript"/>.
    /// Decisions that were not waiting for a prompt are returned unchanged.
    /// </summary>
    public static WorktreeSetupDecision AfterAnswer(
        WorktreeSetupDecision pending,
        bool accepted,
        WorktreeSetupScriptSnapshot? currentScript)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.Action != WorktreeSetupAction.NeedsConfirmation)
        {
            return pending;
        }

        if (!accepted)
        {
            return pending with
            {
                Action = WorktreeSetupAction.Declined,
                Command = null,
                CommandIfApproved = null
            };
        }

        var promptedHash = pending.Script?.ContentHash;
        var sameBytes = currentScript is { IsReadable: true }
            && IsContentHash(promptedHash)
            && IsContentHash(currentScript.ContentHash)
            && string.Equals(currentScript.ContentHash, promptedHash, StringComparison.OrdinalIgnoreCase);

        if (!sameBytes)
        {
            return new WorktreeSetupDecision(
                WorktreeSetupAction.ChangedWhileAsking,
                Command: null,
                CommandIfApproved: null,
                Script: currentScript ?? pending.Script,
                DiffersFromApprovedVersion: pending.DiffersFromApprovedVersion,
                ApprovedHash: pending.ApprovedHash);
        }

        return new WorktreeSetupDecision(
            WorktreeSetupAction.RunApprovedScript,
            Command: pending.CommandIfApproved,
            CommandIfApproved: null,
            Script: currentScript,
            DiffersFromApprovedVersion: false,
            ApprovedHash: currentScript!.ContentHash.ToLowerInvariant());
    }

    public static WorktreeSetupPrompt? BuildPrompt(
        WorktreeSetupDecision decision,
        string? worktreeName,
        string? branchName)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Action != WorktreeSetupAction.NeedsConfirmation ||
            decision.Script is not { IsReadable: true } script ||
            !IsContentHash(script.ContentHash))
        {
            return null;
        }

        var name = OneLine(worktreeName, "(이름 없음)");
        var branch = OneLine(branchName, "(브랜치 없음)");
        var versionNote = decision.DiffersFromApprovedVersion && IsContentHash(decision.ApprovedHash)
            ? $"이전에 승인한 버전({ShortHash(decision.ApprovedHash!)})과 다릅니다."
            : "이 버전은 아직 승인된 적이 없습니다.";

        var message =
            $"워크트리 '{name}' (브랜치 {branch})에 체크아웃된 스크립트를 실행하려고 합니다.\n\n" +
            $"스크립트: {script.RelativePath}\n" +
            $"경로: {script.FullPath}\n" +
            $"버전 (SHA-256): {script.ContentHash}\n\n" +
            $"{versionNote}\n\n" +
            "이 파일은 워크트리 안에서 PowerShell -ExecutionPolicy Bypass로 실행됩니다.\n" +
            "다른 사람의 브랜치나 PR에 들어 있는 스크립트일 수 있습니다.\n\n" +
            "미리보기:\n" +
            $"{script.Preview}\n\n" +
            "이 버전을 실행할까요? 승인하면 같은 내용은 이 프로젝트에서 다시 묻지 않습니다.";

        return new WorktreeSetupPrompt(
            Title: "워크트리 셋업 스크립트 확인",
            Message: message,
            WorktreeName: name,
            BranchName: branch,
            RelativePath: script.RelativePath,
            FullPath: script.FullPath,
            ContentHash: script.ContentHash,
            ApprovedHash: decision.ApprovedHash,
            DiffersFromApprovedVersion: decision.DiffersFromApprovedVersion,
            Preview: script.Preview);
    }

    public static string ShortHash(string hash) =>
        hash.Trim().Length <= 12 ? hash.Trim().ToLowerInvariant() : hash.Trim().ToLowerInvariant()[..12];

    private static string? NormalizeHash(string? hash)
    {
        if (!IsContentHash(hash))
        {
            return null;
        }

        return hash!.Trim().ToLowerInvariant();
    }

    private static WorktreeSetupScriptSnapshot Unreadable(string scriptPath, string error) =>
        new(scriptPath, RelativeScriptPath, ContentHash: "", Preview: "", IsReadable: false, ReadError: error);

    private static string BuildPreview(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "(빈 파일)";
        }

        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return $"(텍스트가 아닌 파일, {bytes.Length}바이트)";
        }

        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        var taken = lines.Length > PreviewMaxLines ? lines.Take(PreviewMaxLines).ToArray() : lines;
        var preview = string.Join("\n", taken);
        var truncated = lines.Length > PreviewMaxLines || preview.Length > PreviewMaxChars;
        if (preview.Length > PreviewMaxChars)
        {
            preview = preview[..PreviewMaxChars];
        }

        if (truncated)
        {
            preview += "\n…";
        }

        return preview;
    }

    private static string OneLine(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var line = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (line.Length == 0)
        {
            return fallback;
        }

        return line.Length <= 200 ? line : line[..200];
    }
}
