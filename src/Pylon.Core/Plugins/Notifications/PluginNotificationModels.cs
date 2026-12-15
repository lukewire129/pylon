using System.Globalization;

namespace Pylon.Core.Plugins.Notifications;

public enum PluginNotificationKind
{
    PullRequest,
    Issue,
    Comment,
    Info
}

/// <summary>One item in Pylon's core notification queue (usable by plugins and future core events alike).</summary>
public sealed record PluginNotification(
    string Id,
    string PluginId,
    string PluginName,
    string DedupKey,
    PluginNotificationKind Kind,
    string KindLabel,
    string Title,
    string Subtitle,
    string? ItemId,
    DateTimeOffset CreatedAt,
    bool IsRead = false);

/// <summary>Raised by <see cref="PluginService"/> when a running plugin writes a new <c>items.json</c>.</summary>
public sealed record PluginItemsFileChangedEvent(
    string PluginId,
    string PluginName,
    string ItemsFilePath,
    IReadOnlyDictionary<string, string> Config);

/// <summary>Platform adapter that displays native Windows toast notifications.</summary>
public interface IWindowsToastNotifier
{
    /// <summary>Raised when the user clicks a Windows toast: (pluginId, itemId, notificationId).</summary>
    event Action<string, string?, string?>? Activated;

    void Show(PluginNotification notification);
    void ShowSummary(string pluginId, string pluginName, int remainingCount);
}

/// <summary>Notification preferences read from a plugin's manifest-driven <c>config.json</c>.</summary>
public sealed record PluginNotificationSettings(
    bool NotifyPr = true,
    bool NotifyIssue = true,
    bool NotifyComment = true,
    bool NotifyToast = true,
    TimeOnly? QuietHoursStart = null,
    TimeOnly? QuietHoursEnd = null)
{
    public const string KeyNotifyPr = "notifyPr";
    public const string KeyNotifyIssue = "notifyIssue";
    public const string KeyNotifyComment = "notifyComment";
    public const string KeyNotifyToast = "notifyToast";
    public const string KeyQuietHoursStart = "quietHoursStart";
    public const string KeyQuietHoursEnd = "quietHoursEnd";

    public static PluginNotificationSettings FromConfig(IReadOnlyDictionary<string, string>? config)
    {
        if (config is null || config.Count == 0)
        {
            return new PluginNotificationSettings();
        }

        return new PluginNotificationSettings(
            NotifyPr: ReadBool(config, KeyNotifyPr, defaultValue: true),
            NotifyIssue: ReadBool(config, KeyNotifyIssue, defaultValue: true),
            NotifyComment: ReadBool(config, KeyNotifyComment, defaultValue: true),
            NotifyToast: ReadBool(config, KeyNotifyToast, defaultValue: true),
            QuietHoursStart: ReadTime(config, KeyQuietHoursStart),
            QuietHoursEnd: ReadTime(config, KeyQuietHoursEnd));
    }

    public bool IsKindEnabled(PluginNotificationKind kind) => kind switch
    {
        PluginNotificationKind.PullRequest => NotifyPr,
        PluginNotificationKind.Issue => NotifyIssue,
        PluginNotificationKind.Comment => NotifyComment,
        _ => true
    };

    /// <summary>
    /// True when <paramref name="localTime"/> falls inside [QuietHoursStart, QuietHoursEnd).
    /// Supports overnight ranges such as 22:00..08:00.
    /// </summary>
    public bool IsQuietHours(DateTimeOffset localTime)
    {
        if (QuietHoursStart is not { } start || QuietHoursEnd is not { } end || start == end)
        {
            return false;
        }

        var now = TimeOnly.FromDateTime(localTime.LocalDateTime);
        return start < end
            ? now >= start && now < end
            : now >= start || now < end;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, string> config, string key, bool defaultValue)
    {
        if (!config.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return defaultValue;
    }

    public static TimeOnly? ReadTime(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var raw) ? TryParseTime(raw) : null;

    public static TimeOnly? TryParseTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        return TimeOnly.TryParseExact(trimmed, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : null;
    }
}
