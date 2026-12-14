using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Where the safety-scan summary lives. It is validated, then written twice: once for the core,
/// and once into the plugin data folder. The plugin is not given anything else.
/// </summary>
public static class SafetyScanPaths
{
    public const string PluginId = "safety-scan";
    public const string SummaryFileName = "summary.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string ScanDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), PluginId);

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(ScanDirectory(stateFilePath), SummaryFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class SafetyScanStore
{
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static bool TryPublish(string stateFilePath, SafetyScanInput input, DateTimeOffset now)
    {
        try
        {
            var summary = SafetyScanRunner.Scan(input, now);
            var json = SafetyScanRedactor.Scrub(SafetyScanSchema.Serialize(summary));
            if (!SafetyScanSchema.TryValidate(json, out _))
            {
                return false;
            }

            return WithLock(stateFilePath, () =>
            {
                WriteAtomic(SafetyScanPaths.AuthoritativeSummary(stateFilePath), json);
                WriteAtomic(SafetyScanPaths.PluginSummary(stateFilePath), json);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
        return $"Local\\PylonSafetyScan_{hash}";
    }
}
