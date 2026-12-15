using System.Diagnostics;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.WorktreeHygiene;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public class WorktreeHygieneTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-14T12:00:00Z");

    [Fact]
    public void Grades_follow_the_facts_and_the_default_answer_is_no()
    {
        var safe = Sample(uncommitted: 0, unpushed: 0, merged: true, mergeKnown: true);
        var safeVerdict = WorktreeHygieneRules.Decide(safe);
        Assert.Equal(WorktreeHygieneGrades.Safe, safeVerdict.Grade);
        Assert.Equal(WorktreeHygieneActions.Remove, safeVerdict.Action);
        Assert.Empty(safeVerdict.Reasons);
        var prompt = WorktreeHygieneRules.BuildPrompt(safe, safeVerdict);
        Assert.False(prompt.DefaultIsYes);
        Assert.Contains("아니오", prompt.Message);

        AssertBlocked(Sample(isMain: true), WorktreeHygieneReasons.Main);
        AssertBlocked(Sample(repositoryPath: "/repo", worktreePath: "/repo"), WorktreeHygieneReasons.Main);
        AssertBlocked(Sample(isOpen: true), WorktreeHygieneReasons.Open);
        AssertBlocked(Sample(isRunning: true), WorktreeHygieneReasons.Running);
        AssertBlocked(Sample(locked: true), WorktreeHygieneReasons.Locked);
        AssertBlocked(Sample(uncommitted: 3), WorktreeHygieneReasons.Dirty);
        AssertBlocked(Sample(uncommitted: null), WorktreeHygieneReasons.UnknownStatus);

        var unpushed = WorktreeHygieneRules.Decide(Sample(unpushed: 2, merged: false));
        Assert.Equal(WorktreeHygieneGrades.Caution, unpushed.Grade);
        Assert.Equal(WorktreeHygieneActions.None, unpushed.Action);
        Assert.Contains(WorktreeHygieneReasons.Unpushed, unpushed.Reasons);
        Assert.Contains(WorktreeHygieneReasons.Unmerged, unpushed.Reasons);

        var unknown = WorktreeHygieneRules.Decide(Sample(unpushed: null, mergeKnown: false, merged: false, baseBranch: null));
        Assert.Equal(WorktreeHygieneActions.None, unknown.Action);
        Assert.Contains(WorktreeHygieneReasons.UnknownBase, unknown.Reasons);

        var missing = WorktreeHygieneRules.Decide(Sample(folderExists: false, unpushed: 1, merged: false));
        Assert.Equal(WorktreeHygieneGrades.Caution, missing.Grade);
        Assert.Equal(WorktreeHygieneActions.Prune, missing.Action);
        Assert.Contains(WorktreeHygieneReasons.Missing, missing.Reasons);
        Assert.False(WorktreeHygieneRules.MayDeleteBranch(Sample(folderExists: false, unpushed: 1, merged: false)));
        Assert.True(WorktreeHygieneRules.MayDeleteBranch(safe with { BranchRef = "refs/heads/feature" }));
        Assert.False(WorktreeHygieneRules.MayDeleteBranch(safe with { Branch = "main", BranchRef = "refs/heads/main" }));
    }

    [Fact]
    public void An_id_is_a_hash_not_a_path_and_a_path_shaped_id_is_rejected()
    {
        var home = "/home/SECRETUSER/repo";
        var id = WorktreeHygieneRules.IdFor(home);
        Assert.Equal(id, WorktreeHygieneRules.IdFor(home));
        Assert.NotEqual(id, WorktreeHygieneRules.IdFor(home + "-other"));
        Assert.True(WorktreeHygieneRules.IsId(id));
        Assert.DoesNotContain("SECRETUSER", id, StringComparison.Ordinal);
        Assert.False(WorktreeHygieneRules.IsId(home));
        Assert.False(WorktreeHygieneRules.IsId("../etc/passwd"));
        Assert.False(WorktreeHygieneRules.IsId("wt-abcd1234"));
    }

    [Fact]
    public void Summary_rejects_paths_and_credential_fields_and_keeps_a_branch_named_token()
    {
        var summary = WorktreeHygieneSchema.Build(
            [Sample(branch: "rotate-token", projectName: "/home/SECRETUSER/pylon")],
            Noon);
        Assert.Equal("pylon", summary.Worktrees[0].ProjectName);
        Assert.Equal("rotate-token", summary.Worktrees[0].Branch);
        var json = WorktreeHygieneSchema.Serialize(summary);
        Assert.True(WorktreeHygieneSchema.TryValidate(json, out var error), error);
        Assert.DoesNotContain("SECRETUSER", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"path\"", json, StringComparison.Ordinal);
        Assert.Contains("rotate-token", json, StringComparison.Ordinal);

        Assert.False(WorktreeHygieneSchema.TryValidate(
            json.Replace("\"version\": 1,", "\"version\": 1, \"accessToken\": \"secret\",", StringComparison.Ordinal),
            out _));
        Assert.False(WorktreeHygieneSchema.TryValidate(
            json.Replace("\"branch\": \"rotate-token\",", "\"branch\": \"rotate-token\", \"path\": \"/home/SECRETUSER\",", StringComparison.Ordinal),
            out _));
        Assert.False(WorktreeHygieneSchema.TryValidate(
            json.Replace("\"grade\": \"safe\"", "\"grade\": \"safe-ish\"", StringComparison.Ordinal),
            out _));
    }

    [Fact]
    public void Truncation_keeps_a_deletable_worktree_ahead_of_blocked_ones()
    {
        var rows = new List<WorktreeHygieneSnapshot>();
        for (var i = 0; i < WorktreeHygieneSchema.MaxWorktrees; i++)
        {
            rows.Add(Sample(branch: "blocked-" + i, worktreePath: "/repo/blocked-" + i, uncommitted: 1));
        }

        rows.Add(Sample(branch: "keep-me", worktreePath: "/repo/keep"));
        var summary = WorktreeHygieneSchema.Build(rows, Noon);
        Assert.True(summary.Truncated);
        Assert.Equal(WorktreeHygieneSchema.MaxWorktrees, summary.Worktrees.Count);
        Assert.Equal("keep-me", summary.Worktrees[0].Branch);
        Assert.Equal(WorktreeHygieneActions.Remove, summary.Worktrees[0].Action);
        Assert.True(WorktreeHygieneSchema.TryValidate(WorktreeHygieneSchema.Serialize(summary), out var error), error);
    }

    [Fact]
    public void Open_and_running_areas_come_from_tabs_agents_and_daemon_sessions()
    {
        var root = "/work/pylon";
        var feature = "/work/pylon-feature";
        var projects = new[]
        {
            new ProjectModel("proj-1", "pylon", root, "main", "", true, RunStatus: WorktreeRunStatus.Running)
        };
        var worktrees = new[]
        {
            new WorktreeModel("wt-feature", "proj-1", "work-1", "feature", "feature", feature, "", "", WorkStatus.InProgress, 0, 0, true, RunStatus: WorktreeRunStatus.Waiting)
        };
        var areas = new[] { new WorktreeHygieneArea("proj-1", "wt-feature", true) };
        var sessions = new[]
        {
            new DaemonSessionInfo("s", feature, true, "pwsh", 1, Noon, "Claude")
        };

        var usage = WorktreeHygieneUsage.Capture(projects, worktrees, areas, "proj-1", null, "wt-feature", sessions);
        Assert.True(usage.IsOpen(feature));
        Assert.True(usage.IsRunning(feature));
        Assert.True(usage.IsRunning(root));
        Assert.False(usage.IsOpen("/work/somewhere-else"));
    }

    [Fact]
    public async Task Real_repos_classify_dirty_unpushed_merged_unmerged_main_in_use_and_missing()
    {
        using var repo = new TempRepo();
        var merged = repo.AddWorktree("merged", "merged-branch");
        repo.CommitIn(merged, "shipped.txt", "shipped");
        repo.Git("merge", "merged-branch");

        var unmerged = repo.AddWorktree("unmerged", "unmerged-branch");
        repo.CommitIn(unmerged, "wip.txt", "wip");

        var dirty = repo.AddWorktree("dirty", "dirty-branch");
        File.WriteAllText(Path.Combine(dirty, "notes.txt"), "not committed");

        var unpushed = repo.AddWorktree("unpushed", "unpushed-branch");
        repo.CommitIn(unpushed, "one.txt", "one");
        repo.Git("push", "-u", "origin", "unpushed-branch");
        repo.CommitIn(unpushed, "two.txt", "two");

        // Merged into local main, but the branch's own upstream does not have the last commit.
        var mergedUnpushed = repo.AddWorktree("merged-unpushed", "merged-unpushed-branch");
        repo.CommitIn(mergedUnpushed, "lm.txt", "lm");
        repo.Git("push", "-u", "origin", "merged-unpushed-branch");
        repo.CommitIn(mergedUnpushed, "lm2.txt", "lm2");
        repo.Git("merge", "merged-unpushed-branch");

        var missing = repo.AddWorktree("missing", "missing-branch");
        repo.CommitIn(missing, "gone.txt", "gone");
        Directory.Delete(missing, recursive: true);

        var inUse = repo.AddWorktree("inuse", "inuse-branch");
        var usage = WorktreeHygieneUsage.FromPaths([], [inUse]);
        var snapshots = await Scan(repo, usage);

        var main = One(snapshots, "main");
        Assert.True(main.IsMain);
        Assert.Equal(WorktreeHygieneActions.None, WorktreeHygieneRules.Decide(main).Action);
        Assert.Contains(WorktreeHygieneReasons.Main, WorktreeHygieneRules.Decide(main).Reasons);

        var mergedRow = One(snapshots, "merged-branch");
        Assert.True(mergedRow.Merged);
        Assert.Equal(0, mergedRow.UnpushedCount);
        Assert.Equal(0, mergedRow.UncommittedCount);
        Assert.Equal(WorktreeHygieneActions.Remove, WorktreeHygieneRules.Decide(mergedRow).Action);
        Assert.Equal(WorktreeHygieneGrades.Safe, WorktreeHygieneRules.Decide(mergedRow).Grade);

        var unmergedRow = One(snapshots, "unmerged-branch");
        Assert.False(unmergedRow.Merged);
        Assert.True(unmergedRow.UnpushedCount > 0);
        Assert.Equal(WorktreeHygieneActions.None, WorktreeHygieneRules.Decide(unmergedRow).Action);
        Assert.Contains(WorktreeHygieneReasons.Unmerged, WorktreeHygieneRules.Decide(unmergedRow).Reasons);

        var dirtyRow = One(snapshots, "dirty-branch");
        Assert.True(dirtyRow.UncommittedCount > 0);
        Assert.Equal(WorktreeHygieneGrades.Blocked, WorktreeHygieneRules.Decide(dirtyRow).Grade);
        Assert.Contains(WorktreeHygieneReasons.Dirty, WorktreeHygieneRules.Decide(dirtyRow).Reasons);

        var unpushedRow = One(snapshots, "unpushed-branch");
        Assert.True(unpushedRow.UnpushedCount > 0);
        Assert.Equal(WorktreeHygieneActions.None, WorktreeHygieneRules.Decide(unpushedRow).Action);
        Assert.Contains(WorktreeHygieneReasons.Unpushed, WorktreeHygieneRules.Decide(unpushedRow).Reasons);

        var mergedUnpushedRow = One(snapshots, "merged-unpushed-branch");
        Assert.True(mergedUnpushedRow.Merged);
        Assert.True(mergedUnpushedRow.UnpushedCount > 0);
        Assert.Equal(WorktreeHygieneActions.None, WorktreeHygieneRules.Decide(mergedUnpushedRow).Action);
        Assert.Contains(WorktreeHygieneReasons.Unpushed, WorktreeHygieneRules.Decide(mergedUnpushedRow).Reasons);

        var missingRow = One(snapshots, "missing-branch");
        Assert.False(missingRow.FolderExists);
        var missingVerdict = WorktreeHygieneRules.Decide(missingRow);
        Assert.Equal(WorktreeHygieneActions.Prune, missingVerdict.Action);
        Assert.Contains(WorktreeHygieneReasons.Missing, missingVerdict.Reasons);
        Assert.False(WorktreeHygieneRules.MayDeleteBranch(missingRow));

        var inUseRow = One(snapshots, "inuse-branch");
        Assert.True(inUseRow.IsRunning);
        Assert.Equal(WorktreeHygieneActions.None, WorktreeHygieneRules.Decide(inUseRow).Action);
        Assert.Contains(WorktreeHygieneReasons.Running, WorktreeHygieneRules.Decide(inUseRow).Reasons);

        var json = WorktreeHygieneSchema.Serialize(WorktreeHygieneSchema.Build(snapshots, Noon));
        Assert.True(WorktreeHygieneSchema.TryValidate(json, out var error), error);
        Assert.DoesNotContain("SECRETUSER", json, StringComparison.Ordinal);
        Assert.DoesNotContain(repo.Root, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publishing_writes_the_same_validated_summary_for_the_core_and_the_plugin()
    {
        using var repo = new TempRepo();
        repo.AddWorktree("extra", "extra-branch");
        var state = Path.Combine(repo.Root + "-state", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        repo.Track(Path.GetDirectoryName(state)!);
        var snapshots = await Scan(repo);
        Assert.True(await WorktreeHygieneStore.TryPublishAsync(
            state,
            [new WorktreeHygieneProject("proj-test", "pylon", repo.Root)],
            [],
            WorktreeHygieneUsage.None,
            Noon));

        var coreCopy = File.ReadAllText(WorktreeHygienePaths.AuthoritativeSummary(state));
        var pluginCopy = File.ReadAllText(WorktreeHygienePaths.PluginSummary(state));
        Assert.Equal(coreCopy, pluginCopy);
        Assert.True(WorktreeHygieneSchema.TryValidate(pluginCopy, out var error), error);
        Assert.DoesNotContain("SECRETUSER", pluginCopy, StringComparison.Ordinal);
        var cache = File.ReadAllText(WorktreeHygienePaths.SizeCache(state));
        Assert.DoesNotContain("SECRETUSER", cache, StringComparison.Ordinal);
        Assert.DoesNotContain(repo.Root, cache, StringComparison.Ordinal);
        var reloaded = WorktreeHygieneSizeCache.Load(WorktreeHygienePaths.SizeCache(state));
        Assert.True(reloaded.TryGetFresh(snapshots[0].Id, Noon.AddHours(1), out var cachedBytes, out var measuredAt));
        Assert.True(cachedBytes > 0);
        Assert.Equal(Noon, measuredAt);
    }

    [Fact]
    public async Task Disk_usage_is_cached_for_a_day_and_does_not_follow_symlinks()
    {
        using var repo = new TempRepo();
        var linked = repo.AddWorktree("linked", "linked-branch");
        var outside = repo.Root + "-outside";
        Directory.CreateDirectory(outside);
        repo.Track(outside);
        File.WriteAllBytes(Path.Combine(outside, "big.bin"), new byte[80_000]);
        File.CreateSymbolicLink(Path.Combine(linked, "big.link"), Path.Combine(outside, "big.bin"));

        var cache = new WorktreeHygieneSizeCache();
        var first = await Scan(repo, cache: cache, now: Noon);
        var row = One(first, "linked-branch");
        Assert.NotNull(row.SizeBytes);
        Assert.True(row.SizeBytes < 40_000, "size was " + row.SizeBytes);

        File.WriteAllBytes(Path.Combine(linked, "added.bin"), new byte[100_000]);
        var cached = await Scan(repo, cache: cache, now: Noon.AddHours(1));
        Assert.Equal(row.SizeBytes, One(cached, "linked-branch").SizeBytes);
        Assert.Equal(row.SizeMeasuredAt, One(cached, "linked-branch").SizeMeasuredAt);

        var fresh = await Scan(repo, cache: cache, now: Noon.AddHours(25));
        Assert.True(One(fresh, "linked-branch").SizeBytes > row.SizeBytes);
    }

    [Fact]
    public async Task Deletion_asks_first_refuses_protected_worktrees_and_rechecks_git()
    {
        using var repo = new TempRepo();
        var safe = repo.AddWorktree("safe", "safe-branch");
        var dirty = repo.AddWorktree("dirty", "dirty-branch");
        File.WriteAllText(Path.Combine(dirty, "dirty.txt"), "x");
        var unpushed = repo.AddWorktree("unpushed", "unpushed-branch");
        repo.CommitIn(unpushed, "only.txt", "only");
        var missing = repo.AddWorktree("missing", "missing-branch");
        repo.CommitIn(missing, "gone.txt", "gone");
        Directory.Delete(missing, recursive: true);

        var prompts = new List<WorktreeHygienePrompt>();
        bool? Answer(WorktreeHygienePrompt prompt)
        {
            prompts.Add(prompt);
            return false;
        }

        var safeId = One(await Scan(repo), "safe-branch").Id;
        var cancelled = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), safeId, Answer);
        Assert.Equal(WorktreeHygieneRemovalKind.Cancelled, cancelled.Kind);
        Assert.False(prompts[0].DefaultIsYes);
        Assert.True(Directory.Exists(safe));
        Assert.Contains("safe-branch", repo.Branches());

        prompts.Clear();
        var dirtyId = One(await Scan(repo), "dirty-branch").Id;
        var dirtyResult = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), dirtyId, Answer);
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, dirtyResult.Kind);
        Assert.Empty(prompts);
        Assert.True(File.Exists(Path.Combine(dirty, "dirty.txt")));

        var unpushedId = One(await Scan(repo), "unpushed-branch").Id;
        var unpushedResult = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), unpushedId, _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, unpushedResult.Kind);
        Assert.True(Directory.Exists(unpushed));

        var mainId = One(await Scan(repo), "main").Id;
        var mainResult = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), mainId, _ => throw new InvalidOperationException("main must not ask"));
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, mainResult.Kind);
        Assert.True(File.Exists(Path.Combine(repo.Root, "README")));

        var running = false;
        var inUse = await WorktreeHygieneRemoval.TryRemoveAsync(
            Catalog(repo, () => running ? WorktreeHygieneUsage.FromPaths([], [safe]) : WorktreeHygieneUsage.None),
            safeId,
            _ =>
            {
                running = true;
                return true;
            });
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, inUse.Kind);
        Assert.True(Directory.Exists(safe));

        var becameDirty = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), safeId, _ =>
        {
            File.WriteAllText(Path.Combine(safe, "surprise.txt"), "x");
            return true;
        });
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, becameDirty.Kind);
        Assert.True(File.Exists(Path.Combine(safe, "surprise.txt")));
        File.Delete(Path.Combine(safe, "surprise.txt"));

        var lie = One(await Scan(repo), "dirty-branch") with
        {
            UncommittedCount = 0,
            UnpushedCount = 0,
            Merged = true,
            MergeKnown = true,
            BaseBranch = "main",
            IsMain = false,
            IsOpen = false,
            IsRunning = false,
            Locked = false,
            FolderExists = true
        };
        var lied = await WorktreeHygieneRemoval.TryRemoveAsync(
            new WorktreeHygieneCatalog(_ => Task.FromResult<IReadOnlyList<WorktreeHygieneSnapshot>>([lie])),
            lie.Id,
            _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, lied.Kind);
        Assert.True(File.Exists(Path.Combine(dirty, "dirty.txt")));

        var missingRow = One(await Scan(repo), "missing-branch");
        var pruned = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo), missingRow.Id, _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Removed, pruned.Kind);
        Assert.False(pruned.BranchDeleted);
        Assert.Contains("missing-branch", repo.Branches());
        Assert.DoesNotContain(missing, repo.WorktreePaths(), StringComparer.Ordinal);

        var removed = await WorktreeHygieneRemoval.TryRemoveAsync(
            Catalog(repo, links: [new WorktreeHygieneLink("wt-safe", safe)]),
            safeId,
            prompt =>
            {
                Assert.False(prompt.DefaultIsYes);
                return true;
            });
        Assert.Equal(WorktreeHygieneRemovalKind.Removed, removed.Kind);
        Assert.True(removed.BranchDeleted);
        Assert.Equal("wt-safe", removed.RegisteredWorktreeId);
        Assert.False(Directory.Exists(safe));
        Assert.DoesNotContain("safe-branch", repo.Branches());
    }

    [Fact]
    public async Task A_worktree_git_no_longer_lists_is_found_and_its_leftover_folder_is_deleted_after_asking()
    {
        using var repo = new TempRepo();
        var ghost = repo.AddWorktree("ghost", "ghost-branch");
        repo.Git("worktree", "remove", "--force", ghost);
        // What a forced removal can leave behind: the folder again, with files git knows nothing about.
        Directory.CreateDirectory(Path.Combine(ghost, "bin"));
        var leftover = Path.Combine(ghost, "bin", "leftover.dll");
        File.WriteAllBytes(leftover, new byte[2048]);
        File.SetAttributes(leftover, FileAttributes.ReadOnly);
        var links = new[]
        {
            new WorktreeHygieneLink("wt-ghost", ghost, "proj-test", "ghost-branch"),
            new WorktreeHygieneLink("wt-elsewhere", repo.Root + "-elsewhere", "proj-other", "elsewhere-branch")
        };

        var snapshots = (await WorktreeHygieneScanner.ScanAsync(
            [new WorktreeHygieneProject("proj-test", "pylon", repo.Root)],
            links, WorktreeHygieneUsage.None, new WorktreeHygieneSizeCache(), Noon))!;
        Assert.DoesNotContain(snapshots, snapshot => snapshot.Branch == "elsewhere-branch");
        var row = One(snapshots, "ghost-branch");
        Assert.True(row.Unlisted);
        Assert.Equal("wt-ghost", row.RegisteredWorktreeId);
        Assert.Equal(2048, row.SizeBytes);
        var verdict = WorktreeHygieneRules.Decide(row);
        Assert.Equal(WorktreeHygieneActions.Prune, verdict.Action);
        Assert.Equal(WorktreeHygieneGrades.Caution, verdict.Grade);
        Assert.Equal([WorktreeHygieneReasons.Unlisted], verdict.Reasons);
        var json = WorktreeHygieneSchema.Serialize(WorktreeHygieneSchema.Build(snapshots, Noon));
        Assert.True(WorktreeHygieneSchema.TryValidate(json, out var error), error);

        // In use: refused without asking.
        var open = WorktreeHygieneUsage.FromPaths([ghost], []);
        var asked = 0;
        var refused = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo, () => open, links), row.Id, _ => { asked++; return true; });
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, refused.Kind);
        Assert.Equal(0, asked);

        // No: nothing is touched.
        WorktreeHygienePrompt? prompt = null;
        var cancelled = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo, links: links), row.Id, p => { prompt = p; return false; });
        Assert.Equal(WorktreeHygieneRemovalKind.Cancelled, cancelled.Kind);
        Assert.Contains("Git 워크트리 목록에 없고", prompt!.Message);
        Assert.Contains("되돌릴 수 없습니다", prompt.Message);
        Assert.True(File.Exists(leftover));

        // A folder someone turned into its own repository is not a leftover.
        Directory.CreateDirectory(Path.Combine(ghost, ".git"));
        var ownRepo = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo, links: links), row.Id, _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Refused, ownRepo.Kind);
        Assert.True(File.Exists(leftover));
        Directory.Delete(Path.Combine(ghost, ".git"));

        // Yes: the folder goes, the caller is told which Pylon entry to forget, the branch stays.
        var removed = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo, links: links), row.Id, _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Removed, removed.Kind);
        Assert.Equal("wt-ghost", removed.RegisteredWorktreeId);
        Assert.False(removed.BranchDeleted);
        Assert.False(Directory.Exists(ghost));
        Assert.True(File.Exists(Path.Combine(repo.Root, ".git", "refs", "heads", "ghost-branch")));

        // Folder already gone: only the entry is left to forget.
        var gone = One((await WorktreeHygieneScanner.ScanAsync(
            [new WorktreeHygieneProject("proj-test", "pylon", repo.Root)],
            links, WorktreeHygieneUsage.None, new WorktreeHygieneSizeCache(), Noon))!, "ghost-branch");
        Assert.False(gone.FolderExists);
        Assert.Equal(WorktreeHygieneActions.Prune, WorktreeHygieneRules.Decide(gone).Action);
        var forgotten = await WorktreeHygieneRemoval.TryRemoveAsync(Catalog(repo, links: links), gone.Id, _ => true);
        Assert.Equal(WorktreeHygieneRemovalKind.Removed, forgotten.Kind);
        Assert.Equal("wt-ghost", forgotten.RegisteredWorktreeId);
    }

    [Fact]
    public async Task A_path_sent_as_an_id_never_reaches_deletion()
    {
        var called = false;
        WorktreeHygieneNavigation.Remove = _ =>
        {
            called = true;
            return Task.FromResult(new WorktreeHygieneRemovalResult(WorktreeHygieneRemovalKind.Removed, "no"));
        };
        try
        {
            var result = await WorktreeHygieneNavigation.RemoveAsync("/home/SECRETUSER/repo");
            Assert.Equal(WorktreeHygieneRemovalKind.Refused, result.Kind);
            Assert.False(called);
            Assert.Equal(WorktreeHygieneRemovalKind.Refused, (await WorktreeHygieneNavigation.RemoveAsync("wt-abcd1234")).Kind);
        }
        finally
        {
            WorktreeHygieneNavigation.Remove = null;
        }
    }

    [Fact]
    public async Task A_clicked_row_opens_the_listed_folder_it_names_and_nothing_else()
    {
        var root = Directory.CreateTempSubdirectory("pylon-hygiene-open-").FullName;
        var git = new GitService();
        var state = new WorkspaceStateService(git, seedData: null);
        var project = await state.RegisterLocalProjectAsync(Directory.CreateDirectory(Path.Combine(root, "repo")).FullName, activeWorkId: null);
        var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "fix", "fix/a",
            Path: Directory.CreateDirectory(Path.Combine(root, "fix")).FullName));
        var gone = state.AddWorktree(new WorktreeCreateRequest(project.Id, "gone", "fix/b", Path: Path.Combine(root, "gone")));
        var dispatcher = new ImmediateUiDispatcher();
        var api = new FakeLocalApiInfo();
        var shell = new MainShellViewModel(
            state, api, dispatcher,
            new LeftSidebarViewModel(state, new FakeFolderPickerService()),
            new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, new MarkdownRenderService(), api),
            new RightInspectorViewModel(state, git, new FileSystemService(), new DiffService()));
        WorktreeHygieneNavigation.Open = shell.OpenWorktreeFromHygieneCard;
        try
        {
            await shell.ApplyScopeAsync(WorkScopeOption.All);

            Assert.True(WorktreeHygieneNavigation.TryOpen(WorktreeHygieneRules.IdFor(worktree.Path), out var error), error);
            Assert.Equal(worktree.Id, shell.Sidebar.SelectedWorktreeId);

            Assert.True(WorktreeHygieneNavigation.TryOpen(WorktreeHygieneRules.IdFor(project.RootPath), out error), error);
            Assert.Equal(project.Id, shell.Sidebar.SelectedProjectId);

            // A folder that is gone, one Pylon does not list, and a path instead of an id: told, and nothing moves.
            foreach (var bad in new[] { WorktreeHygieneRules.IdFor(gone.Path), WorktreeHygieneRules.IdFor(root), worktree.Path, "", null })
            {
                Assert.False(WorktreeHygieneNavigation.TryOpen(bad, out error));
                Assert.False(string.IsNullOrWhiteSpace(error));
                Assert.Equal(project.Id, shell.Sidebar.SelectedProjectId);
            }
        }
        finally
        {
            WorktreeHygieneNavigation.Open = null;
            shell.Shutdown();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_bundled_plugin_is_a_card_with_no_external_tool()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pylon.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var pluginDir = Path.Combine(dir!.FullName, "plugins", "worktree-hygiene");
        var parsed = PluginManifestParser.ParseFile(pluginDir);
        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(WorktreeHygienePaths.PluginId, parsed.Manifest!.Id);
        Assert.NotNull(parsed.Manifest.Card);
        Assert.Equal("ui/index.html", parsed.Manifest.Card!.Entry);
        Assert.Empty(parsed.Manifest.ToolRequirements);
        Assert.Empty(parsed.Manifest.ConfigFields);
    }

    private static void AssertBlocked(WorktreeHygieneSnapshot snapshot, string reason)
    {
        var verdict = WorktreeHygieneRules.Decide(snapshot);
        Assert.Equal(WorktreeHygieneGrades.Blocked, verdict.Grade);
        Assert.Equal(WorktreeHygieneActions.None, verdict.Action);
        Assert.Contains(reason, verdict.Reasons);
    }

    private static WorktreeHygieneSnapshot Sample(
        string branch = "feature",
        string repositoryPath = "/repo",
        string? worktreePath = null,
        bool isMain = false,
        bool folderExists = true,
        bool locked = false,
        int? uncommitted = 0,
        int? unpushed = 0,
        bool merged = true,
        bool mergeKnown = true,
        string? baseBranch = "main",
        bool isOpen = false,
        bool isRunning = false,
        string projectName = "pylon")
    {
        var path = worktreePath ?? (isMain ? repositoryPath : repositoryPath + "/" + branch);
        return new WorktreeHygieneSnapshot(
            WorktreeHygieneRules.IdFor(path),
            "proj-test",
            projectName,
            repositoryPath,
            path,
            null,
            branch,
            "refs/heads/" + branch,
            new string('a', 40),
            isMain,
            folderExists,
            locked,
            uncommitted,
            unpushed,
            merged,
            mergeKnown,
            baseBranch,
            isOpen,
            isRunning,
            10,
            Noon,
            Noon);
    }

    private static async Task<IReadOnlyList<WorktreeHygieneSnapshot>> Scan(
        TempRepo repo,
        WorktreeHygieneUsage? usage = null,
        WorktreeHygieneSizeCache? cache = null,
        DateTimeOffset? now = null) =>
        (await WorktreeHygieneScanner.ScanAsync(
            [new WorktreeHygieneProject("proj-test", "pylon", repo.Root)],
            [],
            usage ?? WorktreeHygieneUsage.None,
            cache ?? new WorktreeHygieneSizeCache(),
            now ?? Noon))!;

    private static IWorktreeHygieneCatalog Catalog(
        TempRepo repo,
        Func<WorktreeHygieneUsage>? usage = null,
        IReadOnlyList<WorktreeHygieneLink>? links = null) =>
        new WorktreeHygieneCatalog(async _ =>
            (await WorktreeHygieneScanner.ScanAsync(
                [new WorktreeHygieneProject("proj-test", "pylon", repo.Root)],
                links ?? [],
                usage?.Invoke() ?? WorktreeHygieneUsage.None,
                new WorktreeHygieneSizeCache(),
                Noon)) ?? []);

    private static WorktreeHygieneSnapshot One(IReadOnlyList<WorktreeHygieneSnapshot> snapshots, string branch) =>
        Assert.Single(snapshots, snapshot => snapshot.Branch == branch);

    private sealed class TempRepo : IDisposable
    {
        private readonly List<string> _worktrees = [];

        public TempRepo()
        {
            Root = Path.Combine(Path.GetTempPath(), "pylon-hygiene-SECRETUSER-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Git("init", "-b", "main");
            Git("config", "user.email", "hygiene@example.com");
            Git("config", "user.name", "Hygiene Test");
            File.WriteAllText(Path.Combine(Root, "README"), "hello\n");
            Git("add", "README");
            Git("commit", "-m", "init");
            var bare = Root + ".git-remote";
            Git("init", "--bare", bare);
            Git("remote", "add", "origin", bare);
            Git("push", "-u", "origin", "main");
        }

        public string Root { get; }

        public void Track(string path) => _worktrees.Add(path);

        public string AddWorktree(string name, string branch)
        {
            var path = Root + "-" + name;
            Git("worktree", "add", "-b", branch, path);
            _worktrees.Add(path);
            return path;
        }

        public void CommitIn(string worktree, string relative, string contents)
        {
            File.WriteAllText(Path.Combine(worktree, relative), contents + "\n");
            GitAt(worktree, "add", relative);
            GitAt(worktree, "commit", "-m", relative);
        }

        public void Git(params string[] args) => GitAt(Root, args);

        public IReadOnlyList<string> Branches()
        {
            var result = Run(Root, ["branch", "--format=%(refname:short)"]);
            return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToList();
        }

        public IReadOnlyList<string> WorktreePaths()
        {
            var result = Run(Root, ["worktree", "list", "--porcelain"]);
            return result.StdOut.Split('\n').Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
                .Select(line => line["worktree ".Length..].Trim()).ToList();
        }

        public void Dispose()
        {
            foreach (var path in _worktrees)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        Run(Root, ["worktree", "remove", "--", path]);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    // The test may already have removed it, or git refused a dirty tree.
                }
            }

            try
            {
                DeleteTree(Root);
                DeleteTree(Root + ".git-remote");
                foreach (var path in _worktrees)
                {
                    DeleteTree(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A git process can still be letting go of the temp folder.
            }
        }

        // Git writes its objects read-only. On Windows Directory.Delete refuses them until the flag is cleared.
        private static void DeleteTree(string path)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }

        private static void GitAt(string cwd, params string[] args)
        {
            var result = Run(cwd, args);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr} {result.StdOut}");
            }
        }

        private static (int ExitCode, string StdOut, string StdErr) Run(string cwd, IReadOnlyList<string> args)
        {
            var start = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout, stderr);
        }
    }
}
