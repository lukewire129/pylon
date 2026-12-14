using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Services;

namespace Pylon.Tests;

public class SessionJournalTests
{
    private static readonly TimeZoneInfo Kst = TimeZoneInfo.CreateCustomTimeZone(
        "TestKST", TimeSpan.FromHours(9), "TestKST", "TestKST");

    // Tuesday morning. Yesterday is Monday 14 December, in this zone, from 00:00 inclusive to Tuesday 00:00 exclusive.
    private static readonly DateTimeOffset Morning = At(2026, 12, 15, 8, 0);

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute, int second = 0) =>
        new(year, month, day, hour, minute, second, TimeSpan.FromHours(9));

    private static HookTrackingRecord Rec(
        string session,
        string status,
        DateTimeOffset at,
        string summary = "",
        string evt = "stop",
        string worktree = "wt-1",
        string place = "feat-briefing") =>
        new(
            "s:" + session,
            session,
            worktree,
            "proj-1",
            place,
            "pylon",
            "claude",
            evt,
            status,
            summary,
            at);

    private static SessionJournalSummary Briefing(params HookTrackingRecord[] records) =>
        SessionJournalExtractor.Extract(records, Morning, Kst);

    [Fact]
    public void Yesterday_is_the_local_calendar_day_not_the_utc_date()
    {
        var window = SessionJournalExtractor.WindowFor(Morning, Kst);
        Assert.Equal(new DateOnly(2026, 12, 14), window.Day);
        Assert.Equal(At(2026, 12, 14, 0, 0), window.Start);
        Assert.Equal(At(2026, 12, 15, 0, 0), window.End);

        var justInsideUtc = DateTimeOffset.Parse("2026-12-14T14:59:59Z");
        var exactlyNextLocalMidnight = DateTimeOffset.Parse("2026-12-14T15:00:00Z");
        Assert.Equal(At(2026, 12, 14, 23, 59, 59), justInsideUtc);
        Assert.Equal(At(2026, 12, 15, 0, 0), exactlyNextLocalMidnight);

        var briefing = Briefing(
            Rec("inside", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 23, 59, 59), "late"),
            Rec("utc-inside", SessionJournalSchema.StatusCompleted, justInsideUtc, "utc late"),
            Rec("start", SessionJournalSchema.StatusRunning, At(2026, 12, 14, 0, 0), "midnight", "prompt_submit"),
            Rec("today", SessionJournalSchema.StatusCompleted, At(2026, 12, 15, 0, 0), "today"),
            Rec("utc-today", SessionJournalSchema.StatusCompleted, exactlyNextLocalMidnight, "utc today"),
            Rec("before", SessionJournalSchema.StatusCompleted, At(2026, 12, 13, 23, 59, 59), "sunday"));

        Assert.Equal("2026-12-14", briefing.Day);
        Assert.Equal("TestKST", briefing.TimeZoneId);
        Assert.Equal(3, briefing.Sessions.Count);
        Assert.Contains(briefing.Sessions, s => s.Id == "s:start" && s.State == SessionJournalSchema.Unfinished);
        Assert.Contains(briefing.Sessions, s => s.Id == "s:inside" && s.Summary == "late");
        Assert.Contains(briefing.Sessions, s => s.Id == "s:utc-inside" && s.Summary == "utc late");
        Assert.DoesNotContain(briefing.Sessions, s => s.Id is "s:today" or "s:utc-today" or "s:before");
    }

    [Fact]
    public void Done_unfinished_and_waiting_follow_the_last_meaningful_hook_of_the_day()
    {
        var briefing = Briefing(
            Rec("done", SessionJournalSchema.StatusRunning, At(2026, 12, 14, 9, 0), evt: "prompt_submit"),
            Rec("done", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 10, 0), "Shipped the fix", "stop"),
            Rec("done", SessionJournalSchema.StatusIdle, At(2026, 12, 14, 10, 5), evt: "session_end"),
            Rec("left", SessionJournalSchema.StatusRunning, At(2026, 12, 14, 11, 0), "Still editing", "prompt_submit"),
            Rec("ask", SessionJournalSchema.StatusWaiting, At(2026, 12, 14, 12, 0), "Which file?", "notification"),
            Rec("failed", SessionJournalSchema.StatusFailed, At(2026, 12, 14, 13, 0), "Build broke", "failed"),
            Rec("reopened", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 14, 0), "First turn", "stop"),
            Rec("reopened", SessionJournalSchema.StatusRunning, At(2026, 12, 14, 15, 0), "Started another turn", "prompt_submit"));

        var byId = briefing.Sessions.ToDictionary(s => s.Id);
        Assert.Equal(SessionJournalSchema.Done, byId["s:done"].State);
        Assert.Equal(SessionJournalSchema.StatusCompleted, byId["s:done"].Status);
        Assert.Equal("Shipped the fix", byId["s:done"].Summary);
        Assert.Equal(At(2026, 12, 14, 10, 0), byId["s:done"].CompletedAt);

        Assert.Equal(SessionJournalSchema.Unfinished, byId["s:left"].State);
        Assert.Equal(SessionJournalSchema.StatusRunning, byId["s:left"].Status);

        Assert.Equal(SessionJournalSchema.Waiting, byId["s:ask"].State);
        Assert.Equal("Which file?", byId["s:ask"].Summary);

        Assert.Equal(SessionJournalSchema.Unfinished, byId["s:failed"].State);
        Assert.Equal(SessionJournalSchema.StatusFailed, byId["s:failed"].Status);

        Assert.Equal(SessionJournalSchema.Unfinished, byId["s:reopened"].State);
        Assert.Equal("Started another turn", byId["s:reopened"].Summary);

        Assert.Equal(new[] { "s:ask", "s:reopened", "s:failed", "s:left", "s:done" }, briefing.Sessions.Select(s => s.Id).ToArray());
        Assert.Equal(1, briefing.Counts.Done);
        Assert.Equal(3, briefing.Counts.Unfinished);
        Assert.Equal(1, briefing.Counts.Waiting);
    }

    [Fact]
    public void A_session_still_open_from_the_day_before_counts_and_a_finished_one_does_not()
    {
        var briefing = Briefing(
            Rec("running-over", SessionJournalSchema.StatusRunning, At(2026, 12, 13, 22, 0), "Kept going", "prompt_submit"),
            Rec("waiting-over", SessionJournalSchema.StatusWaiting, At(2026, 12, 13, 23, 0), "Need a decision", "notification"),
            Rec("finished-before", SessionJournalSchema.StatusCompleted, At(2026, 12, 13, 18, 0), "Done Sunday", "stop"),
            Rec("quit-only", SessionJournalSchema.StatusCompleted, At(2026, 12, 13, 19, 0), "Already done", "stop"),
            Rec("quit-only", SessionJournalSchema.StatusIdle, At(2026, 12, 14, 9, 0), evt: "session_end"),
            Rec("started", SessionJournalSchema.StatusIdle, At(2026, 12, 14, 9, 30), evt: "session_start"));

        Assert.Contains(briefing.Sessions, s => s.Id == "s:running-over" && s.State == SessionJournalSchema.Unfinished);
        Assert.Contains(briefing.Sessions, s => s.Id == "s:waiting-over" && s.State == SessionJournalSchema.Waiting);
        Assert.Contains(briefing.Sessions, s => s.Id == "s:started" && s.State == SessionJournalSchema.Unfinished && s.Status == SessionJournalSchema.StatusIdle);
        Assert.DoesNotContain(briefing.Sessions, s => s.Id is "s:finished-before" or "s:quit-only");
    }

    [Fact]
    public void An_empty_day_is_a_valid_summary_with_zero_counts()
    {
        var briefing = Briefing(Rec("sunday", SessionJournalSchema.StatusCompleted, At(2026, 12, 13, 12, 0), "Not yesterday"));
        Assert.Empty(briefing.Sessions);
        Assert.Equal(0, briefing.Counts.Done);
        Assert.Equal(0, briefing.Counts.Unfinished);
        Assert.Equal(0, briefing.Counts.Waiting);
        Assert.False(briefing.Truncated);
        Assert.Equal("2026-12-14", briefing.Day);
        Assert.Equal(SessionJournalSchema.Version, briefing.Version);

        var json = SessionJournalSchema.Serialize(briefing);
        Assert.True(SessionJournalSchema.TryValidate(json, out var error), error);
    }

    [Fact]
    public void Quota_numbers_are_kept_and_credential_fields_are_rejected()
    {
        var quotas = new[]
        {
            new SessionJournalQuota("Claude Code", 42, 15, At(2026, 12, 15, 12, 0), null, "Pro")
        };
        var briefing = SessionJournalExtractor.Extract(
            [Rec("done", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 10, 0), "rotate the api token")],
            Morning,
            Kst,
            quotas);

        Assert.Equal("rotate the api token", briefing.Sessions[0].Summary);
        var json = SessionJournalSchema.Serialize(briefing);
        Assert.Contains("rotate the api token", json, StringComparison.Ordinal);
        Assert.True(SessionJournalSchema.TryValidate(json, out var error), error);
        Assert.False(SessionJournalSchema.IsSecretName("summary"));
        Assert.True(SessionJournalSchema.IsSecretName("accessToken"));
        Assert.True(SessionJournalSchema.IsSecretName("api_key"));

        Assert.False(SessionJournalSchema.TryValidate(json.Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal), out _));
        Assert.False(SessionJournalSchema.TryValidate(json.Replace("\"state\": \"done\"", "\"state\": \"blocked\"", StringComparison.Ordinal), out _));
        Assert.False(SessionJournalSchema.TryValidate(
            json.Replace("\"fiveHourPercent\": 42", "\"fiveHourPercent\": 150", StringComparison.Ordinal), out _));

        var withToken = json.Replace("\"version\": 1,", "\"version\": 1, \"token\": \"secret\",", StringComparison.Ordinal);
        Assert.False(SessionJournalSchema.TryValidate(withToken, out var tokenError));
        Assert.Contains("credential", tokenError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Truncation_keeps_waiting_sessions_ahead_of_finished_ones()
    {
        var records = new List<HookTrackingRecord>();
        for (var i = 0; i < 201; i++)
        {
            records.Add(Rec("done-" + i, SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 10, 0).AddMinutes(i), "done " + i));
        }

        records.Add(Rec("ask", SessionJournalSchema.StatusWaiting, At(2026, 12, 14, 18, 0), "A question", "notification"));

        var briefing = SessionJournalExtractor.Extract(records, Morning, Kst);
        Assert.True(briefing.Truncated);
        Assert.Equal(SessionJournalSchema.MaxSessions, briefing.Sessions.Count);
        Assert.Equal("s:ask", briefing.Sessions[0].Id);
        Assert.Equal(1, briefing.Counts.Waiting);
        Assert.True(SessionJournalSchema.TryValidate(SessionJournalSchema.Serialize(briefing), out var error), error);
    }

    [Fact]
    public void Publishing_writes_the_same_validated_summary_for_the_core_and_the_plugin()
    {
        var root = TempRoot();
        var statePath = Path.Combine(root, "state.json");
        try
        {
            var record = Rec("sess-1", SessionJournalSchema.StatusWaiting, At(2026, 12, 14, 18, 0), "Which file?", "notification");
            Assert.True(SessionJournalStore.TryAppend(statePath, record));
            var quotas = new[] { new SessionJournalQuota("Codex", 10, null, At(2026, 12, 15, 13, 0), null, null) };
            Assert.True(SessionJournalStore.TryPublish(statePath, quotas, Morning, Kst));

            var authoritative = File.ReadAllText(SessionJournalPaths.AuthoritativeSummary(statePath));
            var handedOff = File.ReadAllText(SessionJournalPaths.PluginSummary(statePath));
            Assert.Equal(authoritative, handedOff);
            Assert.True(SessionJournalSchema.TryValidate(authoritative, out var error), error);
            Assert.Contains("\"state\": \"waiting\"", authoritative, StringComparison.Ordinal);
            Assert.DoesNotContain("transcript", authoritative, StringComparison.OrdinalIgnoreCase);

            // A later hook must not wipe the quota block the app already published.
            Assert.True(SessionJournalStore.TryAppend(
                statePath,
                Rec("sess-1", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 19, 0), "Answered", "stop"),
                Morning,
                Kst));
            var after = File.ReadAllText(SessionJournalPaths.AuthoritativeSummary(statePath));
            Assert.Contains("Codex", after, StringComparison.Ordinal);
            Assert.Contains("\"state\": \"done\"", after, StringComparison.Ordinal);

            File.WriteAllText(SessionJournalPaths.PluginSummary(statePath), after.Replace("wt-1", "wt-evil", StringComparison.Ordinal));
            var place = SessionJournalNavigation.Find(statePath, "s:sess-1");
            Assert.NotNull(place);
            Assert.Equal("wt-1", place!.WorktreeId);
            Assert.Equal("proj-1", place.ProjectId);
            Assert.Equal("sess-1", place.SessionId);
            Assert.Null(SessionJournalNavigation.Find(statePath, "../state.json"));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public void Hook_apply_records_the_journal_and_a_drained_replay_does_not()
    {
        var root = TempRoot();
        var statePath = Path.Combine(root, "state.json");
        try
        {
            var harness = new BotHarnessService(Path.Combine(root, "bots"));
            var state = new WorkspaceStateService(
                new GitService(),
                SampleWorkspaceSeed.Create(botsRootDirectory: Path.Combine(root, "bots")),
                harness,
                new JsonAppStateStore(statePath));
            var project = state.GetAllProjects().First();
            var worktree = state.AddWorktree(new WorktreeCreateRequest(project.Id, "feat-briefing", "feat/briefing", Path: root));
            var started = At(2026, 12, 14, 10, 0);

            state.ApplyAgentHook(worktree.Id, AgentHookFacts.From("prompt_submit", "claude", "sess-brief", transcriptPath: "secret/transcript.jsonl", summary: null, started));
            using (SessionJournalRecording.Suppress())
            {
                state.ApplyAgentHook(worktree.Id, AgentHookFacts.From("notification", "claude", "sess-brief", null, "Which file?", started.AddHours(1)));
            }

            Assert.Equal(WorktreeRunStatus.Waiting, state.GetWorktree(worktree.Id)!.RunStatus);
            var activity = File.ReadAllText(SessionJournalPaths.ActivityFile(statePath));
            Assert.Contains("prompt_submit", activity, StringComparison.Ordinal);
            Assert.DoesNotContain("notification", activity, StringComparison.Ordinal);
            Assert.DoesNotContain("transcript", activity, StringComparison.OrdinalIgnoreCase);

            var captured = HookTracking.FromWorktree(
                state.GetWorktree(worktree.Id)!,
                project.Name,
                AgentHookFacts.From("stop", "claude", "sess-brief", "secret/transcript.jsonl", "done", started.AddHours(2)));
            Assert.NotNull(captured);
            Assert.DoesNotContain("transcript", JsonSerializer.Serialize(captured), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public void Opening_a_row_uses_the_authoritative_summary()
    {
        var root = TempRoot();
        var statePath = Path.Combine(root, "state.json");
        SessionJournalPlace? opened = null;
        var zone = TimeZoneInfo.Local;
        var now = DateTimeOffset.Now;
        var at = SessionJournalExtractor.WindowFor(now, zone).Start.AddHours(3);
        try
        {
            var record = Rec("sess-9", SessionJournalSchema.StatusCompleted, at, "Done");
            Assert.True(SessionJournalStore.TryAppend(statePath, record, now, zone));
            SessionJournalStore.UseStateFile(statePath);
            SessionJournalNavigation.Open = place => opened = place;

            Assert.True(SessionJournalNavigation.TryOpen("s:sess-9", out var error));
            Assert.Null(error);
            Assert.Equal("wt-1", opened!.WorktreeId);

            Assert.False(SessionJournalNavigation.TryOpen("s:missing", out error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Null(SessionJournalNavigation.Find(statePath, "s:a/b"));
        }
        finally
        {
            SessionJournalNavigation.Open = null;
            SessionJournalStore.UseStateFile(null);
            DeleteRoot(root);
        }
    }

    [Fact]
    public void A_session_id_that_looks_like_a_path_is_still_a_valid_summary_row()
    {
        var briefing = Briefing(Rec("a/b", SessionJournalSchema.StatusCompleted, At(2026, 12, 14, 10, 0), "ok"));
        Assert.Equal("s:a_b", briefing.Sessions[0].Id);
        Assert.Equal("a/b", briefing.Sessions[0].SessionId);
        Assert.True(SessionJournalSchema.TryValidate(SessionJournalSchema.Serialize(briefing), out var error), error);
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
        var pluginDir = Path.Combine(dir!.FullName, "src", "Pylon", "Assets", "plugins", "session-journal");
        var parsed = PluginManifestParser.ParseFile(pluginDir);
        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal("session-journal", parsed.Manifest!.Id);
        Assert.NotNull(parsed.Manifest.Card);
        Assert.Equal("ui/index.html", parsed.Manifest.Card!.Entry);
        Assert.Empty(parsed.Manifest.ToolRequirements);
        Assert.Empty(parsed.Manifest.ConfigFields);
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "pylon-journal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }
}
