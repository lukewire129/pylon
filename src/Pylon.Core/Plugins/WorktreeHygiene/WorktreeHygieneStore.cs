using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>
/// Where the worktree summary lives. The size cache stays next to the authoritative copy and is not
/// copied into the plugin folder. The summary is validated, then written twice: once for the core,
/// and once into the plugin's own data folder so the plugin can render it without reading anything else.
/// </summary>
public static class WorktreeHygienePaths
{
    public const string PluginId = "worktree-hygiene";
    public const string SummaryFileName = "summary.json";
    public const string SizeCacheFileName = "size-cache.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string HygieneDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "worktree-hygiene");

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(HygieneDirectory(stateFilePath), SummaryFileName);

    public static string SizeCache(string stateFilePath) =>
        Path.Combine(HygieneDirectory(stateFilePath), SizeCacheFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class WorktreeHygieneStore
{
    /// <summary>State file the running app publishes against. Null until the app sets it.</summary>
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static async Task<bool> TryPublishAsync(
        string stateFilePath,
        IReadOnlyList<WorktreeHygieneProject> projects,
        IReadOnlyList<WorktreeHygieneLink> registered,
        WorktreeHygieneUsage usage,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var cache = WorktreeHygieneSizeCache.Load(WorktreeHygienePaths.SizeCache(stateFilePath));
        var snapshots = await WorktreeHygieneScanner.ScanAsync(projects, registered, usage, cache, now, cancellationToken).ConfigureAwait(false);
        if (snapshots is null)
        {
            return false;
        }

        var summary = WorktreeHygieneSchema.Build(snapshots, now);
        var json = WorktreeHygieneSchema.Serialize(summary);
        if (!WorktreeHygieneSchema.TryValidate(json, out _))
        {
            return false;
        }

        if (!WithLock(stateFilePath, () =>
            {
                WriteAtomic(WorktreeHygienePaths.AuthoritativeSummary(stateFilePath), json);
                WriteAtomic(WorktreeHygienePaths.PluginSummary(stateFilePath), json);
                cache.Save(WorktreeHygienePaths.SizeCache(stateFilePath));
                return true;
            }))
        {
            return false;
        }

        return true;
    }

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
        return $"Local\\PylonWorktreeHygiene_{hash}";
    }
}
