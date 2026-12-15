using System.Text.Json;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.Notifications;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Plugins;
using Xunit;

namespace Pylon.Tests;

public sealed class PluginNotificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-notif-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private sealed class FakeToastNotifier : IWindowsToastNotifier
    {
        public List<PluginNotification> Shown { get; } = [];
        public List<(string PluginId, string PluginName, int Remaining)> Summaries { get; } = [];

        public event Action<string, string?, string?>? Activated;

        public void Show(PluginNotification notification) => Shown.Add(notification);

        public void ShowSummary(string pluginId, string pluginName, int remainingCount)
            => Summaries.Add((pluginId, pluginName, remainingCount));

        public void SimulateClick(string pluginId, string? itemId, string? notificationId)
            => Activated?.Invoke(pluginId, itemId, notificationId);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Invoke(Action action) => action();
    }

    [Fact]
    public void Boolean_config_fields_parse_validate_and_roundtrip()
    {
        var pluginDir = Path.Combine(_root, "plugins", "demo");
        var dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(pluginDir);

        var manifestJson = """
            {
              "pylon": 1,
              "id": "demo",
              "name": "Demo",
              "run": { "command": "node", "args": ["main.js"] },
              "config": [
                { "key": "notifyPr", "label": "PR 알림", "type": "boolean", "default": true },
                { "key": "notifyIssue", "label": "이슈 알림", "type": "boolean", "default": false }
              ]
            }
            """;

        var parsed = PluginManifestParser.Parse(manifestJson, pluginDir);
        Assert.True(parsed.IsValid, parsed.Error);
        var manifest = parsed.Manifest!;
        Assert.Equal(2, manifest.ConfigFields.Count);
        Assert.Equal(PluginConfigFieldType.Boolean, manifest.ConfigFields[0].Type);
        Assert.Equal("true", manifest.ConfigFields[0].Default);
        Assert.Equal("false", manifest.ConfigFields[1].Default);

        var defaults = PluginConfig.Load(manifest, dataDir);
        Assert.Equal("true", defaults["notifyPr"]);
        Assert.Equal("false", defaults["notifyIssue"]);

        var updated = new Dictionary<string, string>
        {
            ["notifyPr"] = "false",
            ["notifyIssue"] = "true"
        };
        Assert.Empty(PluginConfig.Validate(manifest, updated));
        PluginConfig.Save(manifest, dataDir, updated);

        var reloaded = PluginConfig.Load(manifest, dataDir);
        Assert.Equal("false", reloaded["notifyPr"]);
        Assert.Equal("true", reloaded["notifyIssue"]);

        var bad = new Dictionary<string, string> { ["notifyPr"] = "maybe" };
        Assert.Contains("notifyPr", PluginConfig.Validate(manifest, bad).Keys);
    }

    [Fact]
    public void Repo_watch_manifest_in_workspace_is_valid_with_notification_config()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoWatchDir = null;
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "plugins", "repo-watch");
            if (File.Exists(Path.Combine(candidate, "plugin.json")))
            {
                repoWatchDir = candidate;
                break;
            }
        }

        Assert.NotNull(repoWatchDir);
        var parsed = PluginManifestParser.ParseFile(repoWatchDir!);
        Assert.True(parsed.IsValid, parsed.Error);
        var keys = parsed.Manifest!.ConfigFields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("sources", keys);
        Assert.Contains("notifyPr", keys);
        Assert.Contains("notifyIssue", keys);
        Assert.Contains("notifyComment", keys);
        Assert.Contains("notifyToast", keys);
        Assert.Contains("quietHoursStart", keys);
        Assert.Contains("quietHoursEnd", keys);
    }

    [Fact]
    public void Quiet_hours_handles_daytime_and_overnight_windows()
    {
        var overnight = PluginNotificationSettings.FromConfig(new Dictionary<string, string>
        {
            ["quietHoursStart"] = "22:00",
            ["quietHoursEnd"] = "08:00"
        });
        Assert.True(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 23, 30, 0, TimeSpan.FromHours(9))));
        Assert.True(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 23, 30, 0, TimeSpan.Zero)));
        Assert.True(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 7, 59, 0, TimeSpan.FromHours(9))));
        Assert.False(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.FromHours(9))));
        Assert.False(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.FromHours(9))));
        Assert.False(overnight.IsQuietHours(new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero)));

        var daytime = PluginNotificationSettings.FromConfig(new Dictionary<string, string>
        {
            ["quietHoursStart"] = "12:00",
            ["quietHoursEnd"] = "13:30"
        });
        Assert.True(daytime.IsQuietHours(new DateTimeOffset(2026, 12, 15, 12, 15, 0, TimeSpan.FromHours(9))));
        Assert.False(daytime.IsQuietHours(new DateTimeOffset(2026, 12, 15, 13, 30, 0, TimeSpan.FromHours(9))));
    }

    [Fact]
    public void ProcessItemsFile_deduplicates_across_polls_and_restarts_and_ignores_baseline()
    {
        var dataDir = Path.Combine(_root, "plugin-data");
        var itemsPath = Path.Combine(dataDir, "repo-watch", "items.json");
        Directory.CreateDirectory(Path.GetDirectoryName(itemsPath)!);

        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(9));
        var freshIso = now.ToUniversalTime().ToString("O");
        var staleIso = now.AddHours(-30).ToUniversalTime().ToString("O");

        File.WriteAllText(itemsPath, JsonSerializer.Serialize(new
        {
            schema = 1,
            host = "github",
            items = new object[]
            {
                new { id = "org/app#1", kind = "pr", title = "Baseline PR", author = "alice", firstSeenAt = (string?)null, newComments = 0, commentCount = 0 },
                new { id = "org/app#2", kind = "pr", title = "Old PR", author = "bob", firstSeenAt = staleIso, newComments = 0, commentCount = 0 },
                new { id = "org/app#3", kind = "pr", title = "New PR", author = "carol", firstSeenAt = freshIso, newComments = 0, commentCount = 0 },
                new { id = "org/app#4", kind = "issue", title = "New Issue", author = "dave", firstSeenAt = freshIso, newComments = 2, newCommentAt = freshIso, commentCount = 5 }
            }
        }));

        var toast1 = new FakeToastNotifier();
        var ev = new PluginItemsFileChangedEvent("repo-watch", "레포지토리 알림", itemsPath, new Dictionary<string, string>());

        using (var svc1 = new PluginNotificationService(toast1, dataDir, () => now))
        {
            svc1.ProcessItemsFile(ev);

            // Baseline (#1) and stale (#2) are ignored; #3 PR, #4 Issue, and #4 comment (+2) notify.
            Assert.Equal(3, svc1.Notifications.Count);
            Assert.Equal(3, svc1.UnreadCount);
            Assert.Equal(3, toast1.Shown.Count);

            // Second poll with identical file -> 0 duplicates.
            svc1.ProcessItemsFile(ev);
            Assert.Equal(3, svc1.Notifications.Count);
            Assert.Equal(3, toast1.Shown.Count);
        }

        // Restart service with persisted notified.json -> still 0 duplicates.
        var toast2 = new FakeToastNotifier();
        using (var svc2 = new PluginNotificationService(toast2, dataDir, () => now))
        {
            svc2.ProcessItemsFile(ev);
            Assert.Empty(svc2.Notifications);
            Assert.Empty(toast2.Shown);
        }
    }

    [Fact]
    public void Kind_toggles_and_quiet_hours_filter_notifications_and_toasts()
    {
        var dataDir = Path.Combine(_root, "plugin-data");
        var itemsPath = Path.Combine(dataDir, "repo-watch", "items.json");
        Directory.CreateDirectory(Path.GetDirectoryName(itemsPath)!);

        var quietNow = new DateTimeOffset(2026, 12, 15, 23, 0, 0, TimeSpan.FromHours(9));
        var freshIso = quietNow.ToUniversalTime().ToString("O");

        File.WriteAllText(itemsPath, JsonSerializer.Serialize(new
        {
            schema = 1,
            host = "gitlab",
            items = new object[]
            {
                new { id = "grp/proj#!10", kind = "pr", title = "New MR", author = "alice", firstSeenAt = freshIso, newComments = 0, commentCount = 0 },
                new { id = "grp/proj#11", kind = "issue", title = "Muted Issue", author = "bob", firstSeenAt = freshIso, newComments = 0, commentCount = 0 }
            }
        }));

        var toast = new FakeToastNotifier();
        var config = new Dictionary<string, string>
        {
            ["notifyPr"] = "true",
            ["notifyIssue"] = "false",
            ["notifyToast"] = "true",
            ["quietHoursStart"] = "22:00",
            ["quietHoursEnd"] = "08:00"
        };

        using var svc = new PluginNotificationService(toast, dataDir, () => quietNow);
        svc.ProcessItemsFile(new PluginItemsFileChangedEvent("repo-watch", "레포지토리 알림", itemsPath, config));

        // Only MR passed kind filter; toast was suppressed due to quiet hours.
        var only = Assert.Single(svc.Notifications);
        Assert.Equal("MR", only.KindLabel);
        Assert.Equal("grp/proj#!10", only.ItemId);
        Assert.Empty(toast.Shown);
    }

    [Fact]
    public void Burst_of_more_than_three_items_batches_remaining_into_summary_toast()
    {
        var dataDir = Path.Combine(_root, "plugin-data");
        var itemsPath = Path.Combine(dataDir, "repo-watch", "items.json");
        Directory.CreateDirectory(Path.GetDirectoryName(itemsPath)!);

        var now = new DateTimeOffset(2026, 12, 15, 11, 0, 0, TimeSpan.FromHours(9));
        var freshIso = now.ToUniversalTime().ToString("O");
        var items = Enumerable.Range(1, 5)
            .Select(n => new { id = $"org/repo#{n}", kind = "pr", title = $"PR {n}", author = "dev", firstSeenAt = freshIso, newComments = 0, commentCount = 0 })
            .ToArray();
        File.WriteAllText(itemsPath, JsonSerializer.Serialize(new { schema = 1, host = "github", items }));

        var toast = new FakeToastNotifier();
        using var svc = new PluginNotificationService(toast, dataDir, () => now);
        svc.ProcessItemsFile(new PluginItemsFileChangedEvent("repo-watch", "레포지토리 알림", itemsPath, new Dictionary<string, string>()));

        Assert.Equal(5, svc.Notifications.Count);
        Assert.Equal(2, toast.Shown.Count);
        var summary = Assert.Single(toast.Summaries);
        Assert.Equal("repo-watch", summary.PluginId);
        Assert.Equal(3, summary.Remaining);
    }

    [Fact]
    public void Toast_click_and_queue_viewmodel_navigate_and_mark_read()
    {
        var dataDir = Path.Combine(_root, "plugin-data");
        var toast = new FakeToastNotifier();
        using var svc = new PluginNotificationService(toast, dataDir);
        using var vm = new NotificationQueueViewModel(svc, new ImmediateDispatcher());

        var navigated = new List<(string PluginId, string? ItemId)>();
        svc.NavigateRequested += (pluginId, itemId) => navigated.Add((pluginId, itemId));

        var n = new PluginNotification(
            Id: "notif-1",
            PluginId: "repo-watch",
            PluginName: "레포지토리 알림",
            DedupKey: "org/repo#99",
            Kind: PluginNotificationKind.PullRequest,
            KindLabel: "PR",
            Title: "Fix notifications",
            Subtitle: "org/repo#99 · alice",
            ItemId: "org/repo#99",
            CreatedAt: DateTimeOffset.UtcNow);

        Assert.True(svc.Enqueue(n));
        Assert.Equal(1, vm.UnreadCount);
        Assert.True(vm.HasUnread);
        Assert.Single(vm.Items);

        toast.SimulateClick("repo-watch", "org/repo#99", "notif-1");

        Assert.Equal(0, vm.UnreadCount);
        Assert.False(vm.HasUnread);
        var nav = Assert.Single(navigated);
        Assert.Equal("repo-watch", nav.PluginId);
        Assert.Equal("org/repo#99", nav.ItemId);

        vm.ClearAllCommand.Execute(null);
        Assert.Empty(vm.Items);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public void Generic_explicit_notifications_array_is_supported_for_other_plugins()
    {
        var dataDir = Path.Combine(_root, "plugin-data");
        var itemsPath = Path.Combine(dataDir, "session-journal", "items.json");
        Directory.CreateDirectory(Path.GetDirectoryName(itemsPath)!);

        var now = new DateTimeOffset(2026, 12, 15, 11, 0, 0, TimeSpan.FromHours(9));
        File.WriteAllText(itemsPath, JsonSerializer.Serialize(new
        {
            notifications = new[]
            {
                new
                {
                    id = "evt-agent-done-1",
                    kind = "info",
                    kindLabel = "완료",
                    title = "Claude 작업이 완료되었습니다",
                    body = "worktree-feature-1",
                    itemId = "wt-1",
                    createdAt = now.ToUniversalTime().ToString("O")
                }
            }
        }));

        var toast = new FakeToastNotifier();
        using var svc = new PluginNotificationService(toast, dataDir, () => now);
        svc.ProcessItemsFile(new PluginItemsFileChangedEvent("session-journal", "세션 브리핑", itemsPath, new Dictionary<string, string>()));

        var item = Assert.Single(svc.Notifications);
        Assert.Equal("완료", item.KindLabel);
        Assert.Equal("wt-1", item.ItemId);
        Assert.Single(toast.Shown);
    }
}
