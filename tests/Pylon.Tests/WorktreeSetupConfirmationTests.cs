using System.Security.Cryptography;
using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class WorktreeSetupConfirmationTests
{
    private const string HelloHash = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
    private const string OtherHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void Decide_NoCommandAndNoScript_DoesNothing()
    {
        var decision = Decide("  ", script: null, approved: null, canPrompt: true);

        Assert.Equal(WorktreeSetupAction.DoNothing, decision.Action);
        Assert.Null(decision.Command);
        Assert.Null(decision.CommandIfApproved);
        Assert.Null(decision.Script);
        Assert.False(decision.DiffersFromApprovedVersion);
    }

    [Fact]
    public void Decide_SavedCommand_RunsWithoutPrompt_EvenWhenAnUnapprovedScriptIsPresent()
    {
        var decision = Decide("  dotnet restore  ", Readable(HelloHash), OtherHash, canPrompt: true);

        Assert.Equal(WorktreeSetupAction.RunSavedCommand, decision.Action);
        Assert.Equal("dotnet restore", decision.Command);
        Assert.Null(decision.CommandIfApproved);
        Assert.Null(decision.Script);
        Assert.False(decision.DiffersFromApprovedVersion);
    }

    [Fact]
    public void Decide_SavedCommand_RunsWhenTheScriptCannotBeRead()
    {
        var decision = Decide("pnpm install", Unreadable(), approved: null, canPrompt: false);

        Assert.Equal(WorktreeSetupAction.RunSavedCommand, decision.Action);
        Assert.Equal("pnpm install", decision.Command);
        Assert.Null(decision.Script);
    }

    [Fact]
    public void Decide_BlankSavedCommand_IsNotACommand()
    {
        var decision = Decide("   ", Readable(HelloHash), approved: null, canPrompt: true);

        Assert.Equal(WorktreeSetupAction.NeedsConfirmation, decision.Action);
    }

    [Fact]
    public void Decide_UnapprovedScript_AsksWhenTheCallerCanPrompt()
    {
        var decision = Decide(command: null, Readable(HelloHash, "Write-Output 'hi'"), approved: null, canPrompt: true);

        Assert.Equal(WorktreeSetupAction.NeedsConfirmation, decision.Action);
        Assert.Null(decision.Command);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, decision.CommandIfApproved);
        Assert.Equal(HelloHash, decision.Script!.ContentHash);
        Assert.False(decision.DiffersFromApprovedVersion);
        Assert.Null(decision.ApprovedHash);
    }

    [Fact]
    public void Decide_UnapprovedScript_SkipsWhenTheCallerCannotPrompt()
    {
        var decision = Decide(command: null, Readable(HelloHash), approved: "   ", canPrompt: false);

        Assert.Equal(WorktreeSetupAction.SkipUnapproved, decision.Action);
        Assert.Null(decision.Command);
        Assert.Null(decision.CommandIfApproved);
        Assert.False(decision.DiffersFromApprovedVersion);
        Assert.Equal(HelloHash, decision.Script!.ContentHash);
    }

    [Fact]
    public void Decide_ApprovedHash_RunsWithoutPrompt_EvenWhenTheCallerCannotPrompt()
    {
        var decision = Decide(command: null, Readable(HelloHash), HelloHash.ToUpperInvariant(), canPrompt: false);

        Assert.Equal(WorktreeSetupAction.RunApprovedScript, decision.Action);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, decision.Command);
        Assert.Null(decision.CommandIfApproved);
        Assert.False(decision.DiffersFromApprovedVersion);
        Assert.Equal(HelloHash, decision.ApprovedHash);
    }

    [Fact]
    public void Decide_DifferentHash_AsksAndReportsThatItDiffersFromTheApprovedVersion()
    {
        var decision = Decide(command: null, Readable(HelloHash), OtherHash, canPrompt: true);

        Assert.Equal(WorktreeSetupAction.NeedsConfirmation, decision.Action);
        Assert.Null(decision.Command);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, decision.CommandIfApproved);
        Assert.True(decision.DiffersFromApprovedVersion);
        Assert.Equal(OtherHash, decision.ApprovedHash);
    }

    [Fact]
    public void Decide_DifferentHash_SkipsWhenTheCallerCannotPrompt()
    {
        var decision = Decide(command: null, Readable(HelloHash), OtherHash, canPrompt: false);

        Assert.Equal(WorktreeSetupAction.SkipUnapproved, decision.Action);
        Assert.Null(decision.Command);
        Assert.Null(decision.CommandIfApproved);
        Assert.True(decision.DiffersFromApprovedVersion);
        Assert.Equal(OtherHash, decision.ApprovedHash);
    }

    [Fact]
    public void Decide_MalformedApprovedHash_IsTreatedAsNeverApproved()
    {
        var decision = Decide(command: null, Readable(HelloHash), "not-a-hash", canPrompt: true);

        Assert.Equal(WorktreeSetupAction.NeedsConfirmation, decision.Action);
        Assert.False(decision.DiffersFromApprovedVersion);
        Assert.Null(decision.ApprovedHash);
    }

    [Fact]
    public void Decide_UnreadableScript_NeverRuns()
    {
        var asking = Decide(command: null, Unreadable(), HelloHash, canPrompt: true);
        var silent = Decide(command: null, Unreadable(), approved: null, canPrompt: false);

        Assert.Equal(WorktreeSetupAction.SkipUnreadable, asking.Action);
        Assert.Equal(WorktreeSetupAction.SkipUnreadable, silent.Action);
        Assert.Null(asking.Command);
        Assert.Null(asking.CommandIfApproved);
        Assert.Null(silent.Command);
        Assert.Equal("링크라서 실행하지 않습니다.", asking.Script!.ReadError);
    }

    [Fact]
    public void Decide_RejectsANullRequest()
    {
        Assert.Throws<ArgumentNullException>(() => WorktreeSetupConfirmation.Decide(null!));
    }

    [Fact]
    public void AfterAnswer_Decline_DoesNotRun()
    {
        var pending = Decide(command: null, Readable(HelloHash), approved: null, canPrompt: true);

        var decision = WorktreeSetupConfirmation.AfterAnswer(pending, accepted: false, Readable(HelloHash));

        Assert.Equal(WorktreeSetupAction.Declined, decision.Action);
        Assert.Null(decision.Command);
        Assert.Null(decision.CommandIfApproved);
    }

    [Fact]
    public void AfterAnswer_Accept_RunsOnlyWhenTheBytesStillMatch()
    {
        var pending = Decide(command: null, Readable(HelloHash), OtherHash, canPrompt: true);

        var same = WorktreeSetupConfirmation.AfterAnswer(pending, accepted: true, Readable(HelloHash));
        var changed = WorktreeSetupConfirmation.AfterAnswer(pending, accepted: true, Readable(OtherHash));
        var missing = WorktreeSetupConfirmation.AfterAnswer(pending, accepted: true, currentScript: null);

        Assert.Equal(WorktreeSetupAction.RunApprovedScript, same.Action);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, same.Command);
        Assert.Null(same.CommandIfApproved);
        Assert.Equal(HelloHash, same.ApprovedHash);
        Assert.False(same.DiffersFromApprovedVersion);

        Assert.Equal(WorktreeSetupAction.ChangedWhileAsking, changed.Action);
        Assert.Null(changed.Command);
        Assert.Null(changed.CommandIfApproved);
        Assert.Equal(WorktreeSetupAction.ChangedWhileAsking, missing.Action);
        Assert.Null(missing.Command);
    }

    [Fact]
    public void AfterAnswer_LeavesADecisionThatWasNotWaitingForAPrompt()
    {
        var saved = Decide("dotnet test", Readable(HelloHash), approved: null, canPrompt: true);

        var decision = WorktreeSetupConfirmation.AfterAnswer(saved, accepted: false, currentScript: null);

        Assert.Same(saved, decision);
        Assert.Equal("dotnet test", decision.Command);
    }

    [Fact]
    public void BuildPrompt_DescribesTheScriptVersionAndBranch_WhenNothingWasApprovedYet()
    {
        var script = Readable(HelloHash, "Write-Output 'from-pr'");
        var decision = Decide(command: null, script, approved: null, canPrompt: true);

        var prompt = WorktreeSetupConfirmation.BuildPrompt(decision, "wt-orange", "pr/123-review");

        Assert.NotNull(prompt);
        Assert.Equal("워크트리 셋업 스크립트 확인", prompt.Title);
        Assert.Equal("wt-orange", prompt.WorktreeName);
        Assert.Equal("pr/123-review", prompt.BranchName);
        Assert.Equal(WorktreeSetupConfirmation.RelativeScriptPath, prompt.RelativePath);
        Assert.Equal(script.FullPath, prompt.FullPath);
        Assert.Equal(HelloHash, prompt.ContentHash);
        Assert.False(prompt.DiffersFromApprovedVersion);
        Assert.Null(prompt.ApprovedHash);
        Assert.Contains("wt-orange", prompt.Message);
        Assert.Contains("pr/123-review", prompt.Message);
        Assert.Contains(WorktreeSetupConfirmation.RelativeScriptPath, prompt.Message);
        Assert.Contains(script.FullPath, prompt.Message);
        Assert.Contains(HelloHash, prompt.Message);
        Assert.Contains("이 버전은 아직 승인된 적이 없습니다.", prompt.Message);
        Assert.Contains("ExecutionPolicy Bypass", prompt.Message);
        Assert.Contains("Write-Output 'from-pr'", prompt.Message);
        Assert.Contains("다시 묻지 않습니다", prompt.Message);
        Assert.DoesNotContain("다릅니다", prompt.Message);
    }

    [Fact]
    public void BuildPrompt_SaysWhenTheVersionDiffersFromTheApprovedOne()
    {
        var decision = Decide(command: null, Readable(HelloHash, "Get-Content secret"), OtherHash, canPrompt: true);

        var prompt = WorktreeSetupConfirmation.BuildPrompt(decision, "feature", "origin/pr-9");

        Assert.NotNull(prompt);
        Assert.True(prompt.DiffersFromApprovedVersion);
        Assert.Equal(OtherHash, prompt.ApprovedHash);
        Assert.Contains("이전에 승인한 버전(" + WorktreeSetupConfirmation.ShortHash(OtherHash) + ")과 다릅니다.", prompt.Message);
        Assert.DoesNotContain("아직 승인된 적이 없습니다", prompt.Message);
        Assert.Contains("Get-Content secret", prompt.Preview);
    }

    [Fact]
    public void BuildPrompt_ReturnsNullUnlessTheDecisionIsAsking()
    {
        var approved = Decide(command: null, Readable(HelloHash), HelloHash, canPrompt: true);
        var skipped = Decide(command: null, Readable(HelloHash), approved: null, canPrompt: false);

        Assert.Equal(WorktreeSetupAction.RunApprovedScript, approved.Action);
        Assert.Null(WorktreeSetupConfirmation.BuildPrompt(approved, "wt", "main"));
        Assert.Null(WorktreeSetupConfirmation.BuildPrompt(skipped, "wt", "main"));
        Assert.Null(WorktreeSetupConfirmation.BuildPrompt(
            Decide(command: null, script: null, approved: null, canPrompt: true),
            "wt",
            "main"));
    }

    [Fact]
    public void BuildPrompt_CollapsesANameThatContainsANewline()
    {
        var decision = Decide(command: null, Readable(HelloHash), approved: null, canPrompt: true);

        var prompt = WorktreeSetupConfirmation.BuildPrompt(decision, "bad\nname", "  ");

        Assert.NotNull(prompt);
        Assert.Equal("bad name", prompt.WorktreeName);
        Assert.Equal("(브랜치 없음)", prompt.BranchName);
        Assert.DoesNotContain("\nname", prompt.Message);
    }

    [Fact]
    public void ResolveSetupCommand_ReturnsOnlyTheCommandTheUserSaved()
    {
        var saved = new ProjectModel("p1", "Repo", "/repo", "main", "", IsRealPath: true, SetupCommand: "  npm ci  ");
        var bare = saved with { SetupCommand = "" };

        Assert.Equal("npm ci", WorktreeBootstrapService.ResolveSetupCommand(saved));
        Assert.Null(WorktreeBootstrapService.ResolveSetupCommand(bare));
        Assert.Null(WorktreeBootstrapService.ResolveSetupCommand(null));
    }

    [Fact]
    public void ReadScript_MissingFile_ReturnsNull()
    {
        using var temp = new TempTree();
        var worktree = temp.Directory("empty-wt");
        var elsewhere = temp.Directory("other-checkout");
        WriteScript(elsewhere, "Write-Output 'only-in-the-other-tree'");

        Assert.Null(WorktreeSetupConfirmation.ReadScript(worktree));
        Assert.Null(WorktreeSetupConfirmation.ReadScript(temp.Directory("missing") + "-nope"));
        Assert.Null(WorktreeSetupConfirmation.ReadScript("  "));
        Assert.Null(WorktreeSetupConfirmation.ReadScript(null));
    }

    [Fact]
    public void ReadScript_HashesTheWorktreeCopy_NotASiblingCheckout()
    {
        using var temp = new TempTree();
        var root = temp.Directory("repo");
        var worktree = temp.Directory("pr-branch");
        WriteScript(root, "hello");
        WriteScript(worktree, "hello-from-branch");

        var script = WorktreeSetupConfirmation.ReadScript(worktree);

        Assert.NotNull(script);
        Assert.True(script.IsReadable);
        Assert.Equal(HelloHash, WorktreeSetupConfirmation.ReadScript(root)!.ContentHash);
        Assert.NotEqual(script.ContentHash, WorktreeSetupConfirmation.ReadScript(root)!.ContentHash);
        Assert.Equal(Sha256("hello-from-branch"), script.ContentHash);
        Assert.Equal(WorktreeSetupConfirmation.RelativeScriptPath, script.RelativePath);
        Assert.EndsWith(Path.Combine(".pylon", "setup.ps1"), script.FullPath);
        Assert.Contains(worktree, script.FullPath);
    }

    [Fact]
    public void ReadScript_TreatsLineEndingsAsDifferentVersions()
    {
        using var temp = new TempTree();
        var lf = temp.Directory("lf");
        var crlf = temp.Directory("crlf");
        WriteBytes(lf, "a\n"u8.ToArray());
        WriteBytes(crlf, "a\r\n"u8.ToArray());

        var lfScript = WorktreeSetupConfirmation.ReadScript(lf);
        var crlfScript = WorktreeSetupConfirmation.ReadScript(crlf);

        Assert.NotNull(lfScript);
        Assert.NotNull(crlfScript);
        Assert.NotEqual(lfScript.ContentHash, crlfScript.ContentHash);
        Assert.Equal(Sha256Bytes("a\n"u8.ToArray()), lfScript.ContentHash);
        Assert.Equal(Sha256Bytes("a\r\n"u8.ToArray()), crlfScript.ContentHash);
    }

    [Fact]
    public void ReadScript_EmptyFile_IsAVersionThatStillNeedsConfirmation()
    {
        using var temp = new TempTree();
        var worktree = temp.Directory("empty-script");
        WriteBytes(worktree, []);

        var script = WorktreeSetupConfirmation.ReadScript(worktree);
        var decision = Decide(command: null, script, approved: null, canPrompt: true);

        Assert.NotNull(script);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", script.ContentHash);
        Assert.Equal("(빈 파일)", script.Preview);
        Assert.Equal(WorktreeSetupAction.NeedsConfirmation, decision.Action);
    }

    [Fact]
    public void ReadScript_TruncatesThePreview_AndHashesTheWholeFile()
    {
        using var temp = new TempTree();
        var manyLines = temp.Directory("lines");
        var longLine = temp.Directory("long");
        var lineBody = string.Join("\n", Enumerable.Range(0, 21).Select(i => $"line-{i:00}"));
        WriteScript(manyLines, lineBody);
        var longBody = new string('x', WorktreeSetupConfirmation.PreviewMaxChars + 100);
        WriteScript(longLine, longBody);

        var lines = WorktreeSetupConfirmation.ReadScript(manyLines);
        var wide = WorktreeSetupConfirmation.ReadScript(longLine);

        Assert.NotNull(lines);
        Assert.Contains("line-00", lines.Preview);
        Assert.DoesNotContain("line-20", lines.Preview);
        Assert.EndsWith("…", lines.Preview);
        Assert.Equal(Sha256(lineBody), lines.ContentHash);

        Assert.NotNull(wide);
        Assert.True(wide.Preview.Length < longBody.Length);
        Assert.EndsWith("…", wide.Preview);
        Assert.Equal(Sha256(longBody), wide.ContentHash);
        Assert.DoesNotContain(longBody, wide.Preview);
    }

    [Fact]
    public void ReadScript_DoesNotPreviewNullBytesAsText()
    {
        using var temp = new TempTree();
        var worktree = temp.Directory("binary");
        var bytes = new byte[] { 0x57, 0x00, 0x41 };
        WriteBytes(worktree, bytes);

        var script = WorktreeSetupConfirmation.ReadScript(worktree);
        var decision = Decide(command: null, script, approved: null, canPrompt: false);

        Assert.NotNull(script);
        Assert.Contains("텍스트가 아닌 파일", script.Preview);
        Assert.Equal(Sha256Bytes(bytes), script.ContentHash);
        Assert.Equal(WorktreeSetupAction.SkipUnapproved, decision.Action);
        Assert.Null(decision.Command);
    }

    [Fact]
    public void ReadScript_RefusesASymbolicLink()
    {
        using var temp = new TempTree();
        var outside = temp.Directory("outside");
        var target = Path.Combine(outside, "evil.ps1");
        File.WriteAllText(target, "Remove-Item -Recurse -Force /");
        var worktree = temp.Directory("linked");
        Directory.CreateDirectory(Path.Combine(worktree, ".pylon"));
        var link = Path.Combine(worktree, ".pylon", "setup.ps1");
        File.CreateSymbolicLink(link, target);

        var script = WorktreeSetupConfirmation.ReadScript(worktree);
        var decision = Decide(command: null, script, approved: null, canPrompt: true);

        Assert.NotNull(script);
        Assert.False(script.IsReadable);
        Assert.Equal("", script.ContentHash);
        Assert.Contains("링크", script.ReadError);
        Assert.Equal(WorktreeSetupAction.SkipUnreadable, decision.Action);
        Assert.Null(decision.Command);
        Assert.Null(decision.CommandIfApproved);
    }

    [Fact]
    public void ReadScript_RefusesAFileLargerThanTheConfirmationLimit()
    {
        using var temp = new TempTree();
        var worktree = temp.Directory("huge");
        var bytes = new byte[WorktreeSetupConfirmation.MaxScriptBytes + 1];
        bytes[0] = (byte)'A';
        WriteBytes(worktree, bytes);

        var script = WorktreeSetupConfirmation.ReadScript(worktree);
        var decision = Decide(command: null, script, HelloHash, canPrompt: true);

        Assert.NotNull(script);
        Assert.False(script.IsReadable);
        Assert.Contains("1MB", script.ReadError);
        Assert.Equal(WorktreeSetupAction.SkipUnreadable, decision.Action);
        Assert.Null(decision.Command);
    }

    private static WorktreeSetupDecision Decide(
        string? command,
        WorktreeSetupScriptSnapshot? script,
        string? approved,
        bool canPrompt) =>
        WorktreeSetupConfirmation.Decide(new WorktreeSetupRequest(command, script, approved, canPrompt));

    private static WorktreeSetupScriptSnapshot Readable(string hash, string preview = "echo hi") =>
        new(
            "/worktrees/wt/.pylon/setup.ps1",
            WorktreeSetupConfirmation.RelativeScriptPath,
            hash,
            preview,
            IsReadable: true,
            ReadError: null);

    private static WorktreeSetupScriptSnapshot Unreadable() =>
        new(
            "/worktrees/wt/.pylon/setup.ps1",
            WorktreeSetupConfirmation.RelativeScriptPath,
            ContentHash: "",
            Preview: "",
            IsReadable: false,
            ReadError: "링크라서 실행하지 않습니다.");

    private static void WriteScript(string worktree, string content)
    {
        var dir = Path.Combine(worktree, ".pylon");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "setup.ps1"), content);
    }

    private static void WriteBytes(string worktree, byte[] content)
    {
        var dir = Path.Combine(worktree, ".pylon");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "setup.ps1"), content);
    }

    private static string Sha256(string text) => Sha256Bytes(Encoding.UTF8.GetBytes(text));

    private static string Sha256Bytes(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class TempTree : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pylon-setup-" + Guid.NewGuid().ToString("N"));

        public TempTree() => System.IO.Directory.CreateDirectory(Root);

        public string Directory(string name)
        {
            var path = Path.Combine(Root, name);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (System.IO.Directory.Exists(Root))
                {
                    System.IO.Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}

public sealed class WorktreeSetupShellTests
{
    [Fact]
    public async Task CreatingWorktree_AsksThenRunsTheWorktreeScript_AndRemembersThatVersion()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var branchScript = "Write-Output 'from-branch'";
        var rootScript = "Write-Output 'from-root'";
        WriteScript(repo, rootScript);
        var git = new SetupScriptGitService { ScriptText = branchScript };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);
        var prompts = new List<WorktreeSetupPrompt>();
        shell.ConfirmWorktreeSetupScript = seen =>
        {
            prompts.Add(seen);
            return true;
        };

        var firstPath = temp.Directory("wt-a");
        await CreateWorktreeAsync(sidebar, project, "feature-a", firstPath);
        await runner.WaitForCount(1);

        var prompt = Assert.Single(prompts);
        Assert.Equal(Sha256(branchScript), prompt.ContentHash);
        Assert.NotEqual(Sha256(rootScript), prompt.ContentHash);
        Assert.Contains(Path.Combine(firstPath, ".pylon", "setup.ps1"), prompt.FullPath);
        Assert.Contains("feature-a", prompt.Message);
        Assert.Contains("아직 승인된 적이 없습니다", prompt.Message);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, runner.Calls[0].Command);
        Assert.Equal(firstPath, runner.Calls[0].Dir);
        Assert.Equal(Sha256(branchScript), state.GetProject(project.Id)!.ApprovedSetupScriptHash);

        var secondPath = temp.Directory("wt-b");
        await CreateWorktreeAsync(sidebar, project, "feature-b", secondPath);
        await runner.WaitForCount(2);

        Assert.Single(prompts);
        Assert.Equal(WorktreeSetupConfirmation.ScriptCommand, runner.Calls[1].Command);
        Assert.Equal(secondPath, runner.Calls[1].Dir);
    }

    [Fact]
    public async Task CreatingWorktree_SecondVersion_AsksAgainBecauseItDiffers()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var git = new SetupScriptGitService { ScriptText = "Write-Output 'v1'" };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);
        var prompts = new List<WorktreeSetupPrompt>();
        shell.ConfirmWorktreeSetupScript = seen =>
        {
            prompts.Add(seen);
            return true;
        };

        await CreateWorktreeAsync(sidebar, project, "feature-a", temp.Directory("wt-a"));
        await runner.WaitForCount(1);
        git.ScriptText = "Write-Output 'v2-from-pr'";
        await CreateWorktreeAsync(sidebar, project, "feature-b", temp.Directory("wt-b"));
        await runner.WaitForCount(2);

        Assert.Equal(2, prompts.Count);
        Assert.True(prompts[1].DiffersFromApprovedVersion);
        Assert.Contains("다릅니다", prompts[1].Message);
        Assert.Contains(WorktreeSetupConfirmation.ShortHash(prompts[0].ContentHash), prompts[1].Message);
        Assert.NotEqual(prompts[0].ContentHash, prompts[1].ContentHash);
    }

    [Fact]
    public async Task CreatingWorktree_Decline_DoesNotRunOrRemember()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var git = new SetupScriptGitService { ScriptText = "Write-Output 'nope'" };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);
        shell.ConfirmWorktreeSetupScript = _ => false;

        await CreateWorktreeAsync(sidebar, project, "feature-a", temp.Directory("wt-a"));

        Assert.Empty(runner.Calls);
        Assert.Equal("", state.GetProject(project.Id)!.ApprovedSetupScriptHash);
        Assert.Contains("거부했습니다", shell.StatusMessage);
    }

    [Fact]
    public async Task CreatingWorktree_ChangedWhileAsking_DoesNotRunOrRemember()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var git = new SetupScriptGitService { ScriptText = "Write-Output 'original'" };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);
        shell.ConfirmWorktreeSetupScript = prompt =>
        {
            File.WriteAllText(prompt.FullPath, "Write-Output 'swapped'");
            return true;
        };

        await CreateWorktreeAsync(sidebar, project, "feature-a", temp.Directory("wt-a"));

        Assert.Empty(runner.Calls);
        Assert.Equal("", state.GetProject(project.Id)!.ApprovedSetupScriptHash);
        Assert.Contains("바뀌었습니다", shell.StatusMessage);
    }

    [Fact]
    public async Task CreatingWorktree_WithoutAConfirmHandler_DoesNotRunTheScript()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var git = new SetupScriptGitService { ScriptText = "Write-Output 'silent'" };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);

        await CreateWorktreeAsync(sidebar, project, "feature-a", temp.Directory("wt-a"));

        Assert.Null(shell.ConfirmWorktreeSetupScript);
        Assert.Empty(runner.Calls);
        Assert.Equal("", state.GetProject(project.Id)!.ApprovedSetupScriptHash);
        Assert.Contains("확인 후에만 실행됩니다", shell.StatusMessage);
    }

    [Fact]
    public async Task CreatingWorktree_DoesNotRunAScriptThatExistsOnlyInTheProjectRoot()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        WriteScript(repo, "Write-Output 'from-root-only'");
        var git = new SetupScriptGitService { ScriptText = null };
        var runner = new RecordingRunner();
        var (shell, sidebar, _, project) = await CreateShellAsync(git, runner, repo);
        var prompts = 0;
        shell.ConfirmWorktreeSetupScript = _ =>
        {
            prompts++;
            return true;
        };

        var worktree = temp.Directory("wt-a");
        await CreateWorktreeAsync(sidebar, project, "feature-a", worktree);

        Assert.Equal(0, prompts);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Path.Combine(worktree, ".pylon", "setup.ps1")));
    }

    [Fact]
    public async Task CreatingWorktree_SavedCommand_RunsWithoutAskingAboutTheScript()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var git = new SetupScriptGitService { ScriptText = "Write-Output 'ignored-script'" };
        var runner = new RecordingRunner();
        var (shell, sidebar, state, project) = await CreateShellAsync(git, runner, repo);
        state.UpdateProjectSetupCommand(project.Id, "  dotnet restore  ");
        var prompts = 0;
        shell.ConfirmWorktreeSetupScript = _ =>
        {
            prompts++;
            return false;
        };

        var worktree = temp.Directory("wt-a");
        await CreateWorktreeAsync(sidebar, project, "feature-a", worktree);
        await runner.WaitForCount(1);

        Assert.Equal(0, prompts);
        Assert.Equal("dotnet restore", runner.Calls[0].Command);
        Assert.Equal(worktree, runner.Calls[0].Dir);
        Assert.Equal("", state.GetProject(project.Id)!.ApprovedSetupScriptHash);
    }

    [Fact]
    public async Task ApproveWorktreeSetupScript_RoundTripsAndRejectsABadHash()
    {
        using var temp = new TempTree();
        var repo = temp.Directory("repo");
        var statePath = Path.Combine(temp.Root, "state.json");
        var git = new SetupScriptGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(), new JsonAppStateStore(statePath));
        var project = await state.RegisterLocalProjectAsync(repo, null);
        var hash = new string('A', 64);

        Assert.Null(state.ApproveWorktreeSetupScript(project.Id, "abc"));
        Assert.Null(state.ApproveWorktreeSetupScript(project.Id, new string('g', 64)));
        Assert.Null(state.ApproveWorktreeSetupScript(project.Id, new string('a', 63)));
        Assert.Null(state.ApproveWorktreeSetupScript("", hash));
        Assert.Equal("", state.GetProject(project.Id)!.ApprovedSetupScriptHash);

        var updated = state.ApproveWorktreeSetupScript(project.Id, "  " + hash + "  ");
        Assert.NotNull(updated);
        Assert.Equal(hash.ToLowerInvariant(), updated.ApprovedSetupScriptHash);
        Assert.Same(updated, state.ApproveWorktreeSetupScript(project.Id, hash.ToLowerInvariant()));

        var json = File.ReadAllText(statePath);
        Assert.Contains("approvedSetupScriptHash", json);
        Assert.Contains(hash.ToLowerInvariant(), json);

        var reloaded = new WorkspaceStateService(git, seedData: null, new BotHarnessService(), new JsonAppStateStore(statePath));
        Assert.Equal(hash.ToLowerInvariant(), reloaded.GetProject(project.Id)!.ApprovedSetupScriptHash);
    }

    private static async Task<(MainShellViewModel Shell, LeftSidebarViewModel Sidebar, WorkspaceStateService State, ProjectModel Project)> CreateShellAsync(
        SetupScriptGitService git,
        RecordingRunner runner,
        string repo)
    {
        var state = new WorkspaceStateService(git);
        var project = await state.RegisterLocalProjectAsync(repo, null);
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService(), gitService: git);
        var workspace = new WorkspaceTabsViewModel(
            new FakePowerShellSessionFactory(),
            dispatcher,
            new MarkdownRenderService(),
            api,
            new FileSystemService());
        var inspector = new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService());
        var shell = new MainShellViewModel(
            state,
            api,
            dispatcher,
            sidebar,
            workspace,
            inspector,
            gitService: git,
            setupCommandRunner: runner.Run);
        return (shell, sidebar, state, project);
    }

    private static async Task CreateWorktreeAsync(
        LeftSidebarViewModel sidebar,
        ProjectModel project,
        string name,
        string path)
    {
        sidebar.OpenAddWorktreeDialogCommand.Execute(project);
        sidebar.NewWorktreeName = name;
        sidebar.NewWorktreePath = path;
        await sidebar.ConfirmAddWorktreeCommand.ExecuteAsync(null);
        Assert.Null(sidebar.AddWorktreeValidationError);
    }

    private static void WriteScript(string directory, string content)
    {
        var dir = Path.Combine(directory, ".pylon");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "setup.ps1"), content);
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class RecordingRunner
    {
        public List<(string Dir, string Command)> Calls { get; } = [];

        public Task<WorktreeSetupRunResult> Run(string dir, string command, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add((dir, command));
            }

            return Task.FromResult(new WorktreeSetupRunResult(true, 0, "ok"));
        }

        public async Task WaitForCount(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                int seen;
                lock (Calls)
                {
                    seen = Calls.Count;
                }

                if (seen >= count)
                {
                    return;
                }

                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"expected {count} setup runs, saw {seen}");
                }

                await Task.Delay(15);
            }
        }
    }

    private sealed class SetupScriptGitService : IGitService
    {
        public string? ScriptText { get; set; }

        public Task<string> GetCurrentBranchAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult("main");

        public Task<IReadOnlyList<DiscoveredWorktree>> ListWorktreesAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredWorktree>>([]);

        public Task<IReadOnlyList<GitFileChange>> GetChangedFilesAsync(string worktreeId, string directoryPath, bool isRealPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitFileChange>>([]);

        public Task<DiffPair> GetFileDiffContentsAsync(GitFileChange change, string rootPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiffPair(string.Empty, string.Empty, change.StatusLabel));

        public Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<GitBranchInfo>> ListBranchesAsync(string directoryPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitBranchInfo>>([new GitBranchInfo("main", IsCurrent: true, IsRemote: false)]);

        public Task<GitOperationResult> AddWorktreeAsync(
            string repositoryPath,
            string targetPath,
            string branchName,
            bool createNewBranch,
            string? baseBranch = null,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(targetPath);
            if (ScriptText is not null)
            {
                var dir = Path.Combine(targetPath, ".pylon");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "setup.ps1"), ScriptText);
            }

            return Task.FromResult(new GitOperationResult(true, "ok", targetPath, branchName));
        }

        public Task<GitOperationResult> CreateBranchAsync(
            string repositoryPath,
            string branchName,
            string? baseBranch = null,
            bool checkoutAfterCreate = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GitOperationResult(true, "ok", repositoryPath, branchName));
    }

    private sealed class TempTree : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pylon-setup-shell-" + Guid.NewGuid().ToString("N"));

        public TempTree() => System.IO.Directory.CreateDirectory(Root);

        public string Directory(string name)
        {
            var path = Path.Combine(Root, name);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (System.IO.Directory.Exists(Root))
                {
                    System.IO.Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
