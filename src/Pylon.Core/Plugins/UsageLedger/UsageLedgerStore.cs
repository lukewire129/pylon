using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pylon.Core.Plugins.UsageLedger;

/// <summary>
/// Where the usage summary lives. The place index stays next to the authoritative copy and is not
/// copied into the plugin folder. The summary is validated, then written twice: once for the core,
/// and once into the plugin's own data folder. Only usage numbers and short labels are in that file.
/// </summary>
public static class UsageLedgerPaths
{
    public const string PluginId = "usage-ledger";
    public const string SummaryFileName = "summary.json";
    public const string IndexFileName = "index.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string LedgerDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "usage-ledger");

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(LedgerDirectory(stateFilePath), SummaryFileName);

    public static string IndexFile(string stateFilePath) =>
        Path.Combine(LedgerDirectory(stateFilePath), IndexFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class UsageLedgerStore
{
    /// <summary>State file the running app publishes against. Null until the app sets it.</summary>
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    /// <summary>
    /// Builds the week from local transcripts and from quota numbers the caller already has.
    /// This does not read credential files and does not call a usage endpoint.
    /// </summary>
    public static bool TryPublish(
        string stateFilePath,
        string? userProfile,
        IReadOnlyList<UsageLedgerPlace> places,
        IReadOnlyList<UsageLedgerQuota>? quotas,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var home = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile;
        UsageLedgerFacts facts;
        try
        {
            facts = UsageLedgerScan.Collect(home, places, now, zone);
        }
        catch (IOException)
        {
            facts = new UsageLedgerFacts(false, false, []);
        }
        catch (UnauthorizedAccessException)
        {
            facts = new UsageLedgerFacts(false, false, []);
        }

        var built = UsageLedgerSchema.Build(facts, quotas, now, zone);
        var json = UsageLedgerSchema.Serialize(built.Summary);
        if (!UsageLedgerSchema.TryValidate(json, out _))
        {
            return false;
        }

        var indexJson = SerializeIndex(built.Places);
        return WithLock(stateFilePath, () =>
        {
            WriteAtomic(UsageLedgerPaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(UsageLedgerPaths.PluginSummary(stateFilePath), json);
            WriteAtomic(UsageLedgerPaths.IndexFile(stateFilePath), indexJson);
            return true;
        });
    }

    private static string SerializeIndex(IReadOnlyList<UsageLedgerIndexEntry> places)
    {
        var map = new Dictionary<string, IndexPlace>(StringComparer.Ordinal);
        foreach (var place in places)
        {
            if (!UsageLedgerSchema.IsId(place.Id) || !UsageLedgerSchema.IsPlaceId(place.ProjectId))
            {
                continue;
            }

            if (place.WorktreeId is not null && !UsageLedgerSchema.IsPlaceId(place.WorktreeId))
            {
                continue;
            }

            map[place.Id] = new IndexPlace(place.ProjectId, place.WorktreeId);
        }

        return JsonSerializer.Serialize(new IndexFile(UsageLedgerSchema.Version, map), IndexOptions);
    }

    private static readonly JsonSerializerOptions IndexOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = true
    };

    private sealed record IndexFile(int Version, Dictionary<string, IndexPlace> Places);

    private sealed record IndexPlace(string ProjectId, string? WorktreeId);

    private static void WriteAtomic(string path, string json)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    private static bool WithLock(string stateFilePath, Func<bool> action)
    {
        var directory = UsageLedgerPaths.LedgerDirectory(stateFilePath);
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, ".lock");
        try
        {
            using var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return action();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
