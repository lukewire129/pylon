using System.Globalization;
using System.Text.Json;

namespace Pylon.Core.Plugins;

/// <summary>
/// How large a plugin <c>items.json</c> may be. The card cap used to be copied in three readers,
/// and each one treated a larger file as "no data": an empty card, a badge of 0, and a failed agent start.
/// </summary>
public static class PluginItemsLimits
{
    /// <summary>The card page is not given a file larger than this.</summary>
    public const long MaxFileBytes = 5L * 1024 * 1024;

    /// <summary>
    /// Badge counts and single-item lookups still read a file the card will not render, up to this ceiling.
    /// The reported failure was about 10.6 MiB (three repositories of Korean bodies). This stays above that
    /// and stops before a runaway file is loaded whole.
    /// </summary>
    public const long MaxLookupBytes = 32L * 1024 * 1024;

    public static string CardOversizeMessage(long lengthBytes)
    {
        var limitMb = MaxFileBytes / (1024d * 1024d);
        var actualMb = lengthBytes / (1024d * 1024d);
        return string.Format(
            CultureInfo.InvariantCulture,
            "플러그인 데이터(items.json)가 {0:0.#}MB 한도를 초과하여 카드를 표시할 수 없습니다 (현재 {1:0.00}MB). 플러그인이 더 작은 목록을 쓰면 다시 표시됩니다.",
            limitMb,
            actualMb);
    }
}

public enum PluginItemsCardStatus
{
    /// <summary>The plugin has not written a file yet. The card keeps its waiting state.</summary>
    Missing,

    /// <summary>JSON the card page can render.</summary>
    Ready,

    /// <summary>Larger than <see cref="PluginItemsLimits.MaxFileBytes"/>. <see cref="PluginItemsCardLoad.ErrorMessage"/> explains it.</summary>
    Oversize,

    /// <summary>Half-written or not JSON. The card keeps whatever it already shows.</summary>
    Unreadable,
}

/// <summary>What the card window should do with one items.json.</summary>
public sealed record PluginItemsCardLoad(PluginItemsCardStatus Status, string? Json, string? ErrorMessage)
{
    public static PluginItemsCardLoad Missing { get; } = new(PluginItemsCardStatus.Missing, null, null);

    public static PluginItemsCardLoad Unreadable { get; } = new(PluginItemsCardStatus.Unreadable, null, null);

    public static PluginItemsCardLoad Ready(string json) => new(PluginItemsCardStatus.Ready, json, null);

    public static PluginItemsCardLoad Oversize(string message) => new(PluginItemsCardStatus.Oversize, null, message);
}

/// <summary>Reads items.json for the card, the sidebar badge, and (via <c>PluginItems</c>) a single agent-start row.</summary>
public static class PluginItemsFile
{
    public static PluginItemsCardLoad LoadForCard(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return PluginItemsCardLoad.Missing;
            }

            if (info.Length > PluginItemsLimits.MaxFileBytes)
            {
                return PluginItemsCardLoad.Oversize(PluginItemsLimits.CardOversizeMessage(info.Length));
            }

            var json = File.ReadAllText(info.FullName);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return PluginItemsCardLoad.Unreadable;
            }

            return PluginItemsCardLoad.Ready(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return PluginItemsCardLoad.Unreadable;
        }
    }

    /// <summary>
    /// The <c>badgeCount</c> field, or 0 when the file is a JSON object without one.
    /// Null means "do not change the badge": the file is past <see cref="PluginItemsLimits.MaxLookupBytes"/> or is not readable JSON.
    /// A file the card refuses to render is still read, so an oversized snapshot does not zero the sidebar.
    /// </summary>
    public static int? TryReadBadgeCount(FileInfo info)
    {
        if (!info.Exists || info.Length > PluginItemsLimits.MaxLookupBytes)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(info.FullName));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("badgeCount", out var el)
                && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var count))
            {
                return Math.Max(0, count);
            }

            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}
