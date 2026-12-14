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
            SaveSeen(PrTrafficPaths.SeenFile(stateFilePath), summary.PullRequests);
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

    private static void SaveSeen(string path, IReadOnlyList<PrTrafficRow> rows)
    {
        var seen = new PrTrafficSeen(true, null);
        var lights = seen.LightsFor(rows);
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
