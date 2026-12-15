using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pylon.Core.Plugins.Catalog;

namespace Pylon.Core.Plugins.PrTraffic;

/// <summary>
/// Where the pull-request summary lives. The previous-light file stays next to the authoritative copy
/// and is not copied into the plugin folder. The summary is validated, then written for the core and
/// again into the plugin data folder.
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
        var seen = LoadSeen(SeenFile(stateFilePath));
        PrTrafficSummary summary;
        try
        {
            summary = PrTrafficScanner.Scan(targets, worktrees, cli, seen, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }

        var json = PrTrafficSchema.Serialize(summary);
        if (!PrTrafficSchema.TryValidate(json, out _))
        {
            return false;
        }

        return WithLock(stateFilePath, () =>
        {
            WriteAtomic(PrTrafficPaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(PrTrafficPaths.PluginSummary(stateFilePath), json);
            SaveSeen(PrTrafficPaths.SeenFile(stateFilePath), seen, summary);
            return true;
        });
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

            return new PrTrafficSeen(initialized.GetBoolean(), map);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return PrTrafficSeen.Fresh();
        }
    }

    /// <summary>
    /// Remembers the lights of this pass for the next comparison.
    /// A pass that read no repository (CLI missing, logged out, timed out, nothing registered) says nothing about
    /// any pull request, so it is not a baseline and it does not erase what was known.
    /// A pass that missed some rows (a repository failed, or the list was cut) keeps their last light,
    /// so a red row is not called newly red again when it comes back.
    /// </summary>
    private static void SaveSeen(string path, PrTrafficSeen previous, PrTrafficSummary summary)
    {
        if (!summary.Repos.Any(repo => repo.Ok))
        {
            return;
        }

        var lights = new Dictionary<string, string>(previous.LightsFor(summary.PullRequests), StringComparer.Ordinal);
        if (summary.Truncated || summary.Repos.Any(repo => !repo.Ok))
        {
            foreach (var pair in previous.Lights)
            {
                if (lights.Count >= MaxSeenLights)
                {
                    break;
                }

                lights.TryAdd(pair.Key, pair.Value);
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["version"] = PrTrafficSchema.Version,
            ["initialized"] = true,
            ["lights"] = lights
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
