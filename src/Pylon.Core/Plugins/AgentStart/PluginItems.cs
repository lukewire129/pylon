using System.Text.Json;
using Pylon.Core.Plugins;

namespace Pylon.Core.Plugins.AgentStart;

/// <summary>Reads one item out of the items.json a plugin wrote. The page only ever sends an id; the data comes from here.</summary>
public static class PluginItems
{
    public static AgentStartItem? TryFind(string pluginId, string itemsFilePath, string itemId)
    {
        try
        {
            var info = new FileInfo(itemsFilePath);
            // The card stops at MaxFileBytes, but starting an agent only needs this one row.
            // Keep looking until MaxLookupBytes so a snapshot the page will not render does not fail the start.
            if (!info.Exists || info.Length > PluginItemsLimits.MaxLookupBytes || string.IsNullOrWhiteSpace(itemId))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(info.FullName));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var hostKind = Str(root, "host");
            var hostName = Str(root, "hostName");
            foreach (var el in items.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object || !string.Equals(Str(el, "id"), itemId, StringComparison.Ordinal))
                {
                    continue;
                }

                var kind = Str(el, "kind") == "pr" ? AgentStartKind.PullRequest : AgentStartKind.Issue;
                var labels = el.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
                    ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];

                // A plugin that watches several servers states the host per item; older snapshots only have the file-level one.
                var itemHost = Str(el, "host");
                var itemHostName = Str(el, "hostName");
                var rowHostKind = itemHost.Length > 0 ? itemHost : hostKind;
                var rowHostName = itemHostName.Length > 0 ? itemHostName : hostName;
                if (rowHostKind.Length == 0 || rowHostName.Length == 0 || Str(el, "repo").Length == 0
                    || !el.TryGetProperty("number", out var num) || !num.TryGetInt32(out var number) || number <= 0)
                {
                    return null;
                }

                return new AgentStartItem(
                    pluginId, itemId, kind, rowHostKind, rowHostName, Str(el, "repo"), number,
                    Str(el, "title"), Str(el, "author"), labels, Str(el, "url"), Str(el, "body"),
                    Bool(el, "draft"), Bool(el, "fromFork"), Str(el, "branch"), Str(el, "ci"), Str(el, "review"));
            }
        }
        catch
        {
            // Half-written or malformed file: treat as "not found".
        }

        return null;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
