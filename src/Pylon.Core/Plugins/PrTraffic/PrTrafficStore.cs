using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pylon.Core.Plugins.Catalog;

namespace Pylon.Core.Plugins.PrTraffic;

/// <summary>
/// Where the pull-request summary lives. The previous-light file (with the "newly red" marks) stays next to
/// the authoritative copy and is not copied into the plugin folder. The summary is validated, then written
/// for the core and again into the plugin data folder.
/// </summary>
public static class PrTrafficPaths
{
    public const string PluginId = "pr-traffic";
    public const string SummaryFileName = "summary.json";
    public const string SeenFileName = "seen.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string TrafficDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "pr-traffic");

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(TrafficDirectory(stateFilePath), SummaryFileName);

    public static string SeenFile(string stateFilePath) =>
        Path.Combine(TrafficDirectory(stateFilePath), SeenFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class PrTrafficStore
{
    /// <summary>Upper bound for remembered lights while a repository keeps failing and old ids cannot be dropped.</summary>
    internal const int MaxSeenLights = 2000;

    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static bool TryPublish(
        string stateFilePath,
        IReadOnlyList<PrTrafficRepoTarget> targets,
        IReadOnlyList<PrTrafficWorktreeLink> worktrees,
        ICliRunner cli,
        DateTimeOffset now)
    {
        PrTrafficScan scan;
        try
        {
            scan = PrTrafficScanner.Collect(targets, worktrees, cli);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }

        return WithLock(stateFilePath, () =>
        {
            // The previous lights are read here, after gh / glab returned. A "newly red" mark the user
            // cleared while the pass was on the network must not come back with this write.
            var seen = LoadSeen(SeenFile(stateFilePath));
            var summary = PrTrafficSchema.Build(scan.Snapshots, scan.Repos, seen, now);
            var json = PrTrafficSchema.Serialize(summary);
            if (!PrTrafficSchema.TryValidate(json, out _))
            {
                return false;
            }

            WriteAtomic(PrTrafficPaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(PrTrafficPaths.PluginSummary(stateFilePath), json);
            // Stamped after the plugin's copy is in place: a card list written later than this was made
            // from a summary that already had the new marks (see AcknowledgeShown).
            SaveSeen(PrTrafficPaths.SeenFile(stateFilePath), seen, summary, DateTimeOffset.UtcNow);
            return true;
        });
    }

    /// <summary>
    /// The user opened this row or started an agent from it, so it stops being "newly red".
    /// The summary is rewritten at once (no network) so the card and the badge follow.
    /// True when a mark was cleared.
    /// </summary>
    public static bool Acknowledge(string stateFilePath, string id) =>
        ClearNewlyRed(stateFilePath, (candidate, _) => string.Equals(candidate, id, StringComparison.Ordinal));

    /// <summary>
    /// The card window was closed. <paramref name="shownUpTo"/> is when the last list that window put on
    /// screen was written. Only rows the core had marked by then are cleared: a row that turned red after
    /// that list was written was never on screen, so it stays "newly red".
    /// </summary>
    public static bool AcknowledgeShown(string stateFilePath, DateTimeOffset shownUpTo) =>
        ClearNewlyRed(stateFilePath, (_, since) => since <= shownUpTo);

    private static bool ClearNewlyRed(string stateFilePath, Func<string, DateTimeOffset, bool> isCleared)
    {
        return WithLock(stateFilePath, () =>
        {
            var seenPath = SeenFile(stateFilePath);
            var seen = LoadSeen(seenPath);
            var cleared = seen.NewlyRedSince
                .Where(pair => isCleared(pair.Key, pair.Value))
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            if (cleared.Count == 0)
            {
                return false;
            }

            // The marks go first. If the summary cannot be rewritten, the next pass writes one from them.
            WriteSeen(
                seenPath,
                seen.Lights,
                seen.NewlyRedSince.Where(pair => !cleared.Contains(pair.Key)));
            try
            {
                ClearInSummary(stateFilePath, cleared);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The card keeps the highlight until the next pass.
            }

            return true;
        });
    }

    private static void ClearInSummary(string stateFilePath, HashSet<string> cleared)
    {
        var path = PrTrafficPaths.AuthoritativeSummary(stateFilePath);
        if (!File.Exists(path))
        {
            return;
        }

        var json = File.ReadAllText(path);
        if (!PrTrafficSchema.TryValidate(json, out _) || PrTrafficSchema.Deserialize(json) is not { } summary)
        {
            return;
        }

        var rows = summary.PullRequests
            .Select(row => row.NewlyRed && cleared.Contains(row.Id) ? row with { NewlyRed = false } : row)
            .ToList();
        var updated = PrTrafficSchema.Serialize(summary with
        {
            PullRequests = rows,
            Totals = summary.Totals with { NewlyRedCount = rows.Count(row => row.NewlyRed) }
        });
        if (!PrTrafficSchema.TryValidate(updated, out _))
        {
            return;
        }

        WriteAtomic(path, updated);
        WriteAtomic(PrTrafficPaths.PluginSummary(stateFilePath), updated);
    }

    public static PrTrafficSeen LoadSeen(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return PrTrafficSeen.Fresh();
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != PrTrafficSchema.Version ||
                !root.TryGetProperty("initialized", out var initialized) || initialized.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !root.TryGetProperty("lights", out var lights) || lights.ValueKind != JsonValueKind.Object)
            {
                return PrTrafficSeen.Fresh();
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in lights.EnumerateObject())
            {
                if (pair.Value.ValueKind == JsonValueKind.String)
                {
                    map[pair.Name] = pair.Value.GetString() ?? string.Empty;
                }
            }

            // Written since the "newly red" mark outlives a pass. A file from before that has no such field.
            var since = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            if (root.TryGetProperty("newlyRed", out var newlyRed) && newlyRed.ValueKind == JsonValueKind.Object)
            {
                foreach (var pair in newlyRed.EnumerateObject())
                {
                    if (pair.Value.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(pair.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                    {
                        since[pair.Name] = at;
                    }
                }
            }

            return new PrTrafficSeen(initialized.GetBoolean(), map, since);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return PrTrafficSeen.Fresh();
        }
    }

    /// <summary>
    /// Remembers the lights of this pass for the next comparison, and which red rows are still "newly red".
    /// A pass that read no repository (CLI missing, logged out, timed out, nothing registered) says nothing about
    /// any pull request, so it is not a baseline and it does not erase what was known.
    /// A pass that missed some rows (a repository failed, or the list was cut) keeps their last light and their
    /// mark, so a red row is not called newly red again when it comes back, and a marked one is not forgotten.
    /// </summary>
    private static void SaveSeen(string path, PrTrafficSeen previous, PrTrafficSummary summary, DateTimeOffset writtenAt)
    {
        if (!summary.Repos.Any(repo => repo.Ok))
        {
            return;
        }

        var lights = new Dictionary<string, string>(previous.LightsFor(summary.PullRequests), StringComparer.Ordinal);
        var since = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var row in summary.PullRequests)
        {
            if (row.NewlyRed)
            {
                // A row keeps the time of the pass that first marked it. A later pass does not renew it.
                since[row.Id] = previous.NewlyRedSince.TryGetValue(row.Id, out var first) ? first : writtenAt;
            }
        }

        if (summary.Truncated || summary.Repos.Any(repo => !repo.Ok))
        {
            foreach (var pair in previous.Lights)
            {
                if (lights.Count >= MaxSeenLights)
                {
                    break;
                }

                if (lights.TryAdd(pair.Key, pair.Value) && previous.NewlyRedSince.TryGetValue(pair.Key, out var first))
                {
                    since[pair.Key] = first;
                }
            }
        }

        WriteSeen(path, lights, since);
    }

    private static void WriteSeen(
        string path,
        IReadOnlyDictionary<string, string> lights,
        IEnumerable<KeyValuePair<string, DateTimeOffset>> newlyRedSince)
    {
        var payload = new Dictionary<string, object?>
        {
            ["version"] = PrTrafficSchema.Version,
            ["initialized"] = true,
            ["lights"] = lights,
            ["newlyRed"] = newlyRedSince.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                StringComparer.Ordinal)
        };
        WriteAtomic(path, JsonSerializer.Serialize(payload, PrTrafficSchema.JsonOptions));
    }

    private static string SeenFile(string stateFilePath) => PrTrafficPaths.SeenFile(stateFilePath);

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
        var mutexName = MutexName(stateFilePath);
        using var mutex = new Mutex(initiallyOwned: false, mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(3));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                return false;
            }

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
        finally
        {
            if (acquired)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex was abandoned between acquire and release.
                }
            }
        }
    }

    private static string MutexName(string stateFilePath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(stateFilePath))))[..16];
        return $"Local\\PylonPrTraffic_{hash}";
    }
}
