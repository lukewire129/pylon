using Pylon.Core.Domain;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.AgentStart;

/// <summary>
/// "CI 수정 시작" on the PR traffic card. The row is one of my own PRs and the fix has to land on that PR, so
/// the agent works on the PR's own head branch: in the folder where that branch is already checked out, or in
/// a new worktree that checks the branch out fresh from the remote. Nothing here makes a review/... branch.
/// When Pylon cannot tell where the commits belong (a fork, a branch checked out in a folder it does not know,
/// a local branch that differs from the remote, a name it will not hand to git) it refuses with a reason.
/// It does not fall back to the review flow. Issue and review starts never reach this file.
/// </summary>
public sealed partial class AgentStartService
{
    private enum PrBranchPlace
    {
        /// <summary>Not checked out anywhere: a new worktree is made for it.</summary>
        None,
        /// <summary>Checked out in a worktree Pylon knows.</summary>
        Worktree,
        /// <summary>Checked out in the project's own folder.</summary>
        ProjectRoot,
        /// <summary>Checked out in a folder Pylon does not know. Git will not check it out a second time.</summary>
        Elsewhere
    }

    private sealed record PrBranchCheckout(PrBranchPlace Place, WorktreeModel? Worktree, string Path);

    private static bool IsPrBranchFix(AgentStartItem item) =>
        item.Kind == AgentStartKind.PullRequest
        && string.Equals(item.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal);

    /// <summary>
    /// A head branch name Pylon is willing to put into a refspec and a worktree command as it is.
    /// The character set is the one <see cref="GitService.IsSafeRefspec"/> lets through.
    /// </summary>
    public static bool IsSafeHeadBranch(string? branch) =>
        IsNamedBranch(branch)
        && branch!.Length <= 200
        && !branch.Contains(':')
        && !branch.Contains('+')
        && !branch.StartsWith('/')
        && !branch.EndsWith('/')
        && !branch.Contains("//", StringComparison.Ordinal)
        && !branch.StartsWith('.')
        && !branch.EndsWith('.')
        && !branch.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        && GitService.IsSafeRefspec(branch);

    /// <summary>"HEAD" and "detached" are what the worktree list says for a checkout with no branch, so neither can be matched as a name.</summary>
    private static bool IsNamedBranch(string? branch) =>
        !string.IsNullOrWhiteSpace(branch) && branch is not ("HEAD" or "detached");

    private async Task<AgentStartPlan> PreparePrBranchAsync(AgentStartItem item, CancellationToken cancellationToken)
    {
        var prefix = item.IsGitLab ? "mr" : "pr";
        var branch = (item.Branch ?? string.Empty).Trim();
        // Not "pr-N": that folder may still hold the review/pr-N worktree of an earlier review.
        var worktreeName = $"{prefix}-{item.Number}-fix";

        ProjectModel? project = null;
        string? remote = null;
        foreach (var candidate in _workspace.GetAllProjects().Where(p => p.IsRealPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remotes = await _git.GetRemotesAsync(candidate.RootPath, cancellationToken);
            var hit = remotes.FirstOrDefault(r => RemoteRepo.Matches(r.Url, item.HostName, item.Repo));
            if (hit is not null)
            {
                project = candidate;
                remote = hit.Name;
                break;
            }
        }

        var agents = new[] { AgentType.Claude, AgentType.Codex }.Where(_isAgentInstalled).ToList();
        var availableWorks = _workspace.GetWorks()
            .Where(w => w.Status != WorkStatus.Completed)
            .ToList();

        AgentStartPlan Blocked(string reason) => new(
            item, project, remote, branch, worktreeName, null, string.Empty, null, string.Empty, string.Empty, [], agents, reason,
            availableWorks, null, _worksRoot, OnPrBranch: true);

        if (project is null)
        {
            return Blocked($"등록된 작업공간 중에 {item.Repo}({item.HostName})를 가리키는 프로젝트가 없습니다. 먼저 그 레포를 작업공간으로 추가해 주세요.");
        }

        if (agents.Count == 0)
        {
            return Blocked("claude 또는 codex가 설치되어 있지 않습니다.");
        }

        if (item.FromFork)
        {
            // The head is in another repository. Which remote and which branch the fix belongs on is not
            // something to guess, and the review flow would put it on a branch that never reaches the PR.
            return Blocked($"이 {item.KindLabel}의 브랜치는 다른 저장소(포크)에 있습니다. 수정을 어느 저장소의 어느 브랜치에 커밋해야 하는지 Pylon이 추측하지 않으므로 시작하지 않습니다. 포크를 체크아웃한 폴더에서 직접 에이전트를 시작해 주세요.");
        }

        if (!IsNamedBranch(branch) || !GitService.IsSafeRemoteName(remote))
        {
            return Blocked($"이 {item.KindLabel}의 브랜치를 알 수 없어 시작하지 않습니다.");
        }

        var checkout = await FindPrBranchCheckoutAsync(project, branch, cancellationToken);
        if (checkout.Place == PrBranchPlace.Elsewhere)
        {
            return Blocked($"브랜치 `{branch}`가 Pylon에 등록되지 않은 다른 폴더에 체크아웃되어 있어 시작하지 않습니다. 그 폴더를 Pylon에 등록하거나 그 폴더에서 다른 브랜치로 바꾼 뒤 다시 시도해 주세요.");
        }

        var warnings = new List<string>
        {
            $"에이전트는 {item.KindLabel}의 브랜치 `{branch}`에서 직접 작업합니다. 여기서 한 커밋은 그대로 이 {item.KindLabel}의 커밋이 됩니다. 푸시는 에이전트가 하지 않고 사용자가 정합니다."
        };
        var existing = checkout.Place == PrBranchPlace.Worktree ? checkout.Worktree : null;
        var inProjectRoot = checkout.Place == PrBranchPlace.ProjectRoot;
        string folder;
        if (existing is not null || inProjectRoot)
        {
            folder = checkout.Path;
            var label = existing?.Name ?? project.Name;
            if (!Directory.Exists(folder))
            {
                return Blocked($"브랜치 `{branch}`가 체크아웃된 '{label}' 폴더를 찾을 수 없어 시작하지 않습니다.");
            }

            if (TerminalOpener is { } opener && await opener.IsFolderBusyAsync(folder, cancellationToken))
            {
                return Blocked(FolderBusyMessage(label));
            }

            warnings.Add($"브랜치 `{branch}`가 이미 체크아웃된 '{label}' 폴더에서 시작합니다. 새 워크트리를 만들지 않고, 그 폴더의 파일과 커밋하지 않은 변경은 그대로 둡니다.");
        }
        else
        {
            if (!IsSafeHeadBranch(branch))
            {
                return Blocked($"브랜치 `{branch}`의 이름에 Pylon이 git 명령에 그대로 넘기지 않는 문자가 있어 새 워크트리를 만들지 않습니다. 그 브랜치를 직접 체크아웃한 뒤 다시 시도해 주세요.");
            }

            folder = TargetPath(project, worktreeName);
            warnings.Add($"새 워크트리를 만들어 `{remote}/{branch}`를 새로 받은 뒤 브랜치 `{branch}` 자체를 체크아웃합니다. review/... 같은 새 브랜치는 만들지 않습니다.");
        }

        if (item.Draft)
        {
            warnings.Add("초안(Draft) 상태입니다.");
        }

        var context = AgentStartContext.BuildPrBranchFix(item, project, branch, remote!, folder, existing is not null || inProjectRoot);
        var existingWorkId = string.IsNullOrWhiteSpace(existing?.WorkId) ? null : existing.WorkId;
        // The fetch only adds objects. A name outside the safe set is not put into a refspec, even for a folder that already exists.
        var refspec = IsSafeHeadBranch(branch) ? $"+refs/heads/{branch}:refs/remotes/{remote}/{branch}" : null;

        return new AgentStartPlan(
            item, project, remote, branch, worktreeName, refspec, $"{remote}/{branch}", existing?.Id, folder, context, warnings, agents, null,
            availableWorks, existingWorkId, _worksRoot, OnPrBranch: true, InProjectRoot: inProjectRoot);
    }

    private async Task<AgentStartResult> StartOnPrBranchAsync(
        AgentStartPlan plan,
        ProjectModel project,
        AgentType agent,
        string contextMarkdown,
        AgentStartWorkSelection? workSelection,
        CancellationToken cancellationToken)
    {
        var opener = TerminalOpener!;
        var item = plan.Item;
        var branch = plan.BranchName;
        var remote = plan.RemoteName!;

        // The preview may be minutes old. Look again where the branch is before anything is fetched or made.
        var checkout = await FindPrBranchCheckoutAsync(project, branch, cancellationToken);
        var samePlace = plan.InProjectRoot
            ? checkout.Place == PrBranchPlace.ProjectRoot
            : plan.ExistingWorktreeId is not null
                ? checkout.Place == PrBranchPlace.Worktree && string.Equals(checkout.Worktree!.Id, plan.ExistingWorktreeId, StringComparison.Ordinal)
                : checkout.Place == PrBranchPlace.None;
        if (!samePlace)
        {
            return new AgentStartResult(false, $"확인하는 동안 브랜치 `{branch}`가 체크아웃된 곳이 바뀌어 시작하지 않았습니다. 다시 시도해 주세요.");
        }

        var note = string.Empty;
        var hasLocalBranch = false;
        if (plan.ReusesFolder)
        {
            var label = checkout.Worktree?.Name ?? project.Name;
            if (!Directory.Exists(plan.TargetPathPreview))
            {
                return new AgentStartResult(false, $"브랜치 `{branch}`가 체크아웃된 '{label}' 폴더를 찾을 수 없어 시작하지 않았습니다.");
            }

            if (await opener.IsFolderBusyAsync(plan.TargetPathPreview, cancellationToken))
            {
                return new AgentStartResult(false, FolderBusyMessage(label));
            }

            // Fetch only adds objects. The folder's files and its branch stay as they are, and `git status`
            // there now compares against the remote as it is today.
            if (plan.FetchRefspec is null ||
                !(await _git.FetchRefAsync(project.RootPath, remote, plan.FetchRefspec, cancellationToken)).Succeeded)
            {
                note = " (원격 최신 상태는 가져오지 못했습니다)";
            }
        }
        else
        {
            if (plan.FetchRefspec is null)
            {
                return new AgentStartResult(false, $"브랜치 `{branch}`를 체크아웃할 수 없어 시작하지 않았습니다.");
            }

            var fetch = await _git.FetchRefAsync(project.RootPath, remote, plan.FetchRefspec, cancellationToken);
            if (!fetch.Succeeded)
            {
                return new AgentStartResult(false, $"{item.KindLabel} 브랜치 `{branch}`를 원격에서 가져오지 못해 시작하지 않았습니다. {fetch.Message}");
            }

            var branches = await _git.ListBranchesAsync(project.RootPath, cancellationToken);
            hasLocalBranch = branches.Any(b => !b.IsRemote && string.Equals(b.Name, branch, StringComparison.OrdinalIgnoreCase));
            if (hasLocalBranch)
            {
                // A local branch of that name is left over (not checked out anywhere). Bring it up to the
                // head just fetched, fast-forward only: `git fetch . src:dst` refuses when the local branch
                // has commits the remote does not have, and then it is not for Pylon to pick a side.
                var forward = await _git.FetchRefAsync(
                    project.RootPath, ".", $"refs/remotes/{remote}/{branch}:refs/heads/{branch}", cancellationToken);
                if (!forward.Succeeded)
                {
                    return new AgentStartResult(false, $"로컬 브랜치 `{branch}`에 원격 `{remote}/{branch}`에 없는 커밋이 있어 원격 상태로 맞출 수 없습니다. 어느 쪽이 맞는지 Pylon이 추측하지 않으므로 시작하지 않았습니다. 그 브랜치를 직접 체크아웃해 정리한 뒤 다시 시도해 주세요.");
                }
            }
        }

        var worktree = checkout.Worktree;
        WorkModel? attachedWork = worktree is not null && !string.IsNullOrWhiteSpace(worktree.WorkId)
            ? _workspace.GetWork(worktree.WorkId)
            : null;
        var created = false;
        var folder = plan.TargetPathPreview;
        if (!plan.ReusesFolder)
        {
            attachedWork = ResolveOrCreateWork(plan, project, workSelection);
            var targetPath = attachedWork is null
                ? plan.TargetPathPreview
                : TargetPath(project, plan.WorktreeName, attachedWork.EffectiveFolderName);

            // The branch itself is checked out: a left-over local one as it is (now at the fetched head),
            // otherwise a new local branch of the same name cut from the remote-tracking ref.
            // The checkout may contain a .pylon/setup.ps1. This path does not run it.
            var (wt, git) = await _workspace.CreateGitWorktreeAsync(
                project.Id,
                plan.WorktreeName,
                branch,
                createNewBranch: !hasLocalBranch,
                baseBranch: hasLocalBranch ? null : plan.BaseRef,
                targetPath: targetPath,
                purpose: $"{item.KindLabel} #{item.Number} CI 수정: {item.Title}".Trim(),
                workId: attachedWork?.Id,
                cancellationToken);

            if (wt is null)
            {
                return new AgentStartResult(false, git.Message);
            }

            worktree = wt;
            created = true;
            folder = wt.Path;
            if (!hasLocalBranch)
            {
                // Git sets this by default for a branch cut from a remote-tracking ref, but a user setting can turn that off.
                var tracked = await _git.SetBranchUpstreamAsync(wt.Path, branch, remote, cancellationToken);
                if (!tracked.Succeeded)
                {
                    note = $" (원격 추적은 설정하지 못했습니다. 푸시할 때 `git push -u {remote} {branch}`가 필요합니다)";
                }
            }
        }

        // The briefing names the folder. With a Work picked in the dialog the worktree is made under that
        // Work's folder, so the path the preview showed is replaced by the one that really exists.
        var briefing = plan.TargetPathPreview.Length > 0 && !string.Equals(folder, plan.TargetPathPreview, StringComparison.Ordinal)
            ? contextMarkdown.Replace(plan.TargetPathPreview, folder, StringComparison.Ordinal)
            : contextMarkdown;

        // The briefing file lives outside the repository so it never shows up in the folder's git status.
        var contextPath = ContextFilePath(item);
        string? failure = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(contextPath)!);
            await File.WriteAllTextAsync(contextPath, briefing, cancellationToken);
        }
        catch (Exception ex)
        {
            failure = $"안내문을 저장하지 못했습니다: {ex.Message}";
        }

        var launch = failure is null ? AgentStartContext.BuildLaunchCommand(agent, contextPath) : null;
        if (failure is null && launch is null)
        {
            failure = "에이전트 시작 명령을 만들 수 없습니다.";
        }

        if (failure is null)
        {
            try
            {
                if (plan.InProjectRoot)
                {
                    opener.StartAgentInProject(project.Id, agent, launch!);
                }
                else
                {
                    opener.StartAgent(worktree!.Id, agent, launch!);
                }
            }
            catch (Exception ex)
            {
                failure = $"에이전트를 시작하지 못했습니다: {ex.Message}";
            }
        }

        if (failure is not null)
        {
            // A worktree made a moment ago is taken away again. A folder that was already there is left alone.
            if (created)
            {
                await RollbackAsync(project, worktree!);
            }

            DeleteQuietly(contextPath);
            return new AgentStartResult(false, failure);
        }

        var where = plan.InProjectRoot ? $"프로젝트 폴더 '{project.Name}'" : $"'{worktree!.Name}' 워크트리";
        var workNote = attachedWork is not null ? $" (Work: {attachedWork.Title})" : string.Empty;
        return new AgentStartResult(
            true,
            $"{item.KindLabel} #{item.Number}: {AgentTypeMetadata.ToBadgeText(agent)}를 {where}에서 시작했습니다. {item.KindLabel} 브랜치 `{branch}`에서 작업합니다.{workNote}{note}",
            worktree,
            attachedWork);
    }

    /// <summary>
    /// Where git says the branch is checked out. Asked from git, not from the saved worktree list:
    /// the user may have switched branches in a terminal since that list was written.
    /// </summary>
    private async Task<PrBranchCheckout> FindPrBranchCheckoutAsync(ProjectModel project, string branch, CancellationToken cancellationToken)
    {
        var listed = await _git.ListWorktreesAsync(project.RootPath, cancellationToken);
        var hit = listed.FirstOrDefault(w => string.Equals(w.Branch, branch, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            return new PrBranchCheckout(PrBranchPlace.None, null, string.Empty);
        }

        var registered = _workspace.GetAllWorktrees().FirstOrDefault(w => w.IsRealPath && WorkspacePath.IsSame(w.Path, hit.Path));
        if (registered is not null)
        {
            return new PrBranchCheckout(PrBranchPlace.Worktree, registered, registered.Path);
        }

        return WorkspacePath.IsSame(hit.Path, project.RootPath)
            ? new PrBranchCheckout(PrBranchPlace.ProjectRoot, null, project.RootPath)
            : new PrBranchCheckout(PrBranchPlace.Elsewhere, null, hit.Path);
    }

    private static string FolderBusyMessage(string label) =>
        $"'{label}' 폴더에 터미널이 이미 열려 있어 새 에이전트를 시작하지 않았습니다. 에이전트가 실행 중일 수 있으니 그 터미널에서 이어서 작업해 주세요.";
}
