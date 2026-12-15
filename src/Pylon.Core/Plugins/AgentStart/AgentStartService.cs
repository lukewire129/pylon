using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.AgentStart;

/// <summary>Opens a terminal for the worktree and runs the agent command in it (implemented by the main window view model).</summary>
public interface IAgentTerminalOpener
{
    void StartAgent(string worktreeId, AgentType agentType, string launchCommand);

    /// <summary>
    /// Runs the agent command in the project's own folder, which has no worktree record.
    /// Only the PR traffic start uses it, when the PR's branch is checked out there.
    /// </summary>
    void StartAgentInProject(string projectId, AgentType agentType, string launchCommand) =>
        throw new NotSupportedException("프로젝트 폴더에서는 에이전트를 시작할 수 없습니다.");

    /// <summary>
    /// True when a terminal is already open or still running in this folder. A workspace folder has one live
    /// terminal, so starting there would only bring that terminal forward and the new agent would never run.
    /// The PR traffic start asks first and says so instead.
    /// </summary>
    Task<bool> IsFolderBusyAsync(string folderPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

/// <summary>
/// Starts an agent for an issue or PR/MR shown on a plugin card. This is the part that changes the system
/// (git fetch, worktree, terminal, agent), so it lives in Pylon and is only reachable after the user confirmed
/// a preview. A plugin can only name an item; everything else is resolved and checked here.
/// </summary>
public interface IAgentStartService
{
    IAgentTerminalOpener? TerminalOpener { get; set; }
    Task<AgentStartPlan> PrepareAsync(AgentStartItem item, CancellationToken cancellationToken = default);
    Task<AgentStartResult> StartAsync(
        AgentStartPlan plan,
        AgentType agent,
        string contextMarkdown,
        AgentStartWorkSelection? workSelection = null,
        CancellationToken cancellationToken = default);
}

public sealed partial class AgentStartService : IAgentStartService
{
    private readonly IWorkspaceStateService _workspace;
    private readonly IGitService _git;
    private readonly Func<AgentType, bool> _isAgentInstalled;
    private readonly string _contextRoot;
    private readonly string? _worksRoot;

    public IAgentTerminalOpener? TerminalOpener { get; set; }

    public AgentStartService(
        IWorkspaceStateService workspace,
        IGitService git,
        Func<AgentType, bool>? isAgentInstalled = null,
        string? contextRoot = null,
        string? worksRoot = null)
    {
        _worksRoot = worksRoot;
        _workspace = workspace;
        _git = git;
        _isAgentInstalled = isAgentInstalled ?? DefaultIsAgentInstalled;
        _contextRoot = contextRoot ?? Path.Combine(PylonPaths.UserRootDirectory, "start-contexts");
    }

    public async Task<AgentStartPlan> PrepareAsync(AgentStartItem item, CancellationToken cancellationToken = default)
    {
        if (IsPrBranchFix(item))
        {
            // A CI fix for my own PR has to land on the PR's branch. See AgentStartService.PrBranch.cs.
            return await PreparePrBranchAsync(item, cancellationToken);
        }

        var isPr = item.Kind == AgentStartKind.PullRequest;
        var prefix = item.IsGitLab ? "mr" : "pr";
        var branch = isPr
            ? $"review/{prefix}-{item.Number}"
            : $"issue-{item.Number}" + (AgentStartContext.BranchSlug(item.Title) is { Length: > 0 } slug ? "-" + slug : string.Empty);
        var worktreeName = isPr ? $"{prefix}-{item.Number}" : $"issue-{item.Number}";
        var refspec = isPr
            ? (item.IsGitLab
                ? $"+merge-requests/{item.Number}/head:refs/pylon/mr/{item.Number}"
                : $"+pull/{item.Number}/head:refs/pylon/pr/{item.Number}")
            : null;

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
        string? block = null;
        if (project is null)
        {
            block = $"등록된 작업공간 중에 {item.Repo}({item.HostName})를 가리키는 프로젝트가 없습니다. 먼저 그 레포를 작업공간으로 추가해 주세요.";
        }
        else if (agents.Count == 0)
        {
            block = "claude 또는 codex가 설치되어 있지 않습니다.";
        }

        var baseRef = isPr ? (item.IsGitLab ? $"refs/pylon/mr/{item.Number}" : $"refs/pylon/pr/{item.Number}") : (project?.DefaultBranch ?? "main");
        var existing = project is null
            ? null
            : _workspace.GetAllWorktrees().FirstOrDefault(w =>
                w.ProjectId == project.Id && string.Equals(w.BranchName, branch, StringComparison.OrdinalIgnoreCase));
        var pathPreview = existing?.Path ?? (project is null ? string.Empty : TargetPath(project, worktreeName));

        var warnings = new List<string>();
        if (isPr && item.FromFork)
        {
            warnings.Add("포크에서 올라온 코드입니다. 에이전트가 빌드나 테스트를 실행하면 작성자의 코드가 이 PC에서 실행됩니다. 안내문에 \"실행 전에 확인을 받으라\"는 지침을 넣어 두었습니다.");
        }

        if (existing is not null)
        {
            warnings.Add("같은 브랜치의 워크트리가 이미 있어 새로 만들지 않고 그 워크트리에서 에이전트를 시작합니다.");
        }

        if (isPr && item.Draft)
        {
            warnings.Add("초안(Draft) 상태입니다.");
        }

        var context = project is null
            ? string.Empty
            : AgentStartContext.Build(item, project, branch, pathPreview, baseRef, existing is not null);

        var availableWorks = _workspace.GetWorks()
            .Where(w => w.Status != WorkStatus.Completed)
            .ToList();
        var existingWorkId = string.IsNullOrWhiteSpace(existing?.WorkId) ? null : existing.WorkId;

        return new AgentStartPlan(
            item, project, remote, branch, worktreeName, refspec, baseRef, existing?.Id, pathPreview, context, warnings, agents, block,
            availableWorks, existingWorkId, _worksRoot);
    }

    public async Task<AgentStartResult> StartAsync(
        AgentStartPlan plan,
        AgentType agent,
        string contextMarkdown,
        AgentStartWorkSelection? workSelection = null,
        CancellationToken cancellationToken = default)
    {
        if (!plan.CanStart || plan.Project is not { } project)
        {
            return new AgentStartResult(false, plan.BlockReason ?? "시작할 수 없는 상태입니다.");
        }

        if (!plan.Agents.Contains(agent))
        {
            return new AgentStartResult(false, "선택한 에이전트를 사용할 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(contextMarkdown) || contextMarkdown.Length > AgentStartContext.MaxContextChars)
        {
            return new AgentStartResult(false, $"안내문은 1자 이상 {AgentStartContext.MaxContextChars:N0}자 이하여야 합니다.");
        }

        if (TerminalOpener is null)
        {
            return new AgentStartResult(false, "터미널을 열 수 없는 상태입니다.");
        }

        if (plan.OnPrBranch)
        {
            return await StartOnPrBranchAsync(plan, project, agent, contextMarkdown, workSelection, cancellationToken);
        }

        // The briefing file lives outside the repository so it never shows up in the worktree's git status.
        var contextPath = ContextFilePath(plan.Item);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(contextPath)!);
            await File.WriteAllTextAsync(contextPath, contextMarkdown, cancellationToken);
        }
        catch (Exception ex)
        {
            return new AgentStartResult(false, $"안내문을 저장하지 못했습니다: {ex.Message}");
        }

        var launch = AgentStartContext.BuildLaunchCommand(agent, contextPath);
        if (launch is null)
        {
            DeleteQuietly(contextPath);
            return new AgentStartResult(false, "에이전트 시작 명령을 만들 수 없습니다.");
        }

        var note = string.Empty;
        var worktree = plan.ExistingWorktreeId is null ? null : _workspace.GetWorktree(plan.ExistingWorktreeId);
        WorkModel? attachedWork = worktree is not null && !string.IsNullOrWhiteSpace(worktree.WorkId)
            ? _workspace.GetWork(worktree.WorkId)
            : null;
        var created = false;
        if (worktree is null)
        {
            string baseBranch;
            if (plan.FetchRefspec is not null)
            {
                // PR/MR: bring the head into a private ref. Fetch only adds objects; the user's checkout stays as it is.
                var fetch = await _git.FetchRefAsync(project.RootPath, plan.RemoteName!, plan.FetchRefspec, cancellationToken);
                if (!fetch.Succeeded)
                {
                    DeleteQuietly(contextPath);
                    return new AgentStartResult(false, $"{plan.Item.KindLabel} 소스를 가져오지 못했습니다. {fetch.Message}");
                }

                baseBranch = plan.BaseRef;
            }
            else
            {
                var fetch = await _git.FetchRefAsync(project.RootPath, plan.RemoteName!, project.DefaultBranch, cancellationToken);
                baseBranch = fetch.Succeeded ? $"{plan.RemoteName}/{project.DefaultBranch}" : project.DefaultBranch;
                if (!fetch.Succeeded)
                {
                    note = " (원격 최신 상태를 가져오지 못해 로컬 기본 브랜치에서 만들었습니다)";
                }
            }

            attachedWork = ResolveOrCreateWork(plan, project, workSelection);
            var targetPath = attachedWork is null
                ? plan.TargetPathPreview
                : TargetPath(project, plan.WorktreeName, attachedWork.EffectiveFolderName);

            // The new checkout may contain someone else's .pylon/setup.ps1. This path does not run it.
            var (wt, git) = await _workspace.CreateGitWorktreeAsync(
                project.Id,
                plan.WorktreeName,
                plan.BranchName,
                createNewBranch: true,
                baseBranch,
                targetPath: targetPath,
                purpose: $"{plan.Item.KindLabel} #{plan.Item.Number} {plan.Item.Title}".Trim(),
                workId: attachedWork?.Id,
                cancellationToken);

            if (wt is null)
            {
                DeleteQuietly(contextPath);
                return new AgentStartResult(false, git.Message);
            }

            worktree = wt;
            created = true;
        }

        try
        {
            TerminalOpener.StartAgent(worktree.Id, agent, launch);
        }
        catch (Exception ex)
        {
            if (created)
            {
                await RollbackAsync(project, worktree);
            }

            DeleteQuietly(contextPath);
            return new AgentStartResult(false, $"에이전트를 시작하지 못했습니다: {ex.Message}");
        }

        var workNote = attachedWork is not null ? $" (Work: {attachedWork.Title})" : string.Empty;
        return new AgentStartResult(
            true,
            $"{plan.Item.KindLabel} #{plan.Item.Number}: {AgentTypeMetadata.ToBadgeText(agent)}를 '{worktree.Name}' 워크트리에서 시작했습니다.{workNote}{note}",
            worktree,
            attachedWork);
    }

    private WorkModel? ResolveOrCreateWork(AgentStartPlan plan, ProjectModel project, AgentStartWorkSelection? selection)
    {
        if (selection is null)
        {
            return null;
        }

        if (selection.CreateNew)
        {
            var title = string.IsNullOrWhiteSpace(selection.NewWorkTitle)
                ? $"{plan.Item.KindLabel} #{plan.Item.Number} {plan.Item.Title}".Trim()
                : selection.NewWorkTitle.Trim();
            return _workspace.AddWork(new WorkCreateRequest(
                title,
                Summary: plan.Item.Url,
                Status: WorkStatus.InProgress,
                RelatedProjectIds: [project.Id]));
        }

        if (!string.IsNullOrWhiteSpace(selection.WorkId))
        {
            var existing = _workspace.GetWork(selection.WorkId);
            if (existing is not null && existing.Status != WorkStatus.Completed)
            {
                return existing;
            }
        }

        return null;
    }

    private string TargetPath(ProjectModel project, string worktreeName, string? workFolderName = null)
        => PylonPaths.BuildDefaultWorktreePath(workFolderName, project.Name, worktreeName, _worksRoot);

    public string ContextFilePath(AgentStartItem item)
    {
        var kind = item.Kind == AgentStartKind.PullRequest ? (item.IsGitLab ? "mr" : "pr") : "issue";
        var repo = PylonPaths.BuildSafeAsciiSegment(item.Repo, "repo");
        return Path.Combine(_contextRoot, PylonPaths.BuildSafeAsciiSegment(item.PluginId, "plugin"), $"{kind}-{repo}-{item.Number}.md");
    }

    private async Task RollbackAsync(ProjectModel project, WorktreeModel worktree)
    {
        try
        {
            await _git.RemoveWorktreeAsync(project.RootPath, worktree.Path, force: true);
            _workspace.DeleteWorktree(worktree.Id);
        }
        catch
        {
            // Best effort: a leftover worktree is visible in the sidebar and can be removed there.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    private static bool DefaultIsAgentInstalled(AgentType agent)
    {
        var exe = agent switch { AgentType.Claude => "claude.exe", AgentType.Codex => "codex.exe", _ => null };
        if (exe is null)
        {
            return false;
        }

        EnvironmentPath.Refresh();
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim('"'), exe)))
                {
                    return true;
                }
            }
            catch
            {
                // Malformed PATH entry.
            }
        }

        return false;
    }
}
