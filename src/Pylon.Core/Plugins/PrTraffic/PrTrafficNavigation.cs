using Pylon.Core.Plugins.AgentStart;

namespace Pylon.Core.Plugins.PrTraffic;

/// <summary>
/// The card window calls this. The page only sends an id. The row is read again from the summary the core wrote.
/// </summary>
public static class PrTrafficNavigation
{
    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

    public static PrTrafficRow? TryRow(string? id)
    {
        if (!PrTrafficRules.IsId(id) || string.IsNullOrWhiteSpace(PrTrafficStore.ConfiguredStateFile))
        {
            return null;
        }

        try
        {
            var path = PrTrafficPaths.AuthoritativeSummary(PrTrafficStore.ConfiguredStateFile);
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            if (!PrTrafficSchema.TryValidate(json, out _))
            {
                return null;
            }

            var summary = PrTrafficSchema.Deserialize(json);
            return summary?.PullRequests.FirstOrDefault(row => string.Equals(row.Id, id, StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static AgentStartItem? TryItem(string? id)
    {
        var row = TryRow(id);
        if (!PrTrafficStart.MayOffer(row) || row is null)
        {
            return null;
        }

        return new AgentStartItem(
            PrTrafficPaths.PluginId,
            row.Id,
            AgentStartKind.PullRequest,
            row.Host,
            row.HostName,
            row.Repo,
            row.Number,
            row.Title,
            row.Author,
            [],
            row.Url ?? string.Empty,
            row.Note,
            row.Draft,
            row.FromFork,
            row.Branch,
            row.Ci,
            row.Review);
    }

    /// <summary>The https URL for this id, or null when the summary has no safe link.</summary>
    public static string? TryOpenUrl(string? id)
    {
        var row = TryRow(id);
        if (row is null || !PrTrafficRules.IsSafeUrl(row.Url, row.HostName))
        {
            return null;
        }

        return row.Url;
    }
}
