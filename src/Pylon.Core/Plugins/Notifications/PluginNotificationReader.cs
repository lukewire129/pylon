using System.Globalization;
using System.Text.Json;

namespace Pylon.Core.Plugins.Notifications;

/// <summary>
/// Extracts notification candidates from a plugin's <c>items.json</c>.
/// Supports two contracts:
/// 1. Explicit <c>notifications[]</c> array (generic contract any plugin can emit).
/// 2. <c>items[]</c> rows carrying <c>firstSeenAt</c> (new PR/MR/issue) or <c>newComments &gt; 0</c> (new comment),
///    such as <c>repo-watch</c>.
/// </summary>
public static class PluginNotificationReader
{
    public static readonly TimeSpan FreshnessWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan FutureSkewTolerance = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<PluginNotification> ReadCandidates(
        string pluginId,
        string pluginName,
        string itemsFilePath,
        DateTimeOffset nowUtc)
    {
        try
        {
            var info = new FileInfo(itemsFilePath);
            if (!info.Exists || info.Length > PluginItemsLimits.MaxLookupBytes)
            {
                return [];
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(info.FullName));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            if (root.TryGetProperty("notifications", out var explicitEl) && explicitEl.ValueKind == JsonValueKind.Array)
            {
                return ReadExplicitNotifications(pluginId, pluginName, explicitEl, nowUtc);
            }

            if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                var fileHost = Str(root, "host");
                return ReadFromItems(pluginId, pluginName, fileHost, itemsEl, nowUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Mid-write or malformed file: skip until the next write.
        }

        return [];
    }

    private static List<PluginNotification> ReadExplicitNotifications(
        string pluginId,
        string pluginName,
        JsonElement array,
        DateTimeOffset nowUtc)
    {
        var results = new List<PluginNotification>();
        foreach (var el in array.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var dedupKey = Str(el, "id");
            var title = Str(el, "title");
            if (dedupKey.Length == 0 || title.Length == 0)
            {
                continue;
            }

            var createdAt = TryParseTimestamp(Str(el, "createdAt"))
                ?? TryParseTimestamp(Str(el, "timestamp"))
                ?? nowUtc;
            if (!IsFresh(createdAt, nowUtc))
            {
                continue;
            }

            var kindRaw = Str(el, "kind").ToLowerInvariant();
            var kind = ParseKind(kindRaw);
            var kindLabel = Str(el, "kindLabel");
            if (kindLabel.Length == 0)
            {
                kindLabel = DefaultKindLabel(kind, pluginName);
            }

            var subtitle = Str(el, "subtitle");
            if (subtitle.Length == 0)
            {
                subtitle = Str(el, "body");
            }

            var itemId = Str(el, "itemId");
            results.Add(new PluginNotification(
                Id: Guid.NewGuid().ToString("N"),
                PluginId: pluginId,
                PluginName: pluginName,
                DedupKey: dedupKey,
                Kind: kind,
                KindLabel: kindLabel,
                Title: title,
                Subtitle: subtitle,
                ItemId: itemId.Length > 0 ? itemId : null,
                CreatedAt: createdAt));
        }

        return results;
    }

    private static List<PluginNotification> ReadFromItems(
        string pluginId,
        string pluginName,
        string fileHost,
        JsonElement itemsArray,
        DateTimeOffset nowUtc)
    {
        var results = new List<PluginNotification>();
        foreach (var el in itemsArray.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var itemId = Str(el, "id");
            if (itemId.Length == 0)
            {
                continue;
            }

            var title = Str(el, "title");
            if (title.Length == 0)
            {
                title = itemId;
            }

            var author = Str(el, "author");
            var itemHost = Str(el, "host");
            var host = itemHost.Length > 0 ? itemHost : fileHost;
            var kindRaw = Str(el, "kind").ToLowerInvariant();

            if (TryParseTimestamp(Str(el, "firstSeenAt")) is { } firstSeen && IsFresh(firstSeen, nowUtc))
            {
                var kind = ParseKind(kindRaw);
                var kindLabel = kind switch
                {
                    PluginNotificationKind.PullRequest => string.Equals(host, "gitlab", StringComparison.OrdinalIgnoreCase) ? "MR" : "PR",
                    PluginNotificationKind.Issue => "이슈",
                    _ => pluginName
                };
                var subtitle = author.Length > 0 ? $"{itemId} · {author}" : itemId;
                results.Add(new PluginNotification(
                    Id: Guid.NewGuid().ToString("N"),
                    PluginId: pluginId,
                    PluginName: pluginName,
                    DedupKey: itemId,
                    Kind: kind,
                    KindLabel: kindLabel,
                    Title: title,
                    Subtitle: subtitle,
                    ItemId: itemId,
                    CreatedAt: firstSeen));
            }

            var newComments = Int(el, "newComments");
            if (newComments > 0 && TryParseTimestamp(Str(el, "newCommentAt")) is { } commentAt && IsFresh(commentAt, nowUtc))
            {
                var commentCount = Math.Max(Int(el, "commentCount"), newComments);
                var subtitle = $"{itemId} · 새 댓글 +{newComments}";
                results.Add(new PluginNotification(
                    Id: Guid.NewGuid().ToString("N"),
                    PluginId: pluginId,
                    PluginName: pluginName,
                    DedupKey: $"{itemId}#c:{commentCount}",
                    Kind: PluginNotificationKind.Comment,
                    KindLabel: "댓글",
                    Title: title,
                    Subtitle: subtitle,
                    ItemId: itemId,
                    CreatedAt: commentAt));
            }
        }

        return results;
    }

    private static bool IsFresh(DateTimeOffset timestamp, DateTimeOffset nowUtc)
    {
        var age = nowUtc - timestamp;
        return age <= FreshnessWindow && age >= -FutureSkewTolerance;
    }

    private static PluginNotificationKind ParseKind(string raw) => raw switch
    {
        "pr" or "mr" or "pull_request" or "merge_request" => PluginNotificationKind.PullRequest,
        "issue" => PluginNotificationKind.Issue,
        "comment" => PluginNotificationKind.Comment,
        _ => PluginNotificationKind.Info
    };

    private static string DefaultKindLabel(PluginNotificationKind kind, string pluginName) => kind switch
    {
        PluginNotificationKind.PullRequest => "PR",
        PluginNotificationKind.Issue => "이슈",
        PluginNotificationKind.Comment => "댓글",
        _ => pluginName
    };

    private static DateTimeOffset? TryParseTimestamp(string raw)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
