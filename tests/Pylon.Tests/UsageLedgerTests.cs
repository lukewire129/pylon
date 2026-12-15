using Pylon.Core.Chat;
using Pylon.Core.Plugins.UsageLedger;

namespace Pylon.Tests;

public class UsageLedgerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;

    [Fact]
    public void A_cumulative_counter_is_not_added_to_its_last_turn_and_missing_cache_stays_missing()
    {
        const string line = """
            {"timestamp":"2026-12-14T01:00:00Z","payload":{"info":{"total_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":10},"last_token_usage":{"input_tokens":9999,"cached_input_tokens":1,"output_tokens":9999}}}}
            """;
        Assert.True(UsageLedgerRead.TryParse(line, out var snapshot));
        Assert.True(snapshot.Snapshot);
        Assert.Equal(60, snapshot.Input);
        Assert.Equal(10, snapshot.Output);
        Assert.Equal(40, snapshot.CacheRead);
        Assert.Null(snapshot.CacheCreate);

        const string fresh = """
            {"timestamp":"2026-12-14T02:00:00Z","message":{"usage":{"input_tokens":10,"cache_read_input_tokens":0,"output_tokens":2}}}
            """;
        Assert.True(UsageLedgerRead.TryParse(fresh, out var zeroCache));
        Assert.False(zeroCache.Snapshot);
        Assert.Equal(0, zeroCache.CacheRead);

        const string noCache = """
            {"timestamp":"2026-12-14T03:00:00Z","message":{"usage":{"input_tokens":15,"output_tokens":3,"access_token":"SECRET-LINE"}}}
            """;
        Assert.True(UsageLedgerRead.TryParse(noCache, out var missing));
        Assert.Null(missing.CacheRead);
        Assert.Equal(15, missing.Input);
        Assert.Equal(3, missing.Output);

        const string agy = """
            {"timestamp":"2026-12-15T08:00:00Z","type":"PLANNER_RESPONSE","model":"gemini","input_tokens":4592,"cache_read_tokens":55799,"output_tokens":472}
            """;
        Assert.True(UsageLedgerRead.TryParse(agy, out var agyLine));
        Assert.Equal(4592, agyLine.Input);
        Assert.Equal(55799, agyLine.CacheRead);
        Assert.Equal(472, agyLine.Output);
        Assert.False(UsageLedgerRead.TryParse("not-json", out _));
    }

    [Fact]
    public void An_id_is_a_hash_and_a_path_shaped_id_is_rejected()
    {
        var home = "/home/SECRETUSER/repo/session.jsonl";
        var id = UsageLedgerScan.IdFor("claude", home);
        Assert.Equal(id, UsageLedgerScan.IdFor("claude", home));
        Assert.NotEqual(id, UsageLedgerScan.IdFor("claude", home + "-other"));
        Assert.True(UsageLedgerSchema.IsId(id));
        Assert.DoesNotContain("SECRETUSER", id, StringComparison.Ordinal);
        Assert.False(UsageLedgerSchema.IsId(home));
        Assert.False(UsageLedgerSchema.IsId("../etc/passwd"));
        Assert.Null(UsageLedgerNavigation.Find(Path.GetTempPath(), "../etc/passwd"));
    }

    [Fact]
    public void Summary_hides_paths_and_cost_and_marks_a_spike_only_when_enough_places_are_compared()
    {
        var rows = new[]
        {
            Observed(Id('a'), 20_000, 0, cacheRead: 0, place: "alpha", projectId: "proj-a"),
            Observed(Id('b'), 20_000, 0, cacheRead: 0, place: "beta", projectId: "proj-b"),
            Observed(Id('c'), 20_000, 0, cacheRead: 0, place: "gamma", projectId: "proj-c"),
            Observed(Id('d'), 20_000, 0, cacheRead: 0, place: "delta", projectId: "proj-d"),
            Observed(Id('e'), 150_000, 50_000, cacheRead: 0, place: "/home/SECRETUSER/pylon", projectId: "proj-e")
        };
        var built = UsageLedgerSchema.Build(
            new UsageLedgerFacts(true, false, rows),
            [
                new UsageLedgerQuota("Claude Code", 50, null, Now.AddHours(2.5), null, "Pro"),
                new UsageLedgerQuota("codex", null, null, null, null, "sk-secret")
            ],
            Now,
            Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        Assert.Equal(2, built.Summary.Version);
        Assert.False(built.Summary.CostAvailable);
        Assert.DoesNotContain("SECRETUSER", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"path\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("projectId", json, StringComparison.Ordinal);
        Assert.DoesNotContain("proj-e", json, StringComparison.Ordinal);
        Assert.DoesNotContain(Id('e'), json, StringComparison.Ordinal);
        Assert.Equal(280_000, built.Summary.Totals.TotalCount);
        Assert.Equal(5, built.Summary.Totals.PlaceCount);
        Assert.Equal(4667, built.Summary.Pace.CountsPerHour);
        Assert.True(built.Summary.Spike.Available);
        Assert.Equal(5, built.Summary.Spike.ComparedCount);
        Assert.Equal(20_000, built.Summary.Spike.MedianCount);

        // Ten times the median place and most of the week: the one row that stands out.
        var spiked = Assert.Single(built.Summary.Places, row => row.Spike);
        Assert.Equal(UsageLedgerScan.PlaceIdFor("proj-e", null), spiked.Id);
        Assert.Equal("pylon", spiked.Place);
        Assert.Equal(200_000, spiked.TotalCount);
        Assert.False(spiked.CacheHeavy);
        Assert.Equal(4, built.Summary.Places.Count(row => !row.Spike));
        var claude = Assert.Single(built.Summary.Quotas, quota => quota.Agent == "claude");
        Assert.Equal(50, claude.FiveHourPercent);
        Assert.True(claude.FiveHourExhausts);
        Assert.NotNull(claude.FiveHourDepletesAt);
        Assert.Null(claude.SevenDayPercent);
        Assert.False(claude.SevenDayExhausts);
        var codex = Assert.Single(built.Summary.Quotas, quota => quota.Agent == "codex");
        Assert.Null(codex.FiveHourPercent);
        Assert.Null(codex.PlanName);

        // Four places, and one of them is the large one: still too few to compare, so no spike.
        var tooFew = UsageLedgerSchema.Build(
            new UsageLedgerFacts(true, false, rows.Skip(1).ToArray()),
            [],
            Now,
            Zone);
        Assert.Equal(4, tooFew.Summary.Places.Count);
        Assert.Contains(tooFew.Summary.Places, row => row.TotalCount == 200_000);
        Assert.False(tooFew.Summary.Spike.Available);
        Assert.Null(tooFew.Summary.Spike.MedianCount);
        Assert.Equal(4, tooFew.Summary.Spike.ComparedCount);
        Assert.DoesNotContain(tooFew.Summary.Places, row => row.Spike);
        Assert.True(UsageLedgerSchema.TryValidate(UsageLedgerSchema.Serialize(tooFew.Summary), out var tooFewError), tooFewError);

        // The same five places beside a week of usage that matched no place. The large place is still
        // ten times the median, but it is under a fifth of the week, so it is not a spike. The unmatched
        // row is the largest of all and is never marked: it is a remainder, not a work.
        var small = UsageLedgerSchema.Build(
            new UsageLedgerFacts(true, false, [.. rows, Observed(Id('f'), 2_000_000, 0, cacheRead: 0, place: "", projectId: null)]),
            [],
            Now,
            Zone);
        Assert.True(small.Summary.Spike.Available);
        Assert.Equal(5, small.Summary.Spike.ComparedCount);
        Assert.DoesNotContain(small.Summary.Places, row => row.Spike);
        Assert.Null(small.Summary.Places[0].Id);
        Assert.Equal(UsageLedgerSchema.UnknownPlace, small.Summary.Places[0].Place);
        Assert.True(UsageLedgerSchema.TryValidate(UsageLedgerSchema.Serialize(small.Summary), out var smallError), smallError);

        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"costAvailable\": false", "\"costAvailable\": true", StringComparison.Ordinal), out _));
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"weekStart\"", "\"accessToken\": \"x\", \"weekStart\"", StringComparison.Ordinal), out _));
        // A mark the counts do not support, and the older format, are both refused.
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"spike\": true", "\"spike\": false", StringComparison.Ordinal), out _));
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"version\": 2", "\"version\": 1", StringComparison.Ordinal), out _));
    }

    [Fact]
    public void A_spike_needs_enough_places_a_multiple_of_the_median_and_a_share_of_the_week()
    {
        Assert.True(UsageLedgerWeek.IsSpike(total: 300_000, median: 50_000, comparedCount: 5, weekTotal: 1_000_000));
        Assert.False(UsageLedgerWeek.IsSpike(total: 300_000, median: 50_000, comparedCount: 4, weekTotal: 1_000_000));
        Assert.False(UsageLedgerWeek.IsSpike(total: 300_000, median: 150_000, comparedCount: 5, weekTotal: 1_000_000));
        Assert.False(UsageLedgerWeek.IsSpike(total: 300_000, median: 50_000, comparedCount: 5, weekTotal: 2_000_000));
        Assert.False(UsageLedgerWeek.IsSpike(total: 90_000, median: 10_000, comparedCount: 5, weekTotal: 100_000));
        Assert.False(UsageLedgerWeek.IsSpike(total: 300_000, median: 0, comparedCount: 5, weekTotal: 1_000_000));
    }

    [Fact]
    public void Cache_reads_are_compared_with_everything_sent_and_need_a_share_of_the_week()
    {
        // An ordinary session: almost no new input beside a cache read thousands of times larger.
        // Against new input alone it passes any multiple. Against everything sent it is 92 percent.
        Assert.False(UsageLedgerWeek.IsCacheHeavy(400, 250_000, 3_000_000, 3_000_000));
        Assert.True(UsageLedgerWeek.IsCacheHeavy(600, 900_000, 60_000_000, 100_000_000));
        Assert.False(UsageLedgerWeek.IsCacheHeavy(600, 900_000, 60_000_000, 400_000_000));
        Assert.False(UsageLedgerWeek.IsCacheHeavy(100, 1_000, 900_000, 900_000));
        Assert.False(UsageLedgerWeek.IsCacheHeavy(600, null, null, 100_000_000));
        // An agent that reports cache reads but no cache writes is compared with input plus reads.
        Assert.True(UsageLedgerWeek.IsCacheHeavy(100_000, null, 9_900_000, 9_900_000));
        Assert.False(UsageLedgerWeek.IsCacheHeavy(1_000_000, null, 9_000_000, 9_000_000));

        var rows = new[]
        {
            Observed(Id('a'), 400, 9_000, cacheRead: 3_000_000, cacheCreate: 250_000, place: "ordinary", projectId: "proj-a"),
            Observed(Id('b'), 600, 20_000, cacheRead: 60_000_000, cacheCreate: 900_000, place: "long", projectId: "proj-b"),
            // Nearly all re-read, but a small part of the week's cache reads.
            Observed(Id('c'), 100, 2_000, cacheRead: 5_000_000, cacheCreate: 20_000, place: "minor", projectId: "proj-c"),
            // Nearly all re-read and a large part of the week, but it matched no place.
            Observed(Id('d'), 500, 5_000, cacheRead: 40_000_000, cacheCreate: 100_000, place: "", projectId: null),
            // No cache count in the log: unknown, not zero, and never marked.
            Observed(Id('e'), 50_000, 5_000, cacheRead: null, cacheCreate: null, place: "plain", projectId: "proj-e", agent: "codex")
        };
        var built = UsageLedgerSchema.Build(new UsageLedgerFacts(true, false, rows), [], Now, Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        Assert.Equal(108_000_000, built.Summary.Cache.ReadCount);
        Assert.Null(built.Summary.Totals.CacheReadCount);
        var heavy = Assert.Single(built.Summary.Places, row => row.CacheHeavy);
        Assert.Equal("long", heavy.Place);
        var plain = Assert.Single(built.Summary.Places, row => row.Place == "plain");
        Assert.Null(plain.CacheReadCount);
        Assert.Null(plain.Sessions[0].CacheReadCount);
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"cacheHeavy\": true", "\"cacheHeavy\": false", StringComparison.Ordinal), out _));
    }

    [Fact]
    public void Sessions_are_grouped_by_place_and_a_place_lists_only_its_largest_sessions()
    {
        var rows = new List<UsageLedgerObserved>();
        for (var i = 0; i < 12; i++)
        {
            rows.Add(Observed("ul_" + i.ToString("x20"), 1_000 + i, 10, cacheRead: 100, place: "pylon · fix-a", projectId: "proj-a", worktreeId: "wt-1", subagents: i == 11 ? 3 : 0));
        }

        rows.Add(Observed(Id('a'), 700, 0, cacheRead: 0, place: "pylon", projectId: "proj-a"));
        rows.Add(Observed(Id('b'), 300, 0, cacheRead: null, place: "", projectId: null, agent: "agy"));
        rows.Add(Observed(Id('c'), 200, 0, cacheRead: 0, place: "", projectId: null));
        // Ids the core could not look up again are not a registered place.
        rows.Add(Observed(Id('d'), 100, 0, cacheRead: 0, place: "odd", projectId: "../state"));

        var built = UsageLedgerSchema.Build(new UsageLedgerFacts(true, false, rows), [], Now, Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        Assert.False(built.Summary.Truncated);
        Assert.Equal(3, built.Summary.Places.Count);
        Assert.Equal(3, built.Summary.Totals.PlaceCount);
        Assert.Equal(16, built.Summary.Totals.SessionCount);

        var worktree = built.Summary.Places[0];
        Assert.Equal(UsageLedgerScan.PlaceIdFor("proj-a", "wt-1"), worktree.Id);
        Assert.Equal("pylon · fix-a", worktree.Place);
        Assert.Equal(12, worktree.SessionCount);
        Assert.Equal(12_186, worktree.TotalCount);
        Assert.Equal(1_200, worktree.CacheReadCount);
        Assert.Equal(12_186, worktree.DayCounts[0]);
        Assert.Equal(new[] { "claude" }, worktree.Agents);
        Assert.Equal(UsageLedgerSchema.MaxSessionsPerPlace, worktree.Sessions.Count);
        Assert.Equal(1_021, worktree.Sessions[0].TotalCount);
        Assert.Equal(3, worktree.Sessions[0].SubagentCount);
        Assert.Equal(worktree.Sessions.OrderByDescending(session => session.TotalCount).Select(session => session.TotalCount), worktree.Sessions.Select(session => session.TotalCount));

        var project = built.Summary.Places[1];
        Assert.Equal(UsageLedgerScan.PlaceIdFor("proj-a", null), project.Id);
        Assert.NotEqual(worktree.Id, project.Id);
        Assert.Equal(700, project.TotalCount);

        var unmatched = built.Summary.Places[2];
        Assert.Null(unmatched.Id);
        Assert.Equal(UsageLedgerSchema.UnknownPlace, unmatched.Place);
        Assert.Equal(3, unmatched.SessionCount);
        Assert.Equal(600, unmatched.TotalCount);
        Assert.Equal(new[] { "claude", "agy" }, unmatched.Agents);
        Assert.Equal(0, unmatched.CacheReadCount);

        // A place id is a hash, and a session has no id at all.
        Assert.True(UsageLedgerSchema.IsId(worktree.Id));
        Assert.DoesNotContain("proj-a", json, StringComparison.Ordinal);
        Assert.DoesNotContain("wt-1", json, StringComparison.Ordinal);
        Assert.DoesNotContain(Id('a'), json, StringComparison.Ordinal);
        Assert.Equal(2, built.Places.Count);
        Assert.Contains(built.Places, entry => entry.Id == worktree.Id && entry.ProjectId == "proj-a" && entry.WorktreeId == "wt-1");
        Assert.Contains(built.Places, entry => entry.Id == project.Id && entry.ProjectId == "proj-a" && entry.WorktreeId is null);

        // A label is not what makes a row the unmatched one, and a session cannot be more than its place.
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"id\": \"" + project.Id + "\"", "\"id\": null", StringComparison.Ordinal), out _));
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"sessionCount\": 12", "\"sessionCount\": 10", StringComparison.Ordinal), out _));
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace("\"place\": \"pylon\"", "\"place\": \"pylon\", \"path\": \"C:/repo\"", StringComparison.Ordinal), out _));

        // More places than the card shows: the largest stay, and the totals still cover the week.
        var many = Enumerable.Range(0, UsageLedgerSchema.MaxPlaces + 5)
            .Select(i => Observed("ul_" + i.ToString("x20"), 1_000 + i, 0, cacheRead: 0, place: "place " + i, projectId: "proj-" + i))
            .ToArray();
        var capped = UsageLedgerSchema.Build(new UsageLedgerFacts(true, false, many), [], Now, Zone);
        Assert.True(capped.Summary.Truncated);
        Assert.Equal(UsageLedgerSchema.MaxPlaces, capped.Summary.Places.Count);
        Assert.Equal(UsageLedgerSchema.MaxPlaces + 5, capped.Summary.Totals.PlaceCount);
        Assert.Equal(UsageLedgerSchema.MaxPlaces + 5, capped.Summary.Spike.ComparedCount);
        Assert.Equal(many.Sum(row => row.InputCount), capped.Summary.Totals.TotalCount);
        Assert.Equal(1_024, capped.Summary.Places[0].TotalCount);
        Assert.Equal(UsageLedgerSchema.MaxPlaces, capped.Places.Count);
        Assert.True(UsageLedgerSchema.TryValidate(UsageLedgerSchema.Serialize(capped.Summary), out var cappedError), cappedError);
    }

    [Fact]
    public void A_grok_quota_and_a_grok_session_keep_their_place_in_the_grouped_summary()
    {
        var rows = new[]
        {
            Observed(Id('a'), 1_000, 200, cacheRead: null, cacheCreate: null, place: "pylon", projectId: "proj-a", agent: "grok"),
            Observed(Id('b'), 500, 100, cacheRead: 0, place: "pylon", projectId: "proj-a")
        };
        var built = UsageLedgerSchema.Build(
            new UsageLedgerFacts(true, false, rows),
            [new UsageLedgerQuota("Grok Build", 12, 30, Now.AddHours(3), Now.AddDays(4), "SuperGrok")],
            Now,
            Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        var quota = Assert.Single(built.Summary.Quotas);
        Assert.Equal("grok", quota.Agent);
        Assert.Equal(12, quota.FiveHourPercent);
        Assert.Equal(30, quota.SevenDayPercent);
        Assert.Equal("SuperGrok", quota.PlanName);

        // Both agents worked in one place: one row, both agents named, each session under its own agent.
        var place = Assert.Single(built.Summary.Places);
        Assert.Equal(new[] { "claude", "grok" }, place.Agents);
        Assert.Equal(1_800, place.TotalCount);
        Assert.Equal("grok", place.Sessions[0].Agent);
        Assert.Equal(1_200, place.Sessions[0].TotalCount);
        Assert.Null(place.Sessions[0].CacheReadCount);
        Assert.Equal("claude", place.Sessions[1].Agent);
    }

    [Fact]
    public void Missing_local_sessions_stay_unavailable_and_quota_numbers_can_still_be_shown()
    {
        var built = UsageLedgerSchema.Build(
            new UsageLedgerFacts(false, false, []),
            [new UsageLedgerQuota("agy", null, 10, null, Now.AddDays(3), null)],
            Now,
            Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        Assert.False(built.Summary.UsageAvailable);
        Assert.False(built.Summary.CostAvailable);
        Assert.Empty(built.Summary.Places);
        Assert.Equal(0, built.Summary.Totals.TotalCount);
        Assert.Equal(0, built.Summary.Totals.PlaceCount);
        Assert.Null(built.Summary.Totals.CacheReadCount);
        Assert.Null(built.Summary.Cache.ReadCount);
        Assert.False(built.Summary.Pace.Available);
        Assert.Null(built.Summary.Quotas[0].FiveHourPercent);
        Assert.Equal(10, built.Summary.Quotas[0].SevenDayPercent);
        Assert.False(built.Summary.Quotas[0].SevenDayExhausts);
    }

    [Fact]
    public void Publish_passes_only_counts_and_keeps_the_place_index_out_of_the_plugin_folder()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(Path.GetTempPath(), "pylon-usage-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = Path.GetFullPath(Path.Combine(home, "SECRETUSER", "pylon"));
            Directory.CreateDirectory(repo);
            var encoded = ClaudeSessionCatalog.EncodeProjectDirectory(repo);
            var claudeDir = Path.Combine(home, ".claude", "projects", encoded);
            Directory.CreateDirectory(claudeDir);
            var claudeFile = Path.Combine(claudeDir, "session.jsonl");
            File.WriteAllText(claudeFile, string.Join('\n',
            [
                Usage("2026-12-13T12:00:00Z", 999, 999),
                Usage("2026-12-14T10:00:00Z", 10, 2, cacheRead: 0),
                Usage("2026-12-14T11:00:00Z", 15, 3, secret: "SECRET-LINE")
            ]));
            Touch(claudeFile);

            File.WriteAllText(Path.Combine(home, ".claude", ".credentials.json"), "{\"accessToken\":\"SECRET-OAUTH-VALUE\"}");
            var codexDir = Path.Combine(home, ".codex", "sessions");
            Directory.CreateDirectory(codexDir);
            File.WriteAllText(Path.Combine(home, ".codex", "auth.json"), "{\"access_token\":\"SECRET-CODEX-AUTH\"}");
            var skipped = Path.Combine(codexDir, "session-token.jsonl");
            File.WriteAllText(skipped, Usage("2026-12-14T09:00:00Z", 777777, 1));
            Touch(skipped);
            var codexFile = Path.Combine(codexDir, "rollout.jsonl");
            File.WriteAllText(codexFile, string.Join('\n',
            [
                Codex("2026-12-13T12:00:00Z", repo, input: 100, cached: 40, output: 10),
                Codex("2026-12-15T12:00:00Z", repo, input: 180, cached: 70, output: 25, lastInput: 9999)
            ]));
            Touch(codexFile);

            var stateFile = Path.Combine(stateDir, "state.json");
            Directory.CreateDirectory(stateDir);
            var places = new[] { new UsageLedgerPlace("proj-abc12345", null, "pylon", repo) };
            Assert.True(UsageLedgerStore.TryPublish(stateFile, home, places, quotas: null, Now, Zone));

            var pluginSummary = File.ReadAllText(UsageLedgerPaths.PluginSummary(stateFile));
            var coreSummary = File.ReadAllText(UsageLedgerPaths.AuthoritativeSummary(stateFile));
            Assert.Equal(coreSummary, pluginSummary);
            Assert.True(UsageLedgerSchema.TryValidate(pluginSummary, out var error), error);
            foreach (var secret in new[] { "SECRETUSER", "SECRET-OAUTH-VALUE", "SECRET-CODEX-AUTH", "SECRET-LINE", "777777", repo, ".credentials", "access_token", "projectId", "proj-abc12345" })
            {
                Assert.DoesNotContain(secret, pluginSummary, StringComparison.OrdinalIgnoreCase);
            }

            using var doc = System.Text.Json.JsonDocument.Parse(pluginSummary);
            var root = doc.RootElement;
            Assert.False(root.GetProperty("costAvailable").GetBoolean());
            Assert.True(root.GetProperty("usageAvailable").GetBoolean());
            Assert.Equal(95, root.GetProperty("totals").GetProperty("totalCount").GetInt64());
            Assert.Equal(65, root.GetProperty("totals").GetProperty("untimedCount").GetInt64());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, root.GetProperty("totals").GetProperty("cacheReadCount").ValueKind);
            var monday = root.GetProperty("days").EnumerateArray().First();
            Assert.Equal("2026-12-14", monday.GetProperty("date").GetString());
            Assert.Equal(30, monday.GetProperty("totalCount").GetInt64());
            // Both agents worked in the same registered folder, so the week is one place with two sessions.
            var place = Assert.Single(root.GetProperty("places").EnumerateArray());
            Assert.Equal("pylon", place.GetProperty("place").GetString());
            Assert.Equal(95, place.GetProperty("totalCount").GetInt64());
            Assert.Equal(2, place.GetProperty("sessionCount").GetInt32());
            Assert.Equal(new[] { "claude", "codex" }, place.GetProperty("agents").EnumerateArray().Select(agent => agent.GetString()).ToArray());
            Assert.Equal(30, place.GetProperty("dayCounts").EnumerateArray().First().GetInt64());
            // One Claude line had no cache count, so that session's is unknown. The place adds up what was reported.
            Assert.Equal(30, place.GetProperty("cacheReadCount").GetInt64());
            Assert.Equal(30, root.GetProperty("cache").GetProperty("readCount").GetInt64());
            var sessions = place.GetProperty("sessions").EnumerateArray().ToList();
            Assert.Equal(2, sessions.Count);
            Assert.Contains(sessions, row => row.GetProperty("agent").GetString() == "claude" && row.GetProperty("totalCount").GetInt64() == 30);
            Assert.Contains(sessions, row => row.GetProperty("agent").GetString() == "codex" && row.GetProperty("inputCount").GetInt64() == 50 && row.GetProperty("outputCount").GetInt64() == 15);
            Assert.All(sessions, row => Assert.False(row.TryGetProperty("id", out _)));
            Assert.False(root.GetProperty("spike").GetProperty("available").GetBoolean());
            Assert.Equal(1, root.GetProperty("spike").GetProperty("comparedCount").GetInt32());
            Assert.False(place.GetProperty("spike").GetBoolean());
            Assert.False(place.GetProperty("cacheHeavy").GetBoolean());

            var pluginDir = Path.GetDirectoryName(UsageLedgerPaths.PluginSummary(stateFile))!;
            Assert.Equal(new[] { "summary.json" }, Directory.GetFiles(pluginDir).Select(Path.GetFileName).OrderBy(name => name).ToArray());
            Assert.True(File.Exists(UsageLedgerPaths.IndexFile(stateFile)));
            var placeId = place.GetProperty("id").GetString();
            Assert.Equal(UsageLedgerScan.PlaceIdFor("proj-abc12345", null), placeId);
            var opened = UsageLedgerNavigation.Find(stateFile, placeId!);
            Assert.NotNull(opened);
            Assert.Equal("proj-abc12345", opened!.ProjectId);
            Assert.Null(opened.WorktreeId);
            Assert.Null(UsageLedgerNavigation.Find(stateFile, "ul_" + new string('e', 20)));
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
            if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true);
        }
    }

    [Fact]
    public void An_agy_transcript_keeps_cache_reads_beside_fresh_input()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-agy-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(Path.GetTempPath(), "pylon-usage-agy-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", "session.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{\"timestamp\":\"2026-12-15T08:00:00Z\",\"type\":\"PLANNER_RESPONSE\",\"input_tokens\":4592,\"cache_read_tokens\":55799,\"output_tokens\":472}");
            Touch(file);
            var stateFile = Path.Combine(stateDir, "state.json");
            Directory.CreateDirectory(stateDir);
            Assert.True(UsageLedgerStore.TryPublish(stateFile, home, [], quotas: null, Now, Zone));
            var json = File.ReadAllText(UsageLedgerPaths.PluginSummary(stateFile));
            Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var place = Assert.Single(doc.RootElement.GetProperty("places").EnumerateArray());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, place.GetProperty("id").ValueKind);
            Assert.Equal("알 수 없는 작업", place.GetProperty("place").GetString());
            Assert.Equal(55799, place.GetProperty("cacheReadCount").GetInt64());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, place.GetProperty("cacheCreateCount").ValueKind);
            Assert.False(place.GetProperty("cacheHeavy").GetBoolean());
            Assert.False(place.GetProperty("spike").GetBoolean());
            var session = Assert.Single(place.GetProperty("sessions").EnumerateArray());
            Assert.Equal("agy", session.GetProperty("agent").GetString());
            Assert.Equal(4592, session.GetProperty("inputCount").GetInt64());
            Assert.Equal(472, session.GetProperty("outputCount").GetInt64());
            Assert.Equal(55799, session.GetProperty("cacheReadCount").GetInt64());
            Assert.Equal(55799, doc.RootElement.GetProperty("cache").GetProperty("readCount").GetInt64());
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
            if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true);
        }
    }

    [Fact]
    public void An_agy_conversation_kept_in_four_forms_is_counted_once()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-agy-forms-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The layout Antigravity writes: the whole transcript, a "full" copy, and both again in chunks.
            var logs = Path.Combine(home, ".gemini", "antigravity-cli", "brain", "conv-1", ".system_generated", "logs");
            var first = AgyStep(0, "2026-12-15T08:00:00Z", 100, 10);
            var second = AgyStep(1, "2026-12-15T08:01:00Z", 200, 20);
            var files = new Dictionary<string, string>
            {
                [Path.Combine(logs, "transcript.jsonl")] = first + "\n" + second,
                [Path.Combine(logs, "transcript_full.jsonl")] = first + "\n" + second,
                [Path.Combine(logs, "chunks", "transcript", "00000000.jsonl")] = first,
                [Path.Combine(logs, "chunks", "transcript", "00000001.jsonl")] = second,
                [Path.Combine(logs, "chunks", "transcript_full", "00000000.jsonl")] = first + "\n" + second
            };
            foreach (var (path, text) in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                Touch(path);
            }

            var facts = UsageLedgerScan.Collect(home, [], Now, Zone);
            var session = Assert.Single(facts.Sessions);
            Assert.Equal("agy", session.Agent);
            Assert.Equal(300, session.InputCount);
            Assert.Equal(30, session.OutputCount);
            Assert.Equal(2, session.TurnCount);
            Assert.False(facts.Truncated);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_place_named_like_task_12_keeps_its_name_and_a_key_shaped_name_is_still_hidden()
    {
        Assert.Equal("task-12", UsageLedgerSchema.DisplayName("task-12"));
        Assert.Equal("pylon · desk-app", UsageLedgerSchema.DisplayName("pylon · desk-app"));
        Assert.Equal(UsageLedgerSchema.UnknownPlace, UsageLedgerSchema.DisplayName("sk-ant-api03-SECRET"));
        Assert.Equal(UsageLedgerSchema.UnknownPlace, UsageLedgerSchema.DisplayName("notes SK-live-SECRET"));
        Assert.Equal(UsageLedgerSchema.UnknownPlace, UsageLedgerSchema.DisplayName("pylon · sk-proj-SECRET"));

        var rows = new[]
        {
            Observed(Id('a'), 1000, 0, cacheRead: 0, place: "pylon · task-12", projectId: "proj-a"),
            Observed(Id('b'), 500, 0, cacheRead: 0, place: "sk-ant-api03-SECRET", projectId: "proj-b")
        };
        var built = UsageLedgerSchema.Build(new UsageLedgerFacts(true, false, rows), [], Now, Zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
        Assert.Equal("pylon · task-12", built.Summary.Places[0].Place);
        // The name is hidden, but the place is still a registered one that can be opened.
        Assert.Equal(UsageLedgerSchema.UnknownPlace, built.Summary.Places[1].Place);
        Assert.Equal(UsageLedgerScan.PlaceIdFor("proj-b", null), built.Summary.Places[1].Id);
        Assert.DoesNotContain("SECRET", json, StringComparison.Ordinal);
        Assert.False(UsageLedgerSchema.TryValidate(json.Replace(UsageLedgerSchema.UnknownPlace, "sk-ant-api03-SECRET", StringComparison.Ordinal), out _));
    }

    private static string AgyStep(int index, string createdAt, long input, long output) =>
        "{\"step_index\":" + index + ",\"source\":\"MODEL\",\"type\":\"PLANNER_RESPONSE\",\"status\":\"DONE\",\"created_at\":\"" + createdAt +
        "\",\"model\":\"gemini\",\"input_tokens\":" + input + ",\"cache_read_tokens\":0,\"output_tokens\":" + output + "}";

    [Fact]
    public void No_session_roots_means_the_card_is_unavailable_instead_of_zero()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-empty-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(Path.GetTempPath(), "pylon-usage-empty-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(home, ".credentials.json"), "{\"accessToken\":\"SECRET-ROOT\"}");
            var stateFile = Path.Combine(stateDir, "state.json");
            Directory.CreateDirectory(stateDir);
            Assert.True(UsageLedgerStore.TryPublish(stateFile, home, [], quotas: null, Now, Zone));
            var json = File.ReadAllText(UsageLedgerPaths.PluginSummary(stateFile));
            Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
            Assert.Contains("\"usageAvailable\": false", json, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET-ROOT", json, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
            if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true);
        }
    }

    [Fact]
    public void A_response_written_on_several_lines_or_copied_into_a_resumed_session_is_counted_once()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-repeat-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(home, ".claude", "projects", "C--repo");
            Directory.CreateDirectory(dir);

            // One response with three content blocks: each line repeats the same usage.
            // The second response has a line written mid-stream, with a smaller output count.
            var first = Path.Combine(dir, "first.jsonl");
            File.WriteAllText(first, string.Join('\n',
            [
                Response("2026-12-14T10:00:00Z", "msg_1", "req_1", 100, 50),
                Response("2026-12-14T10:00:01Z", "msg_1", "req_1", 100, 50),
                Response("2026-12-14T10:00:02Z", "msg_1", "req_1", 100, 50),
                Response("2026-12-14T10:05:00Z", "msg_2", "req_2", 10, 1),
                Response("2026-12-14T10:05:01Z", "msg_2", "req_2", 10, 5)
            ]));
            File.SetLastWriteTimeUtc(first, new DateTime(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc));

            // A resumed session starts with a copy of the first response, then adds its own.
            var resumed = Path.Combine(dir, "resumed.jsonl");
            File.WriteAllText(resumed, string.Join('\n',
            [
                Response("2026-12-14T10:00:00Z", "msg_1", "req_1", 100, 50),
                Response("2026-12-15T09:00:00Z", "msg_3", "req_3", 1, 1)
            ]));
            Touch(resumed);

            var facts = UsageLedgerScan.Collect(home, [], Now, Zone);
            Assert.True(facts.UsageAvailable);
            Assert.Equal(2, facts.Sessions.Count);
            Assert.Equal(111, facts.Sessions.Sum(session => session.InputCount));
            Assert.Equal(56, facts.Sessions.Sum(session => session.OutputCount));
            Assert.Equal(3, facts.Sessions.Sum(session => session.TurnCount));
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_sub_agent_is_counted_once_and_inside_the_session_that_started_it()
    {
        // The parent's tool-result line carries the usage of the sub-agent's last turn.
        // That turn is already in the sub-agent's own transcript.
        const string result = """
            {"timestamp":"2026-12-14T10:00:00Z","type":"user","message":{"role":"user","content":[{"type":"tool_result","content":"done"}]},"toolUseResult":{"status":"completed","agentId":"a1","totalTokens":1200,"usage":{"input_tokens":500,"cache_read_input_tokens":9000,"output_tokens":700}}}
            """;
        Assert.True(UsageLedgerRead.TryParse(result, out var parent));
        Assert.False(parent.HasUsage);
        Assert.Equal(0, parent.Input + parent.Output);

        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-subagent-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(home, ".claude", "projects", "C--repo");
            Directory.CreateDirectory(Path.Combine(dir, "parent", "subagents"));
            var parentFile = Path.Combine(dir, "parent.jsonl");
            File.WriteAllText(parentFile, string.Join('\n',
            [
                Response("2026-12-14T09:59:00Z", "msg_p", "req_p", 10, 2),
                result.Trim()
            ]));
            Touch(parentFile);
            var agentFile = Path.Combine(dir, "parent", "subagents", "agent-a1.jsonl");
            File.WriteAllText(agentFile, Response("2026-12-15T09:59:30Z", "msg_a", "req_a", 500, 700));
            Touch(agentFile);
            var otherFile = Path.Combine(dir, "other.jsonl");
            File.WriteAllText(otherFile, Response("2026-12-14T08:00:00Z", "msg_o", "req_o", 1, 1));
            Touch(otherFile);

            // The sub-agent's file is not a session of its own: its counts, its day, and its last
            // activity belong to the parent. A session without sub-agents is left as it is.
            var facts = UsageLedgerScan.Collect(home, [], Now, Zone);
            Assert.Equal(2, facts.Sessions.Count);
            var session = Assert.Single(facts.Sessions, row => row.SubagentCount == 1);
            Assert.Equal(510, session.InputCount);
            Assert.Equal(702, session.OutputCount);
            Assert.Equal(2, session.TurnCount);
            Assert.Equal(12, session.DayCounts[0]);
            Assert.Equal(1200, session.DayCounts[1]);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T09:59:30Z"), session.LastAt);
            var other = Assert.Single(facts.Sessions, row => row.SubagentCount == 0);
            Assert.Equal(2, other.InputCount + other.OutputCount);

            var built = UsageLedgerSchema.Build(facts, [], Now, Zone);
            var place = Assert.Single(built.Summary.Places);
            Assert.Equal(2, place.SessionCount);
            Assert.Equal(1, place.Sessions[0].SubagentCount);
            Assert.Equal(1212, place.Sessions[0].TotalCount);
            Assert.True(UsageLedgerSchema.TryValidate(UsageLedgerSchema.Serialize(built.Summary), out var error), error);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_large_transcript_with_non_ascii_text_is_read_as_head_and_tail_without_reading_the_tail_twice()
    {
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-large-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(home, ".claude", "projects", "C--repo");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "large.jsonl");

            // Each filler line is 3,009 bytes but only 1,009 characters, so the whole file is
            // fewer characters than the head's byte budget.
            var filler = "{\"text\":\"" + new string('한', 1000) + "\"}";
            using (var writer = new StreamWriter(file, append: false, new System.Text.UTF8Encoding(false)))
            {
                writer.NewLine = "\n";
                writer.WriteLine(Usage("2026-12-14T09:00:00Z", 1, 1));
                long written = 0;
                while (written <= UsageLedgerScan.HeadBytes + UsageLedgerScan.TailBytes)
                {
                    writer.WriteLine(filler);
                    written += System.Text.Encoding.UTF8.GetByteCount(filler) + 1;
                }

                writer.Write(Usage("2026-12-14T10:00:00Z", 10, 2));
            }

            Assert.True(new FileInfo(file).Length > UsageLedgerScan.HeadBytes + UsageLedgerScan.TailBytes);
            Touch(file);

            var facts = UsageLedgerScan.Collect(home, [], Now, Zone);
            Assert.True(facts.Truncated);
            var session = Assert.Single(facts.Sessions);
            Assert.Equal(11, session.InputCount);
            Assert.Equal(3, session.OutputCount);
            Assert.Equal(2, session.TurnCount);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void A_time_zone_id_with_parentheses_still_gets_a_summary()
    {
        // Four Windows ids look like this one. Mexico City is among them.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time (Mexico)");
        var stateDir = Path.Combine(Path.GetTempPath(), "pylon-usage-zone-state-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(Path.GetTempPath(), "pylon-usage-zone-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(home, ".claude", "projects"));
            Directory.CreateDirectory(stateDir);
            var stateFile = Path.Combine(stateDir, "state.json");
            Assert.True(UsageLedgerStore.TryPublish(stateFile, home, [], quotas: null, Now, zone));
            var json = File.ReadAllText(UsageLedgerPaths.PluginSummary(stateFile));
            Assert.True(UsageLedgerSchema.TryValidate(json, out var error), error);
            Assert.Contains("(Mexico)", json, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(home)) Directory.Delete(home, recursive: true);
            if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true);
        }
    }

    [Fact]
    public async Task Publishes_run_one_at_a_time_and_the_newest_request_runs_last()
    {
        var gate = new UsageLedgerPublishGate();
        var ran = new List<int>();
        var overlapped = false;
        var active = 0;
        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var wait = TimeSpan.FromSeconds(10);

        void Record(int number)
        {
            if (Interlocked.Increment(ref active) != 1)
            {
                overlapped = true;
            }

            lock (ran)
            {
                ran.Add(number);
            }

            Interlocked.Decrement(ref active);
        }

        _ = gate.Request(() =>
        {
            firstStarted.Set();
            releaseFirst.Wait(wait);
            Record(1);
        });
        Assert.True(firstStarted.Wait(wait));

        // Three more arrive while the first is still reading. Only the newest of them is worth running.
        _ = gate.Request(() => Record(2));
        _ = gate.Request(() => Record(3));
        var drained = gate.Request(() => Record(4));
        releaseFirst.Set();
        await drained.WaitAsync(wait);
        Assert.Equal(new[] { 1, 4 }, ran);

        // A pass that throws does not block the next one, and the gate runs again once it is idle.
        await gate.Request(() => throw new InvalidOperationException("scan failed")).WaitAsync(wait);
        await gate.Request(() => Record(5)).WaitAsync(wait);
        Assert.Equal(new[] { 1, 4, 5 }, ran);
        Assert.False(overlapped);
    }

    private static string Response(string timestamp, string messageId, string requestId, long input, long output) =>
        "{\"timestamp\":\"" + timestamp + "\",\"requestId\":\"" + requestId + "\",\"message\":{\"id\":\"" + messageId +
        "\",\"usage\":{\"input_tokens\":" + input + ",\"output_tokens\":" + output + "}}}";

    private static string Id(char fill) => "ul_" + new string(fill, 20);

    private static UsageLedgerObserved Observed(
        string id,
        long input,
        long output,
        long? cacheRead,
        string place = "pylon",
        string? projectId = "proj-test",
        string? worktreeId = null,
        long? cacheCreate = 0,
        string agent = "claude",
        int subagents = 0)
    {
        var days = new long[7];
        days[0] = input + output;
        return new UsageLedgerObserved(id, agent, place, projectId, worktreeId, input, output, cacheRead, cacheCreate, 1, Now, 0, days, subagents);
    }

    private static string Usage(string timestamp, long input, long output, long? cacheRead = null, string? secret = null)
    {
        var cache = cacheRead is null ? "" : ",\"cache_read_input_tokens\":" + cacheRead.Value;
        var extra = secret is null ? "" : ",\"access_token\":\"" + secret + "\"";
        return "{\"timestamp\":\"" + timestamp + "\",\"message\":{\"usage\":{\"input_tokens\":" + input + cache + ",\"output_tokens\":" + output + extra + "}}}";
    }

    private static string Codex(string timestamp, string cwd, long input, long cached, long output, long lastInput = 1)
    {
        var folder = System.Text.Json.JsonSerializer.Serialize(cwd);
        return "{\"timestamp\":\"" + timestamp + "\",\"cwd\":" + folder +
               ",\"payload\":{\"info\":{\"total_token_usage\":{\"input_tokens\":" + input +
               ",\"cached_input_tokens\":" + cached + ",\"output_tokens\":" + output +
               "},\"last_token_usage\":{\"input_tokens\":" + lastInput +
               ",\"cached_input_tokens\":0,\"output_tokens\":" + lastInput + "}}}}";
    }

    private static void Touch(string path) =>
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));
}
