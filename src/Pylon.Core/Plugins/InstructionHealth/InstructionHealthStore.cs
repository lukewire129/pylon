using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Plugins.InstructionHealth;

/// <summary>
/// Where the instruction summary lives. The core writes it twice: an authoritative copy, and a copy in the
/// plugin data folder. The plugin copy is the only file the plugin is given, and only after it validates.
/// </summary>
public static class InstructionHealthPaths
{
    public const string PluginId = "instruction-health";
    public const string SummaryFileName = "summary.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string HealthDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), PluginId);

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(HealthDirectory(stateFilePath), SummaryFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class InstructionHealthStore
{
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static async Task<bool> TryPublishAsync(
        string stateFilePath,
        IReadOnlyList<InstructionHealthRoot> roots,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var trees = await InstructionHealthScanner.ScanAsync(roots, cancellationToken).ConfigureAwait(false);
        var summary = InstructionHealthSchema.Build(trees, now);
        var json = InstructionHealthSchema.Serialize(summary);
        if (!InstructionHealthSchema.TryValidate(json, out _))
        {
            return false;
        }

        return WithLock(stateFilePath, () =>
        {
            WriteAtomic(InstructionHealthPaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(InstructionHealthPaths.PluginSummary(stateFilePath), json);
            return true;
        });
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
        return $"Local\\PylonInstructionHealth_{hash}";
    }
}
