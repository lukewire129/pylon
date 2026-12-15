using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.AgentStart;
using Pylon.Core.Plugins.Catalog;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Services;

namespace Pylon.Tests;

public class PrTrafficTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-14T12:00:00Z");

    [Fact]
    public void Lights_follow_the_facts_and_the_default_answer_is_no()
    {
        var green = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.Approved, false, "clean", false);
        Assert.Equal(PrTrafficLights.Green, green.Light);
        Assert.Equal(PrTrafficActions.None, green.Action);
        Assert.Empty(green.Reasons);

        var failed = PrTrafficRules.Decide(PrTrafficCi.Failure, PrTrafficReview.Approved, false, "clean", false);
        Assert.Equal(PrTrafficLights.Red, failed.Light);
        Assert.Equal(PrTrafficActions.Fix, failed.Action);
        Assert.Contains(PrTrafficReasons.CiFailed, failed.Reasons);

        var conflict = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.None, true, "dirty", false);
        Assert.Equal(PrTrafficLights.Red, conflict.Light);
        Assert.Contains(PrTrafficReasons.Conflict, conflict.Reasons);

        var changes = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.Changes, false, "clean", false);
        Assert.Equal(PrTrafficLights.Yellow, changes.Light);
        Assert.Equal(PrTrafficActions.None, changes.Action);
        Assert.Contains(PrTrafficReasons.Changes, changes.Reasons);

        var waiting = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.Required, false, "blocked", false);
        Assert.Equal(PrTrafficLights.Yellow, waiting.Light);
        Assert.Contains(PrTrafficReasons.ReviewWait, waiting.Reasons);
        Assert.Contains(PrTrafficReasons.Blocked, waiting.Reasons);

        var pending = PrTrafficRules.Decide(PrTrafficCi.Pending, PrTrafficReview.None, false, "clean", false);
        Assert.Equal(PrTrafficLights.Yellow, pending.Light);
        Assert.Contains(PrTrafficReasons.CiPending, pending.Reasons);

        var draft = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.Approved, false, "clean", true);
        Assert.Equal(PrTrafficLights.Yellow, draft.Light);
        Assert.Contains(PrTrafficReasons.Draft, draft.Reasons);

        var unknown = PrTrafficRules.Decide(PrTrafficCi.Success, PrTrafficReview.Approved, null, null, false);
        Assert.Equal(PrTrafficLights.Yellow, unknown.Light);
        Assert.Contains(PrTrafficReasons.Unknown, unknown.Reasons);

        var behind = PrTrafficRules.Decide(PrTrafficCi.None, PrTrafficReview.None, false, "behind", false);
        Assert.Equal(PrTrafficLights.Yellow, behind.Light);
        Assert.Contains(PrTrafficReasons.Behind, behind.Reasons);

        Assert.False(PrTrafficStart.DefaultIsYes);
        Assert.False(PrTrafficStart.MayRun(null, true));
        Assert.False(PrTrafficStart.MayRun(Row(PrTrafficLights.Green, PrTrafficActions.None), true));
        Assert.False(PrTrafficStart.MayRun(Row(PrTrafficLights.Red, PrTrafficActions.Fix), null));
        Assert.False(PrTrafficStart.MayRun(Row(PrTrafficLights.Red, PrTrafficActions.Fix), false));
        Assert.True(PrTrafficStart.MayRun(Row(PrTrafficLights.Red, PrTrafficActions.Fix), true));
    }

    [Fact]
    public void A_github_pull_request_that_only_has_pre_receive_hooks_is_green()
    {
        Assert.Equal("clean", PrTrafficRules.NormalizeMergeState("HAS_HOOKS"));
        var json = """
            [{
              "number": 9, "title": "ok",
              "url": "https://github.example.com/acme/app/pull/9",
              "author": { "login": "me" }, "updatedAt": "2026-12-14T11:00:00Z",
              "headRefName": "feature", "isDraft": false, "isCrossRepository": false,
              "reviewDecision": "APPROVED", "mergeable": "MERGEABLE", "mergeStateStatus": "HAS_HOOKS",
              "statusCheckRollup": [{ "name": "build", "status": "COMPLETED", "conclusion": "SUCCESS" }]
            }]
            """;
        Assert.True(PrTrafficFetch.TryParseGitHub(json, out var items, out var error), error);
        var row = Assert.Single(SummaryOf(Assert.Single(items), hostName: "github.example.com").PullRequests);
        Assert.Equal(PrTrafficLights.Green, row.Light);
        Assert.Empty(row.Reasons);
    }

    [Fact]
    public void An_id_is_a_hash_and_a_path_is_not_an_id()
    {
        var id = PrTrafficRules.IdFor("GitHub.com", "acme/app", 9);
        Assert.Equal(id, PrTrafficRules.IdFor("github.com", "acme/app", 9));
        Assert.NotEqual(id, PrTrafficRules.IdFor("github.com", "acme/app", 10));
        Assert.True(PrTrafficRules.IsId(id));
        Assert.DoesNotContain("acme", id, StringComparison.Ordinal);
        Assert.False(PrTrafficRules.IsId("/home/SECRETUSER/repo"));
        Assert.False(PrTrafficRules.IsId("pr-abcd"));
        Assert.False(PrTrafficRules.IsSafeUrl("javascript:alert(1)", "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("http://github.com/acme/app/pull/1", "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("https://evil.example/acme/app/pull/1", "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("https://user:ghp_abcdefghijklmnop@github.com/acme/app/pull/1", "github.com"));
        Assert.True(PrTrafficRules.IsSafeUrl("https://github.com/acme/app/pull/9", "github.com"));
    }

    [Fact]
    public void A_repository_named_after_tokens_keeps_its_link_and_a_token_in_the_query_does_not()
    {
        const string url = "https://github.com/acme/design-tokens/pull/9";
        Assert.True(PrTrafficRules.IsSafeUrl(url, "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("https://github.com/acme/app/pull/9?access_token=abc", "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("https://github.com/acme/app/pull/9#private_token=abc", "github.com"));
        Assert.False(PrTrafficRules.IsSafeUrl("https://github.com/acme/ghp_abcdefghijklmnop/pull/9", "github.com"));

        var snapshot = Snapshot(9, PrTrafficCi.Failure, PrTrafficReview.None, false, "clean") with { Repo = "acme/design-tokens", Url = url };
        var summary = PrTrafficSchema.Build([snapshot], [new PrTrafficRepoStatus("acme/design-tokens", PrTrafficHosts.GitHub, true, null)], PrTrafficSeen.Fresh(), Noon);
        Assert.Equal(url, Assert.Single(summary.PullRequests).Url);
        Assert.True(PrTrafficSchema.TryValidate(PrTrafficSchema.Serialize(summary), out var error), error);
    }

    [Fact]
    public void Remotes_keep_github_and_gitlab_and_drop_flags_and_other_hosts()
    {
        var chosen = PrTrafficRules.Choose("proj-abcd1234", "/home/SECRETUSER/pylon",
        [
            new GitRemoteInfo("upstream", "https://bitbucket.org/acme/app.git"),
            new GitRemoteInfo("origin", "git@github.com:acme/app.git")
        ]);
        Assert.NotNull(chosen);
        Assert.Equal(PrTrafficHosts.GitHub, chosen!.HostKind);
        Assert.Equal("github.com", chosen.HostName);
        Assert.Equal("acme/app", chosen.Repo);

        Assert.Null(PrTrafficRules.Choose("proj-abcd1234", "pylon",
            [new GitRemoteInfo("origin", "https://github.com/-evil/app.git")]));
        Assert.Null(PrTrafficRules.Choose("proj-abcd1234", "pylon",
            [new GitRemoteInfo("origin", "https://bitbucket.org/acme/app.git")]));
        Assert.Null(PrTrafficRules.Choose("../secret", "pylon",
            [new GitRemoteInfo("origin", "https://github.com/acme/app.git")]));

        var gitlab = PrTrafficRules.Choose("proj-abcd1234", "app",
            [new GitRemoteInfo("origin", "https://gitlab.example.com/group/sub/app.git")]);
        Assert.Equal(PrTrafficHosts.GitLab, gitlab!.HostKind);
        Assert.Equal("gitlab.example.com", gitlab.HostName);
        Assert.Equal("group/sub/app", gitlab.Repo);
    }

    [Fact]
    public void GitHub_json_drops_the_body_and_names_only_failed_checks()
    {
        var json = """
            [
              {
                "number": 9,
                "title": "fix ghp_abcdefghijklmnop now",
                "body": "LEAK-THIS-BODY",
                "url": "https://github.com/acme/app/pull/9",
                "author": { "login": "me" },
                "updatedAt": "2026-12-14T11:00:00Z",
                "headRefName": "rotate-token",
                "isDraft": false,
                "isCrossRepository": false,
                "reviewDecision": "CHANGES_REQUESTED",
                "mergeable": "MERGEABLE",
                "mergeStateStatus": "BLOCKED",
                "statusCheckRollup": [
                  { "name": "build", "status": "COMPLETED", "conclusion": "FAILURE" },
                  { "name": "lint", "status": "COMPLETED", "conclusion": "SUCCESS" },
                  { "context": "ci/circle", "state": "PENDING" }
                ]
              },
              { "number": 4, "title": "other", "author": { "login": "someone" }, "url": "https://github.com/acme/app/pull/4" }
            ]
            """;
        Assert.True(PrTrafficFetch.TryParseGitHub(json, out var items, out var error), error);
        var mine = Assert.Single(items, item => item.Author == "me");
        Assert.Equal(PrTrafficCi.Failure, mine.Ci);
        Assert.Equal(["build"], mine.FailedChecks);
        Assert.Equal(PrTrafficReview.Changes, mine.Review);
        Assert.Equal(false, mine.Conflict);
        Assert.Equal("blocked", mine.MergeState);
        Assert.Equal("rotate-token", mine.Branch);
        var summary = SummaryOf(mine, author: "me");
        var published = PrTrafficSchema.Serialize(summary);
        Assert.DoesNotContain("LEAK-THIS-BODY", published, StringComparison.Ordinal);
        Assert.Contains("[redacted]", published, StringComparison.Ordinal);
        Assert.Contains("rotate-token", published, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", published, StringComparison.Ordinal);
    }

    [Fact]
    public void GitLab_json_drops_the_description_and_a_failed_pipeline_is_red()
    {
        var json = """
            [{
              "iid": 3,
              "title": "mr",
              "description": "LEAK-THIS-DESCRIPTION",
              "web_url": "https://gitlab.com/acme/app/-/merge_requests/3",
              "author": { "username": "me" },
              "source_branch": "feature",
              "draft": false,
              "head_pipeline": { "status": "failed" },
              "has_conflicts": true,
              "detailed_merge_status": "not_approved",
              "updated_at": "2026-12-14T11:00:00Z",
              "source_project_id": 2,
              "target_project_id": 1
            }]
            """;
        Assert.True(PrTrafficFetch.TryParseGitLab(json, out var items, out var error), error);
        var item = Assert.Single(items);
        Assert.Equal(PrTrafficCi.Failure, item.Ci);
        Assert.Equal(true, item.Conflict);
        Assert.Equal(PrTrafficReview.Required, item.Review);
        Assert.True(item.FromFork);
        var published = PrTrafficSchema.Serialize(SummaryOf(item, PrTrafficHosts.GitLab, "gitlab.com"));
        Assert.DoesNotContain("LEAK-THIS-DESCRIPTION", published, StringComparison.Ordinal);
        Assert.Equal(PrTrafficLights.Red, published.Contains("\"light\": \"red\"", StringComparison.Ordinal) ? PrTrafficLights.Red : "");
        Assert.True(PrTrafficSchema.TryValidate(published, out var validate), validate);
    }

    [Fact]
    public void A_gitlab_pipeline_failure_is_read_from_the_single_merge_request()
    {
        var cli = new ScriptedCli(call =>
        {
            if (call.Args.Contains("user"))
            {
                return new CliResult(0, """{"username":"me"}"""u8.ToArray(), "");
            }

            return call.Args.Contains("list")
                ? new CliResult(0, System.Text.Encoding.UTF8.GetBytes(GitLabListJson(1)), "")
                : new CliResult(0, """
                    {
                      "id": 501, "iid": 1, "title": "mr 1", "description": "LEAK-THIS-DESCRIPTION",
                      "detailed_merge_status": "mergeable", "merge_status": "can_be_merged", "has_conflicts": false,
                      "head_pipeline": { "id": 9001, "status": "failed" }
                    }
                    """u8.ToArray(), "");
        });

        var summary = PrTrafficScanner.Scan(GitLabTargets(), [], cli, PrTrafficSeen.Fresh(), Noon);

        var row = Assert.Single(summary.PullRequests);
        Assert.Equal(PrTrafficCi.Failure, row.Ci);
        Assert.Equal(PrTrafficLights.Red, row.Light);
        Assert.Equal([PrTrafficReasons.CiFailed], row.Reasons);
        var json = PrTrafficSchema.Serialize(summary);
        Assert.DoesNotContain("LEAK-THIS-DESCRIPTION", json, StringComparison.Ordinal);
        Assert.True(PrTrafficSchema.TryValidate(json, out var error), error);
        var read = Assert.Single(cli.Calls, IsPipelineRead);
        Assert.Equal("glab", read.Exe);
        Assert.Equal("projects/acme%2Fapp/merge_requests/1", read.Args[1]);
        Assert.Equal("gitlab.com", read.Env["GITLAB_HOST"]);
    }

    [Fact]
    public void Gitlab_pipeline_reads_are_capped_and_a_failed_read_keeps_the_listed_row()
    {
        var many = PrTrafficFetch.GitLabPipelineReadLimit + 5;
        ScriptedCli Cli(Func<ScriptedCli.Call, CliResult> single) => new(call =>
        {
            if (call.Args.Contains("user"))
            {
                return new CliResult(0, """{"username":"me"}"""u8.ToArray(), "");
            }

            return call.Args.Contains("list")
                ? new CliResult(0, System.Text.Encoding.UTF8.GetBytes(GitLabListJson(many)), "")
                : single(call);
        });

        var refused = Cli(_ => new CliResult(1, [], "404 Not Found"));
        var listed = PrTrafficScanner.Scan(GitLabTargets(), [], refused, PrTrafficSeen.Fresh(), Noon);
        Assert.Equal(many, listed.PullRequests.Count);
        Assert.All(listed.PullRequests, row => Assert.Equal(PrTrafficLights.Green, row.Light));
        Assert.Equal(PrTrafficFetch.GitLabPipelineReadLimit, refused.Calls.Count(IsPipelineRead));

        var slow = Cli(_ => new CliResult(-1, [], "glab 응답이 30초 안에 오지 않았습니다."));
        var kept = PrTrafficScanner.Scan(GitLabTargets(), [], slow, PrTrafficSeen.Fresh(), Noon);
        Assert.Equal(many, kept.PullRequests.Count);
        Assert.Equal(1, slow.Calls.Count(IsPipelineRead));

        // A document for another merge request is not used.
        var other = Cli(_ => new CliResult(0, """{ "iid": 999, "head_pipeline": { "status": "failed" } }"""u8.ToArray(), ""));
        var unchanged = PrTrafficScanner.Scan(GitLabTargets(), [], other, PrTrafficSeen.Fresh(), Noon);
        Assert.All(unchanged.PullRequests, row => Assert.Equal(PrTrafficLights.Green, row.Light));
    }

    [Fact]
    public void Scan_keeps_only_my_prs_links_a_worktree_and_does_not_pass_a_token()
    {
        var cli = new ScriptedCli();
        var summary = PrTrafficScanner.Scan(
            [
                new PrTrafficRepoTarget("proj-abcd1234", "/home/SECRETUSER/pylon", PrTrafficHosts.GitHub, "github.com", "acme/app"),
                new PrTrafficRepoTarget("proj-bbbb2222", "other", PrTrafficHosts.GitHub, "github.com", "acme/app"),
                new PrTrafficRepoTarget("proj-cccc3333", "notes", PrTrafficHosts.GitHub, "github.com", "acme/notes")
            ],
            [new PrTrafficWorktreeLink("proj-bbbb2222", "wt-abcd1234", "feature")],
            cli,
            PrTrafficSeen.Fresh(),
            Noon);

        Assert.Equal(2, summary.PullRequests.Count);
        var feature = Assert.Single(summary.PullRequests, row => row.Number == 9);
        Assert.Equal(PrTrafficLights.Red, feature.Light);
        Assert.True(feature.NewlyRed == false);
        Assert.Equal("wt-abcd1234", feature.WorktreeId);
        Assert.Equal("other", feature.ProjectName);
        Assert.Equal("notes", summary.PullRequests.Single(row => row.Number == 8).ProjectName);
        Assert.DoesNotContain(summary.PullRequests, row => row.Author == "someone");
        var json = PrTrafficSchema.Serialize(summary);
        Assert.DoesNotContain("SECRETUSER", json, StringComparison.Ordinal);
        Assert.DoesNotContain("LEAK-THIS-BODY", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", json, StringComparison.Ordinal);
        Assert.True(PrTrafficSchema.TryValidate(json, out var error), error);

        Assert.Equal(1, cli.Calls.Count(call => call.Exe == "gh" && call.Args.Contains("user")));
        var list = Assert.Single(cli.Calls, call => call.Args.Contains("list") && call.Args.Contains("acme/app"));
        Assert.Contains("--author", list.Args);
        Assert.Contains("@me", list.Args);
        Assert.DoesNotContain("body", list.Args[^1], StringComparison.Ordinal);
        Assert.All(cli.Calls, call => Assert.DoesNotContain(call.EnvKeys, key => key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Every_call_names_its_host_so_the_cli_default_host_is_not_used()
    {
        var cli = new ScriptedCli();
        PrTrafficScanner.Scan(
            [
                new PrTrafficRepoTarget("proj-abcd1234", "app", PrTrafficHosts.GitHub, "github.com", "acme/app"),
                new PrTrafficRepoTarget("proj-bbbb2222", "lab", PrTrafficHosts.GitLab, "gitlab.com", "acme/lab"),
                new PrTrafficRepoTarget("proj-cccc3333", "corp", PrTrafficHosts.GitLab, "gitlab.example.com", "group/app")
            ],
            [],
            cli,
            PrTrafficSeen.Fresh(),
            Noon);

        var gh = cli.Calls.Where(call => call.Exe == "gh").ToList();
        Assert.Equal(2, gh.Count);
        Assert.All(gh, call => Assert.Equal("github.com", call.Env["GH_HOST"]));
        var glab = cli.Calls.Where(call => call.Exe == "glab").ToList();
        Assert.Equal(4, glab.Count);
        Assert.Equal(2, glab.Count(call => call.Env["GITLAB_HOST"] == "gitlab.com"));
        Assert.Equal(2, glab.Count(call => call.Env["GITLAB_HOST"] == "gitlab.example.com"));
    }

    [Fact]
    public void A_pull_request_that_turns_red_is_marked_only_after_the_baseline()
    {
        var state = Path.Combine(Path.GetTempPath(), "pylon-pr-traffic-" + Guid.NewGuid().ToString("N"), "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        var mode = "green";
        var cli = new ScriptedCli(call =>
        {
            if (call.Args.Contains("user"))
            {
                return new CliResult(0, """{"login":"me"}"""u8.ToArray(), "");
            }

            var body = mode == "green" ? GreenPullJson() : RedPullJson();
            return new CliResult(0, System.Text.Encoding.UTF8.GetBytes(body), "");
        });
        var targets = new[] { new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app") };
        try
        {
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon));
            var first = Read(state);
            Assert.Equal(PrTrafficLights.Green, Assert.Single(first.PullRequests).Light);
            Assert.False(Assert.Single(first.PullRequests).NewlyRed);
            Assert.Equal(File.ReadAllText(PrTrafficPaths.AuthoritativeSummary(state)), File.ReadAllText(PrTrafficPaths.PluginSummary(state)));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(PrTrafficPaths.PluginSummary(state))!, "seen.json")));
            Assert.True(File.Exists(PrTrafficPaths.SeenFile(state)));

            mode = "red";
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(5)));
            var second = Read(state);
            Assert.True(Assert.Single(second.PullRequests).NewlyRed);

            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(10)));
            Assert.False(Assert.Single(Read(state).PullRequests).NewlyRed);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(state)!, recursive: true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void A_pass_that_read_nothing_is_not_the_baseline_and_does_not_forget_old_red_rows()
    {
        var state = Path.Combine(Path.GetTempPath(), "pylon-pr-baseline-" + Guid.NewGuid().ToString("N"), "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        var mode = "missing";
        var cli = new ScriptedCli(call =>
        {
            if (mode == "missing")
            {
                return new CliResult(-1, [], "gh을(를) 실행할 수 없습니다.");
            }

            if (call.Args.Contains("user"))
            {
                return new CliResult(0, """{"login":"me"}"""u8.ToArray(), "");
            }

            return mode == "timeout"
                ? new CliResult(-1, [], "gh 응답이 30초 안에 오지 않았습니다.")
                : new CliResult(0, System.Text.Encoding.UTF8.GetBytes(RedPullJson()), "");
        });
        var targets = new[] { new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app") };
        try
        {
            // gh is not installed yet. Nothing was read, so this pass must not count as the baseline.
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon));
            Assert.Equal("error", Read(state).Status);
            Assert.False(PrTrafficStore.LoadSeen(PrTrafficPaths.SeenFile(state)).Initialized);

            // The first pass that reads the repository is the baseline: a row that was already red is not new.
            mode = "ok";
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(4)));
            var baseline = Assert.Single(Read(state).PullRequests);
            Assert.Equal(PrTrafficLights.Red, baseline.Light);
            Assert.False(baseline.NewlyRed);

            // One timeout empties the summary for that pass, but the red row is remembered.
            mode = "timeout";
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(8)));
            Assert.Empty(Read(state).PullRequests);

            mode = "ok";
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(12)));
            Assert.False(Assert.Single(Read(state).PullRequests).NewlyRed);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(state)!, recursive: true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void A_repository_that_fails_for_one_pass_keeps_its_last_lights()
    {
        var state = Path.Combine(Path.GetTempPath(), "pylon-pr-partial-" + Guid.NewGuid().ToString("N"), "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        var appDown = false;
        var cli = new ScriptedCli(call =>
        {
            if (call.Args.Contains("user"))
            {
                return new CliResult(0, """{"login":"me"}"""u8.ToArray(), "");
            }

            if (call.Args.Contains("acme/app"))
            {
                return appDown
                    ? new CliResult(-1, [], "gh 응답이 30초 안에 오지 않았습니다.")
                    : new CliResult(0, System.Text.Encoding.UTF8.GetBytes(RedPullJson()), "");
            }

            return new CliResult(0, System.Text.Encoding.UTF8.GetBytes(GreenPullJson()), "");
        });
        var targets = new[]
        {
            new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app"),
            new PrTrafficRepoTarget("proj-cccc3333", "notes", PrTrafficHosts.GitHub, "github.com", "acme/notes")
        };
        try
        {
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon));
            Assert.Equal(2, Read(state).PullRequests.Count);

            appDown = true;
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(4)));
            var partial = Read(state);
            Assert.Equal("partial", partial.Status);
            Assert.Equal("acme/notes", Assert.Single(partial.PullRequests).Repo);

            appDown = false;
            Assert.True(PrTrafficStore.TryPublish(state, targets, [], cli, Noon.AddMinutes(8)));
            var back = Assert.Single(Read(state).PullRequests, row => row.Repo == "acme/app");
            Assert.Equal(PrTrafficLights.Red, back.Light);
            Assert.False(back.NewlyRed);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(state)!, recursive: true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void Summary_rejects_credential_fields_and_a_tampered_id()
    {
        var summary = SummaryOf(ParsedGreen(), author: "me");
        var json = PrTrafficSchema.Serialize(summary);
        Assert.True(PrTrafficSchema.TryValidate(json, out var error), error);
        Assert.False(PrTrafficSchema.TryValidate(
            json.Replace("\"version\": 1,", "\"version\": 1, \"accessToken\": \"secret\",", StringComparison.Ordinal),
            out _));
        Assert.False(PrTrafficSchema.TryValidate(
            json.Replace("\"branch\": \"feature\",", "\"branch\": \"feature\", \"path\": \"/home/SECRETUSER\",", StringComparison.Ordinal),
            out _));
        var id = summary.PullRequests[0].Id;
        Assert.False(PrTrafficSchema.TryValidate(json.Replace(id, "pr_" + new string('a', 20), StringComparison.Ordinal), out _));
    }

    [Fact]
    public void Truncation_keeps_a_red_pull_request_ahead_of_green_ones()
    {
        var rows = new List<PrTrafficSnapshot>();
        for (var i = 0; i < PrTrafficSchema.MaxPullRequests; i++)
        {
            rows.Add(Snapshot(i + 1, PrTrafficCi.Success, PrTrafficReview.Approved, false, "clean"));
        }

        rows.Add(Snapshot(900, PrTrafficCi.Failure, PrTrafficReview.None, false, "clean"));
        var summary = PrTrafficSchema.Build(rows, [], PrTrafficSeen.Fresh(), Noon);
        Assert.True(summary.Truncated);
        Assert.Equal(PrTrafficSchema.MaxPullRequests, summary.PullRequests.Count);
        Assert.Equal(900, summary.PullRequests[0].Number);
        Assert.Equal(PrTrafficLights.Red, summary.PullRequests[0].Light);
        Assert.True(PrTrafficSchema.TryValidate(PrTrafficSchema.Serialize(summary), out var error), error);

        var tight = PrTrafficSchema.Build(rows, [], PrTrafficSeen.Fresh(), Noon, maxRows: 3, maxBytes: 2500);
        Assert.True(tight.Truncated);
        Assert.True(tight.PullRequests.Count <= 3);
        if (tight.PullRequests.Count > 0)
        {
            Assert.Equal(PrTrafficLights.Red, tight.PullRequests[0].Light);
        }

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(PrTrafficSchema.Serialize(tight)) <= 2500 || tight.PullRequests.Count == 0);
    }

    [Fact]
    public void The_card_reads_the_core_summary_and_refuses_a_path()
    {
        var state = Path.Combine(Path.GetTempPath(), "pylon-pr-open-" + Guid.NewGuid().ToString("N"), "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        var previous = PrTrafficStore.ConfiguredStateFile;
        try
        {
            Assert.True(PrTrafficStore.TryPublish(
                state,
                [new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app")],
                [],
                new ScriptedCli(),
                Noon));
            PrTrafficStore.UseStateFile(state);
            var row = Assert.Single(Read(state).PullRequests);
            Assert.Null(PrTrafficNavigation.TryRow("/home/SECRETUSER/repo"));
            Assert.Null(PrTrafficNavigation.TryItem("not-an-id"));
            var item = PrTrafficNavigation.TryItem(row.Id);
            Assert.NotNull(item);
            Assert.Equal("acme/app", item!.Repo);
            Assert.Equal(9, item.Number);
            Assert.DoesNotContain("SECRETUSER", item.Body, StringComparison.Ordinal);
            Assert.Equal("https://github.com/acme/app/pull/9", PrTrafficNavigation.TryOpenUrl(row.Id));
        }
        finally
        {
            PrTrafficStore.UseStateFile(previous);
            try { Directory.Delete(Path.GetDirectoryName(state)!, recursive: true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void A_red_row_becomes_a_fix_briefing_and_a_green_row_does_not_start()
    {
        var cli = new ScriptedCli();
        var summary = PrTrafficScanner.Scan(
            [new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app")],
            [],
            cli,
            new PrTrafficSeen(true, new Dictionary<string, string>()),
            Noon);
        var row = Assert.Single(summary.PullRequests);
        Assert.True(row.NewlyRed);
        Assert.True(PrTrafficStart.MayOffer(row));
        var state = Path.Combine(Path.GetTempPath(), "pylon-pr-start-" + Guid.NewGuid().ToString("N"), "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        var previous = PrTrafficStore.ConfiguredStateFile;
        try
        {
            Assert.True(PrTrafficStore.TryPublish(state,
                [new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app")],
                [], cli, Noon));
            // The store's first publish is a baseline, so force the seen file to "already initialized, not red".
            File.WriteAllText(PrTrafficPaths.SeenFile(state), """{"version":1,"initialized":true,"lights":{}}""");
            Assert.True(PrTrafficStore.TryPublish(state,
                [new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app")],
                [], cli, Noon.AddMinutes(1)));
            PrTrafficStore.UseStateFile(state);
            var item = PrTrafficNavigation.TryItem(Read(state).PullRequests[0].Id);
            Assert.NotNull(item);
            Assert.Equal(PrTrafficPaths.PluginId, item!.PluginId);
            Assert.DoesNotContain("LEAK-THIS-BODY", item.Body, StringComparison.Ordinal);
            Assert.Contains("단언을 느슨하게 하지 마세요", item.Body, StringComparison.Ordinal);
            var text = AgentStartContext.Build(item, new ProjectModel("proj-abcd1234", "pylon", "C:\\p", "main", "", true),
                "review/pr-9", "C:\\w\\pr-9", "refs/pylon/pr/9", false);
            Assert.Contains("단언을 느슨하게", text);
            Assert.Contains("<<<외부 내용 시작>>>", text);
            Assert.DoesNotContain("리뷰 의견 초안", text);
        }
        finally
        {
            PrTrafficStore.UseStateFile(previous);
            try { Directory.Delete(Path.GetDirectoryName(state)!, recursive: true); } catch { /* temp */ }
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
        var pluginDir = Path.Combine(dir!.FullName, "plugins", "pr-traffic");
        var parsed = PluginManifestParser.ParseFile(pluginDir);
        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(PrTrafficPaths.PluginId, parsed.Manifest!.Id);
        // Without the "pylon" key the catalog does not offer the plugin.
        Assert.Equal(PluginManifestParser.CurrentSignature, parsed.Manifest.Signature);
        Assert.NotNull(parsed.Manifest.Card);
        Assert.Equal("ui/index.html", parsed.Manifest.Card!.Entry);
        Assert.Empty(parsed.Manifest.ToolRequirements);
        Assert.Empty(parsed.Manifest.ConfigFields);
        Assert.False(File.Exists(Path.Combine(pluginDir, "package.json")));
    }

    [Fact]
    public void Failure_classes_do_not_copy_stderr_into_a_code()
    {
        Assert.Equal("missing", PrTrafficFetch.ClassifyFailure(new CliResult(-1, [], "gh을(를) 실행할 수 없습니다.")));
        Assert.Equal("timeout", PrTrafficFetch.ClassifyFailure(new CliResult(-1, [], "gh 응답이 30초 안에 오지 않았습니다.")));
        Assert.Equal("login", PrTrafficFetch.ClassifyFailure(new CliResult(1, [], "HTTP 401: authentication required")));
        Assert.Equal("failed", PrTrafficFetch.ClassifyFailure(new CliResult(1, [], "could not resolve")));

        var missing = PrTrafficScanner.Scan(
            [new PrTrafficRepoTarget("proj-abcd1234", "pylon", PrTrafficHosts.GitHub, "github.com", "acme/app")],
            [],
            new ScriptedCli(_ => new CliResult(-1, [], "gh을(를) 실행할 수 없습니다.")),
            PrTrafficSeen.Fresh(),
            Noon);
        Assert.Equal("error", missing.Status);
        Assert.Equal("missing", Assert.Single(missing.Repos).Error);
        Assert.Contains("gh", missing.Message, StringComparison.Ordinal);
        Assert.Empty(missing.PullRequests);
    }

    private static PrTrafficSummary Read(string stateFile)
    {
        var json = File.ReadAllText(PrTrafficPaths.AuthoritativeSummary(stateFile));
        Assert.True(PrTrafficSchema.TryValidate(json, out var error), error);
        return PrTrafficSchema.Deserialize(json)!;
    }

    private static PrTrafficSummary SummaryOf(PrTrafficParsed item, string hostKind = PrTrafficHosts.GitHub, string hostName = "github.com", string author = "me")
    {
        var snapshot = new PrTrafficSnapshot(
            hostKind, hostName, "acme/app", "proj-abcd1234", "pylon", item.Number, item.Title, item.Url,
            author, item.Branch, item.Draft, item.FromFork, item.Ci, item.FailedChecks, item.Review,
            item.Conflict, item.MergeState, item.UpdatedAt, null);
        return PrTrafficSchema.Build([snapshot], [new PrTrafficRepoStatus("acme/app", hostKind, true, null)], PrTrafficSeen.Fresh(), Noon);
    }

    private static PrTrafficParsed ParsedGreen() => new(
        9, "signal", "https://github.com/acme/app/pull/9", "me", "feature", false, false,
        PrTrafficCi.Success, [], PrTrafficReview.Approved, false, "clean", Noon);

    private static PrTrafficSnapshot Snapshot(int number, string ci, string review, bool? conflict, string? merge) => new(
        PrTrafficHosts.GitHub, "github.com", "acme/app", "proj-abcd1234", "pylon", number,
        "title " + number, "https://github.com/acme/app/pull/" + number, "me", "feature", false, false,
        ci, ci == PrTrafficCi.Failure ? ["build"] : [], review, conflict, merge, Noon, null);

    private static PrTrafficRow Row(string light, string action)
    {
        var green = light == PrTrafficLights.Green;
        var snapshot = Snapshot(9, green ? PrTrafficCi.Success : PrTrafficCi.Failure, PrTrafficReview.Approved, false, "clean");
        var summary = PrTrafficSchema.Build([snapshot], [], PrTrafficSeen.Fresh(), Noon);
        var row = Assert.Single(summary.PullRequests);
        Assert.Equal(light == PrTrafficLights.Red ? PrTrafficLights.Red : PrTrafficLights.Green, row.Light);
        if (light == PrTrafficLights.Green)
        {
            return row;
        }

        return row;
    }

    private static PrTrafficRepoTarget[] GitLabTargets() =>
        [new PrTrafficRepoTarget("proj-abcd1234", "app", PrTrafficHosts.GitLab, "gitlab.com", "acme/app")];

    private static bool IsPipelineRead(ScriptedCli.Call call) =>
        call.Args.Length == 2 && call.Args[0] == "api" && call.Args[1].Contains("/merge_requests/", StringComparison.Ordinal);

    /// <summary>The fields `glab mr list -F json` prints. It has no head_pipeline and no merge_status.</summary>
    private static string GitLabListJson(int count) =>
        "[" + string.Join(",", Enumerable.Range(1, count).Select(iid => $$"""
            {
              "id": {{500 + iid}}, "iid": {{iid}}, "title": "mr {{iid}}", "description": "LEAK-THIS-DESCRIPTION",
              "state": "opened", "web_url": "https://gitlab.com/acme/app/-/merge_requests/{{iid}}",
              "author": { "id": 7, "username": "me" },
              "source_branch": "feature-{{iid}}", "target_branch": "main", "draft": false,
              "detailed_merge_status": "mergeable", "has_conflicts": false,
              "updated_at": "2026-12-14T11:00:00Z", "source_project_id": 1, "target_project_id": 1
            }
            """)) + "]";

    private static string GreenPullJson() => """
        [{
          "number": 9, "title": "ok", "body": "LEAK-THIS-BODY",
          "url": "https://github.com/acme/app/pull/9",
          "author": { "login": "me" }, "updatedAt": "2026-12-14T11:00:00Z",
          "headRefName": "feature", "isDraft": false, "isCrossRepository": false,
          "reviewDecision": "APPROVED", "mergeable": "MERGEABLE", "mergeStateStatus": "CLEAN",
          "statusCheckRollup": [{ "name": "build", "status": "COMPLETED", "conclusion": "SUCCESS" }]
        }]
        """;

    private static string RedPullJson() => """
        [{
          "number": 9, "title": "bad", "body": "LEAK-THIS-BODY",
          "url": "https://github.com/acme/app/pull/9",
          "author": { "login": "me" }, "updatedAt": "2026-12-14T11:00:00Z",
          "headRefName": "feature", "isDraft": false, "isCrossRepository": false,
          "reviewDecision": "", "mergeable": "MERGEABLE", "mergeStateStatus": "UNSTABLE",
          "statusCheckRollup": [{ "name": "build", "status": "COMPLETED", "conclusion": "FAILURE" }]
        }]
        """;

    private sealed class ScriptedCli : ICliRunner
    {
        private readonly Func<Call, CliResult>? _handle;

        public ScriptedCli(Func<Call, CliResult>? handle = null) => _handle = handle;

        public List<Call> Calls { get; } = [];

        public CliResult Run(string executable, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, TimeSpan timeout, int maxOutputBytes)
        {
            var call = new Call(executable, args.ToArray(), env?.Keys.ToArray() ?? [], env ?? new Dictionary<string, string>());
            Calls.Add(call);
            if (_handle is not null)
            {
                return _handle(call);
            }

            if (args.Contains("user"))
            {
                var login = executable == "glab" ? """{"username":"me"}""" : """{"login":"me"}""";
                return new CliResult(0, System.Text.Encoding.UTF8.GetBytes(login), "");
            }

            if (args.Contains("acme/notes"))
            {
                return new CliResult(0, """
                    [{
                      "number": 8, "title": "notes", "body": "LEAK-THIS-BODY",
                      "url": "https://github.com/acme/notes/pull/8",
                      "author": { "login": "me" }, "updatedAt": "2026-12-14T10:00:00Z",
                      "headRefName": "docs", "isDraft": false, "isCrossRepository": false,
                      "reviewDecision": "APPROVED", "mergeable": "MERGEABLE", "mergeStateStatus": "CLEAN",
                      "statusCheckRollup": [{ "name": "docs", "status": "COMPLETED", "conclusion": "SUCCESS" }]
                    }]
                    """u8.ToArray(), "");
            }

            return new CliResult(0, """
                [
                  {
                    "number": 9, "title": "fix ghp_abcdefghijklmnop", "body": "LEAK-THIS-BODY",
                    "url": "https://github.com/acme/app/pull/9",
                    "author": { "login": "me" }, "updatedAt": "2026-12-14T11:00:00Z",
                    "headRefName": "feature", "isDraft": false, "isCrossRepository": true,
                    "reviewDecision": "REVIEW_REQUIRED", "mergeable": "CONFLICTING", "mergeStateStatus": "DIRTY",
                    "statusCheckRollup": [
                      { "name": "build", "status": "COMPLETED", "conclusion": "FAILURE" },
                      { "name": "lint", "status": "COMPLETED", "conclusion": "SUCCESS" }
                    ]
                  },
                  {
                    "number": 4, "title": "not mine", "author": { "login": "someone" },
                    "url": "https://github.com/acme/app/pull/4", "headRefName": "other"
                  }
                ]
                """u8.ToArray(), "");
        }

        public sealed record Call(string Exe, string[] Args, string[] EnvKeys, IReadOnlyDictionary<string, string> Env);
    }
}
