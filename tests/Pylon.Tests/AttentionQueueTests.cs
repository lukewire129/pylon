using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Services;
using Pylon.Core.Workers;

namespace Pylon.Tests;

public class AttentionQueueTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-14T12:00:00Z");

    [Fact]
    public void Waiting_is_permission_only_when_the_current_hook_says_blocked()
    {
        var blocked = Build(WaitingRun(), Rec("blocked", SessionJournalSchema.StatusWaiting, Noon.AddMinutes(-30), "Need a decision"));
        Assert.Equal(AttentionQueueKinds.Permission, blocked.Items[0].Kind);
        Assert.Equal(Noon.AddMinutes(-30), blocked.Items[0].Since);
        Assert.Equal(1, blocked.Counts.Waiting);
        Assert.Equal(0, blocked.Counts.Unseen);

        var notified = Build(WaitingRun(), Rec("notification", SessionJournalSchema.StatusWaiting, Noon.AddMinutes(-5), "Which file?"));
        Assert.Equal(AttentionQueueKinds.Input, notified.Items[0].Kind);

        var plain = Build(WaitingRun(), Rec("waiting", SessionJournalSchema.StatusWaiting, Noon.AddMinutes(-5), "Your turn"));
        Assert.Equal(AttentionQueueKinds.Input, plain.Items[0].Kind);

        var unknown = Build(WaitingRun(summary: ""));
        Assert.Equal(AttentionQueueKinds.Input, unknown.Items[0].Kind);
        Assert.Null(unknown.Items[0].Since);
        Assert.Equal("입력을 기다리고 있습니다.", unknown.Items[0].Summary);

        // An older block does not keep labeling a wait that the later hooks already left.
        var stale = Build(
            WaitingRun(),
            Rec("blocked", SessionJournalSchema.StatusWaiting, Noon.AddMinutes(-40), "Allow the tool?"),
            Rec("prompt_submit", SessionJournalSchema.StatusRunning, Noon.AddMinutes(-20), ""));
        Assert.Equal(AttentionQueueKinds.Input, stale.Items[0].Kind);
        Assert.Null(stale.Items[0].Since);
    }

    [Fact]
    public void Another_terminal_in_the_same_folder_does_not_relabel_the_wait()
    {
        // Two terminals run agents in one worktree. The worktree keeps the most urgent status,
        // and its session id and summary follow whichever terminal reported last.
        var worktree = new WorktreeModel(
            "wt-feature", "proj-1", "work-1", "feature", "feature", "", "", "", WorkStatus.InProgress, 0, 0, true);
        var records = new List<HookTrackingRecord>();
        void Hook(string evt, string session, int minutes, string? summary = null)
        {
            var facts = AgentHookFacts.From(evt, "claude", session, null, summary, Noon.AddMinutes(minutes), "term-" + session);
            var updated = AgentRunRules.Apply(worktree, facts);
            if (!Equals(updated, worktree))
            {
                worktree = updated;
                records.Add(HookTracking.FromWorktree(worktree, "pylon", facts)!);
            }
        }

        AttentionQueueSummary Queue() => AttentionQueueSchema.Build(
            AttentionQueueStore.ToSources([new ProjectModel("proj-1", "pylon", "", "main", "", true)], [worktree]),
            records,
            Noon);

        Hook("prompt_submit", "sess-a", -50);
        Hook("prompt_submit", "sess-b", -45);
        Hook("blocked", "sess-a", -30, "Allow the tool?");
        Hook("stop", "sess-b", -10, "B finished its part");
        Assert.Equal(WorktreeRunStatus.Waiting, worktree.RunStatus);
        Assert.Equal("sess-b", worktree.RunSessionId);

        var blocked = Assert.Single(Queue().Items);
        Assert.Equal(AttentionQueueKinds.Permission, blocked.Kind);
        Assert.Equal(Noon.AddMinutes(-30), blocked.Since);
        Assert.Equal("Allow the tool?", blocked.Summary);

        // B asks too, then A is answered. The folder still waits, now for B's question only.
        Hook("notification", "sess-b", -8, "Which file?");
        Hook("prompt_submit", "sess-a", -5);
        Assert.Equal(WorktreeRunStatus.Waiting, worktree.RunStatus);
        var asked = Assert.Single(Queue().Items);
        Assert.Equal(AttentionQueueKinds.Input, asked.Kind);
        Assert.Equal(Noon.AddMinutes(-8), asked.Since);
        Assert.Equal("Which file?", asked.Summary);

        Hook("prompt_submit", "sess-b", -2);
        Assert.Empty(Queue().Items);
    }

    [Fact]
    public void Finished_runs_are_queued_only_while_they_still_need_review()
    {
        var unseen = Build(Run(WorktreeRunStatus.Completed, needsReview: true, completedAt: Noon.AddHours(-2), summary: ""));
        Assert.Equal(AttentionQueueKinds.Unseen, unseen.Items[0].Kind);
        Assert.Equal(Noon.AddHours(-2), unseen.Items[0].Since);
        Assert.Equal("끝났지만 아직 확인하지 않았습니다.", unseen.Items[0].Summary);
        Assert.Equal(0, unseen.Counts.Waiting);
        Assert.Equal(1, unseen.Counts.Unseen);

        var failed = Build(Run(WorktreeRunStatus.Failed, needsReview: true, completedAt: Noon.AddMinutes(-10), summary: ""));
        Assert.Equal(AttentionQueueKinds.Unseen, failed.Items[0].Kind);
        Assert.Contains("실패", failed.Items[0].Summary, StringComparison.Ordinal);

        Assert.Empty(Build(Run(WorktreeRunStatus.Completed, needsReview: false, completedAt: Noon)).Items);
        Assert.Empty(Build(Run(WorktreeRunStatus.Running, needsReview: false)).Items);
        Assert.Empty(Build(Run(WorktreeRunStatus.Idle, needsReview: false)).Items);
    }

    [Fact]
    public void Summary_masks_paths_and_credentials_and_keeps_the_word_token()
    {
        var summary = Build(WaitingRun(
            projectName: "/home/SECRETUSER/pylon",
            placeName: "/home/SECRETUSER/pylon/feature",
            summary: "edit /home/SECRETUSER/repo token=supersecret ghp_abcdefghijklmnopqrstuvwxyz and rotate the token name"));
        var row = summary.Items[0];
        Assert.Equal("pylon", row.ProjectName);
        Assert.Equal("feature", row.PlaceName);
        Assert.Contains("rotate the token name", row.Summary, StringComparison.Ordinal);
        Assert.Contains("[path]", row.Summary, StringComparison.Ordinal);
        Assert.Contains("[redacted]", row.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETUSER", row.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", row.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", row.Summary, StringComparison.Ordinal);
        var windows = AttentionQueueText.MaskSummary(
            @"type C:\Users\SECRETUSER\secrets.env",
            AttentionQueueKinds.Input,
            failed: false);
        Assert.DoesNotContain("SECRETUSER", windows, StringComparison.Ordinal);
        Assert.Contains("[path]", windows, StringComparison.Ordinal);
        Assert.Equal(
            "권한 확인을 기다리고 있습니다.",
            AttentionQueueText.MaskSummary("token=only-this", AttentionQueueKinds.Permission, failed: false));

        var json = AttentionQueueSchema.Serialize(summary);
        Assert.True(AttentionQueueSchema.TryValidate(json, out var error), error);
        Assert.DoesNotContain("SECRETUSER", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"path\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("worktreeId\": \"/home", json, StringComparison.Ordinal);

        Assert.False(AttentionQueueSchema.TryValidate(
            json.Replace("\"version\": 1,", "\"version\": 1, \"accessToken\": \"secret\",", StringComparison.Ordinal),
            out _));
        Assert.False(AttentionQueueSchema.TryValidate(
            json.Replace("\"summary\":", "\"path\": \"/home/SECRETUSER\", \"summary\":", StringComparison.Ordinal),
            out _));
    }

    [Theory]
    [InlineData("run GH_TOKEN=supersecret1 gh pr create", "supersecret1")]
    [InlineData("export DB_PASSWORD=hunter2 before the migration", "hunter2")]
    [InlineData("the client_secret: abc123 is in the config", "abc123")]
    [InlineData("set accessToken=abc123 first", "abc123")]
    [InlineData("SECRET_KEY = 'django-insecure-1' was committed", "django-insecure")]
    [InlineData("login with password=\"correct horse\" works", "horse")]
    [InlineData("sent Authorization: Basic dXNlcjpwYXNz to the API", "dXNlcjpwYXNz")]
    [InlineData("clone https://bot:hunter2@example.com/repo.git failed", "hunter2")]
    [InlineData("the app token ghs_abcdefghijklmnopqrstuvwxyz0123456789 expired", "ghs_abcdef")]
    [InlineData("키 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef를 넣었습니다", "0123456789abcdef")]
    [InlineData("토큰ghp_abcdefghijklmnopqrstuvwxyz을 지웠습니다", "ghp_abcdef")]
    public void Summary_masks_a_secret_inside_a_longer_name_or_next_to_Korean_text(string raw, string secret)
    {
        var line = AttentionQueueText.MaskSummary(raw, AttentionQueueKinds.Input, failed: false);
        Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
        Assert.Contains("[redacted]", line, StringComparison.Ordinal);
        Assert.False(AttentionQueueText.LooksSensitive(line), line);

        // The words alone, with no value attached, still read as written.
        Assert.Equal(
            "rotate the API tokens and the password policy",
            AttentionQueueText.MaskSummary("rotate the API tokens and the password policy", AttentionQueueKinds.Input, failed: false));
    }

    [Fact]
    public void A_line_that_masking_turns_path_shaped_does_not_block_the_whole_summary()
    {
        // "./deploy.sh" follows a letter, so it does not read as a path until the key before it is replaced.
        // The validator refuses a summary with such a line, and then no row of any agent is published.
        var summary = Build(WaitingRun(summary: "use AKIAIOSFODNN7EXAMPLE./deploy.sh next"));
        var row = Assert.Single(summary.Items);
        Assert.Equal("use [redacted][path] next", row.Summary);
        Assert.True(AttentionQueueSchema.TryValidate(AttentionQueueSchema.Serialize(summary), out var error), error);
    }

    [Fact]
    public void A_path_shaped_id_is_left_out_and_rows_sort_oldest_first()
    {
        var leaked = Build(WaitingRun(worktreeId: "/home/SECRETUSER/wt", summary: "skip me"));
        Assert.Empty(leaked.Items);
        Assert.DoesNotContain("SECRETUSER", AttentionQueueSchema.Serialize(leaked), StringComparison.Ordinal);

        var runs = new List<AttentionQueueSource>();
        var records = new List<HookTrackingRecord>();
        for (var i = 0; i < 3; i++)
        {
            runs.Add(WaitingRun(worktreeId: "wt-" + i, sessionId: "sess-" + i, summary: "row-" + i));
            records.Add(Rec("notification", SessionJournalSchema.StatusWaiting, Noon.AddMinutes(-30 + i), "row-" + i, "sess-" + i, "wt-" + i));
        }

        var summary = AttentionQueueSchema.Build(runs, records, Noon);
        Assert.Equal(new[] { "row-0", "row-1", "row-2" }, summary.Items.Select(item => item.Summary).ToArray());
        Assert.All(summary.Items, item => Assert.True(AttentionQueueSchema.IsItemId(item.Id)));
        Assert.False(AttentionQueueSchema.IsItemId("/home/SECRETUSER/repo"));
        Assert.False(AttentionQueueSchema.IsItemId("../etc/passwd"));
    }

    [Fact]
    public void Truncation_keeps_the_longest_wait()
    {
        var runs = new List<AttentionQueueSource>();
        var records = new List<HookTrackingRecord>();
        for (var i = 0; i < AttentionQueueSchema.MaxItems + 1; i++)
        {
            var session = "sess-" + i.ToString("D4");
            runs.Add(WaitingRun(worktreeId: "wt-" + i.ToString("D4"), sessionId: session, summary: "row-" + i.ToString("D4")));
            records.Add(Rec(
                "notification",
                SessionJournalSchema.StatusWaiting,
                Noon.AddMinutes(i),
                "row-" + i.ToString("D4"),
                session,
                "wt-" + i.ToString("D4")));
        }

        var summary = AttentionQueueSchema.Build(runs, records, Noon);
        Assert.True(summary.Truncated);
        Assert.Equal(AttentionQueueSchema.MaxItems, summary.Items.Count);
        Assert.Equal("row-0000", summary.Items[0].Summary);
        Assert.DoesNotContain(summary.Items, item => item.Summary == "row-" + AttentionQueueSchema.MaxItems.ToString("D4"));
        Assert.True(AttentionQueueSchema.TryValidate(AttentionQueueSchema.Serialize(summary), out var error), error);
    }

    [Fact]
    public void The_launch_prompt_defaults_to_no()
    {
        var prompt = AttentionQueueOpenPolicy.LaunchPrompt("/home/SECRETUSER/feature");
        Assert.False(prompt.DefaultIsYes);
        Assert.Contains("아니오", prompt.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETUSER", prompt.Message, StringComparison.Ordinal);
        Assert.Contains("feature", prompt.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_writes_only_the_summary_and_a_path_id_never_opens()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-attention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stateFile = Path.Combine(root, "state.json");
        var previous = AttentionQueueStore.ConfiguredStateFile;
        var called = false;
        AttentionQueueNavigation.Open = _ =>
        {
            called = true;
            return Task.FromResult(new AttentionQueueOpenResult(AttentionQueueOpenKind.Opened, "no"));
        };
        try
        {
            var projects = new[]
            {
                new ProjectModel("proj-1", "/home/SECRETUSER/pylon", "/home/SECRETUSER/pylon", "main", "", true)
            };
            var worktrees = new[]
            {
                new WorktreeModel(
                    "wt-feature",
                    "proj-1",
                    "work-1",
                    "feature",
                    "feature",
                    "/home/SECRETUSER/pylon-feature",
                    "",
                    "",
                    WorkStatus.PendingApproval,
                    0,
                    0,
                    true,
                    RunStatus: WorktreeRunStatus.Waiting,
                    RunAgentType: AgentType.Claude,
                    RunSessionId: "sess-feature",
                    RunSummary: "Bearer supersecretvalue please")
            };

            Assert.True(AttentionQueueStore.TryPublish(stateFile, projects, worktrees, Noon));
            var pluginJson = File.ReadAllText(AttentionQueuePaths.PluginSummary(stateFile));
            var coreJson = File.ReadAllText(AttentionQueuePaths.AuthoritativeSummary(stateFile));
            Assert.Equal(coreJson, pluginJson);
            Assert.True(AttentionQueueSchema.TryValidate(pluginJson, out var error), error);
            Assert.DoesNotContain("SECRETUSER", pluginJson, StringComparison.Ordinal);
            Assert.DoesNotContain("supersecretvalue", pluginJson, StringComparison.Ordinal);
            Assert.Contains("feature", pluginJson, StringComparison.Ordinal);
            Assert.Equal(
                new[] { "summary.json" },
                Directory.GetFiles(Path.Combine(root, "plugin-data", "attention-queue")).Select(Path.GetFileName).ToArray());
            Assert.False(File.Exists(Path.Combine(root, "plugin-data", "attention-queue", "activity.json")));

            var place = AttentionQueueNavigation.Find(stateFile, "s:sess-feature");
            Assert.NotNull(place);
            Assert.Equal("wt-feature", place!.WorktreeId);
            Assert.Equal("proj-1", place.ProjectId);
            Assert.Null(AttentionQueueNavigation.Find(stateFile, "/home/SECRETUSER/pylon-feature"));

            AttentionQueueStore.UseStateFile(stateFile);
            var refused = await AttentionQueueNavigation.OpenAsync("/home/SECRETUSER/pylon-feature");
            Assert.Equal(AttentionQueueOpenKind.Refused, refused.Kind);
            Assert.False(called);
            var missing = await AttentionQueueNavigation.OpenAsync("s:not-in-the-file");
            Assert.Equal(AttentionQueueOpenKind.Missing, missing.Kind);
            Assert.False(called);
        }
        finally
        {
            AttentionQueueNavigation.Open = null;
            AttentionQueueStore.UseStateFile(previous);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder does not change the assertion above.
            }
        }
    }

    [Fact]
    public async Task Publishes_run_one_at_a_time_and_the_last_one_reads_the_newest_state()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-attention-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stateFile = Path.Combine(root, "state.json");
        var wait = TimeSpan.FromSeconds(10);
        try
        {
            IReadOnlyList<ProjectModel> projects = [new ProjectModel("proj-1", "pylon", "", "main", "", true)];
            IReadOnlyList<WorktreeModel> current = [WaitingWorktree("first")];
            var reads = 0;
            using var firstStarted = new ManualResetEventSlim(false);
            using var releaseFirst = new ManualResetEventSlim(false);

            (IReadOnlyList<ProjectModel>, IReadOnlyList<WorktreeModel>) ReadState()
            {
                var seen = Volatile.Read(ref current);
                if (Interlocked.Increment(ref reads) == 1)
                {
                    // The first pass is held here, still working with the oldest state.
                    firstStarted.Set();
                    releaseFirst.Wait(wait);
                }

                return (projects, seen);
            }

            var publisher = new AttentionQueuePublisher();
            _ = publisher.Request(stateFile, ReadState);
            Assert.True(firstStarted.Wait(wait));

            // Two more hooks land while the first pass is still writing.
            Volatile.Write(ref current, [WaitingWorktree("second")]);
            _ = publisher.Request(stateFile, ReadState);
            Volatile.Write(ref current, [WaitingWorktree("third")]);
            var drained = publisher.Request(stateFile, ReadState);

            // Nothing runs beside the first pass, and a waiting request has not taken its snapshot yet.
            Assert.Equal(1, Volatile.Read(ref reads));
            releaseFirst.Set();
            await drained.WaitAsync(wait);

            // The two waiting requests became one pass. It read the state when it started, so it wrote last
            // and wrote the newest state.
            Assert.Equal(2, Volatile.Read(ref reads));
            var json = File.ReadAllText(AttentionQueuePaths.PluginSummary(stateFile));
            Assert.Contains("third", json, StringComparison.Ordinal);
            Assert.DoesNotContain("first", json, StringComparison.Ordinal);
            Assert.Equal(json, File.ReadAllText(AttentionQueuePaths.AuthoritativeSummary(stateFile)));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder does not change the assertion above.
            }
        }
    }

    [Fact]
    public void Hooks_from_the_app_pipe_label_a_permission_wait_and_keep_an_unseen_run_unseen()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-attention-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stateFile = Path.Combine(root, "state.json");
        try
        {
            var state = new WorkspaceStateService(
                new GitService(),
                SampleWorkspaceSeed.Create(botsRootDirectory: Path.Combine(root, "bots")),
                new BotHarnessService(Path.Combine(root, "bots")),
                new JsonAppStateStore(stateFile));
            var project = state.GetAllProjects().First();
            var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "feat-queue", "feat/queue", Path: root));
            var hooks = new AgentHookProcessor(state, new WorktreeContextService(Path.Combine(root, "contexts")));

            // The line pylon-hook.ps1 writes to the app's pipe, read the way the pipe server reads it.
            WorktreeModel Send(string evt)
            {
                var line = JsonSerializer.Serialize(new
                {
                    token = "t",
                    @event = evt,
                    agentType = "claude",
                    worktreeId = worktree.Id,
                    terminalKey = "wt:queue#1",
                    cwd = root,
                    sessionId = "sess-queue"
                });
                var envelope = JsonSerializer.Deserialize<PipeHookEnvelope>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.True(hooks.Handle(envelope.ToRequest()).Matched);
                return state.GetWorktree(worktree.Id)!;
            }

            string? QueuedKind()
            {
                Assert.True(AttentionQueueStore.TryPublish(stateFile, state.GetAllProjects(), state.GetAllWorktrees(), DateTimeOffset.Now));
                var summary = JsonSerializer.Deserialize<AttentionQueueSummary>(
                    File.ReadAllText(AttentionQueuePaths.PluginSummary(stateFile)), AttentionQueueSchema.JsonOptions)!;
                return summary.Items.SingleOrDefault(item => item.WorktreeId == worktree.Id)?.Kind;
            }

            Assert.Equal(WorktreeRunStatus.Running, Send("prompt_submit").RunStatus);
            Assert.Null(QueuedKind());

            // Claude's permission prompt.
            Assert.Equal(WorktreeRunStatus.Waiting, Send("blocked").RunStatus);
            Assert.Equal(AttentionQueueKinds.Permission, QueuedKind());

            // Tool completion/failure after approval immediately clears the permission wait.
            Assert.Equal(WorktreeRunStatus.Running, Send("tool_resume").RunStatus);
            Assert.Null(QueuedKind());

            var done = Send("stop");
            Assert.Equal(WorktreeRunStatus.Completed, done.RunStatus);
            Assert.True(done.RunNeedsReview);
            Assert.Equal(AttentionQueueKinds.Unseen, QueuedKind());

            // Claude's idle notice, a minute after the turn ended. Nobody looked yet, so the row stays "unseen".
            var idle = Send("idle_prompt");
            Assert.Equal(WorktreeRunStatus.Completed, idle.RunStatus);
            Assert.True(idle.RunNeedsReview);
            Assert.Equal(AttentionQueueKinds.Unseen, QueuedKind());

            // After a look the run leaves the queue, and an idle notice never puts it back as "waiting".
            Assert.True(state.MarkAgentRunReviewed(worktree.Id, null));
            Assert.Null(QueuedKind());
            Assert.Equal(WorktreeRunStatus.Completed, Send("idle_prompt").RunStatus);
            Assert.Null(QueuedKind());
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder does not change the assertion above.
            }
        }
    }

    [Fact]
    public void A_queue_built_on_a_state_change_already_sees_the_hook_that_caused_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-attention-order-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var stateFile = Path.Combine(root, "state.json");
        try
        {
            var state = new WorkspaceStateService(
                new GitService(),
                SampleWorkspaceSeed.Create(botsRootDirectory: Path.Combine(root, "bots")),
                new BotHarnessService(Path.Combine(root, "bots")),
                new JsonAppStateStore(stateFile));
            var project = state.GetAllProjects().First();
            var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "feat-order", "feat/order", Path: root));

            // The shell rebuilds the queue from this event. What it reads here is what the card shows
            // until the next change, so the hook that caused the change must already be in the hook log.
            var seen = new List<string>();
            state.StateChanged += (_, _) =>
            {
                Assert.True(SessionJournalStore.TryCopyRecords(stateFile, out var records));
                var queue = AttentionQueueSchema.Build(
                    AttentionQueueStore.ToSources(state.GetAllProjects(), state.GetAllWorktrees()), records, DateTimeOffset.Now);
                var row = queue.Items.SingleOrDefault(item =>
                    item.WorktreeId == worktree.Id || (item.WorktreeId is null && item.ProjectId == project.Id));
                seen.Add(row is null ? "-" : row.Kind + (row.Since is null ? " (no time)" : ""));
            };

            var at = DateTimeOffset.Now.AddMinutes(-5);
            state.ApplyAgentHook(worktree.Id, AgentHookFacts.From("prompt_submit", "claude", "sess-order", null, null, at, "wt:order#1"));
            state.ApplyAgentHook(worktree.Id, AgentHookFacts.From("blocked", "claude", "sess-order", null, null, at.AddMinutes(1), "wt:order#1"));
            state.ApplyAgentHook(worktree.Id, AgentHookFacts.From("prompt_submit", "claude", "sess-order", null, null, at.AddMinutes(2), "wt:order#1"));
            Assert.Equal(["-", AttentionQueueKinds.Permission, "-"], seen);

            // The project root is noted the same way.
            seen.Clear();
            state.ApplyAgentHookToProject(project.Id, AgentHookFacts.From("blocked", "claude", "sess-root", null, null, at.AddMinutes(3), "proj:root#1"));
            Assert.Equal([AttentionQueueKinds.Permission], seen);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder does not change the assertion above.
            }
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
        var pluginDir = Path.Combine(dir!.FullName, "plugins", "attention-queue");
        var parsed = PluginManifestParser.ParseFile(pluginDir);
        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(AttentionQueuePaths.PluginId, parsed.Manifest!.Id);
        // The catalog lists only manifests that carry the "pylon" marker.
        Assert.Equal(PluginManifestParser.CurrentSignature, parsed.Manifest.Signature);
        Assert.NotNull(parsed.Manifest.Card);
        Assert.Equal("ui/index.html", parsed.Manifest.Card!.Entry);
        Assert.Empty(parsed.Manifest.ToolRequirements);
        Assert.Empty(parsed.Manifest.ConfigFields);
    }

    private static AttentionQueueSummary Build(AttentionQueueSource run, params HookTrackingRecord[] records) =>
        AttentionQueueSchema.Build([run], records, Noon);

    private static WorktreeModel WaitingWorktree(string summary) =>
        new(
            "wt-feature", "proj-1", "work-1", "feature", "feature", "", "", "", WorkStatus.PendingApproval, 0, 0, true,
            RunStatus: WorktreeRunStatus.Waiting,
            RunAgentType: AgentType.Claude,
            RunSessionId: "sess-feature",
            RunSummary: summary);

    private static AttentionQueueSource WaitingRun(
        string worktreeId = "wt-feature",
        string sessionId = "sess-feature",
        string projectName = "pylon",
        string placeName = "feature",
        string summary = "Which file?") =>
        Run(WorktreeRunStatus.Waiting, false, null, worktreeId, sessionId, projectName, placeName, summary);

    private static AttentionQueueSource Run(
        WorktreeRunStatus status,
        bool needsReview,
        DateTimeOffset? completedAt = null,
        string worktreeId = "wt-feature",
        string sessionId = "sess-feature",
        string projectName = "pylon",
        string placeName = "feature",
        string summary = "Which file?") =>
        new(
            worktreeId,
            "proj-1",
            placeName,
            projectName,
            sessionId,
            AgentType.Claude,
            status,
            needsReview,
            summary,
            completedAt);

    private static HookTrackingRecord Rec(
        string evt,
        string status,
        DateTimeOffset at,
        string summary,
        string sessionId = "sess-feature",
        string worktreeId = "wt-feature") =>
        new(
            HookTracking.SessionKey(sessionId, worktreeId, "proj-1"),
            sessionId,
            worktreeId,
            "proj-1",
            "feature",
            "pylon",
            "claude",
            evt,
            status,
            summary,
            at);
}
