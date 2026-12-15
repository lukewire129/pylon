using System.Security.Cryptography;
using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Plugins.UsageLedger;

namespace Pylon.Core.Plugins.AttentionQueue;

/// <summary>
/// Where the attention queue lives. The hook log stays in the session-journal folder and is not copied.
/// The summary is validated, then written twice: once for the core (so a click looks the id up here),
/// and once into the plugin's own data folder. The plugin reads only that copy.
/// </summary>
public static class AttentionQueuePaths
{
    public const string PluginId = "attention-queue";
    public const string SummaryFileName = "summary.json";

    public static string PylonRoot(string stateFilePath) =>
        Path.GetDirectoryName(Path.GetFullPath(stateFilePath))
        ?? throw new InvalidOperationException("State file path has no directory.");

    public static string QueueDirectory(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "attention-queue");

    public static string AuthoritativeSummary(string stateFilePath) =>
        Path.Combine(QueueDirectory(stateFilePath), SummaryFileName);

    public static string PluginSummary(string stateFilePath) =>
        Path.Combine(PylonRoot(stateFilePath), "plugin-data", PluginId, SummaryFileName);
}

public static class AttentionQueueStore
{
    /// <summary>State file the running app publishes against. Null until the app sets it.</summary>
    public static string? ConfiguredStateFile { get; private set; }

    public static void UseStateFile(string? stateFilePath)
    {
        ConfiguredStateFile = string.IsNullOrWhiteSpace(stateFilePath) ? null : Path.GetFullPath(stateFilePath);
    }

    public static bool TryPublish(
        string stateFilePath,
        IReadOnlyList<ProjectModel> projects,
        IReadOnlyList<WorktreeModel> worktrees,
        DateTimeOffset now)
    {
        if (!SessionJournalStore.TryCopyRecords(stateFilePath, out var records))
        {
            records = [];
        }

        var summary = AttentionQueueSchema.Build(ToSources(projects, worktrees), records, now);
        var json = AttentionQueueSchema.Serialize(summary);
        if (!AttentionQueueSchema.TryValidate(json, out _))
        {
            return false;
        }

        return WithLock(stateFilePath, () =>
        {
            WriteAtomic(AttentionQueuePaths.AuthoritativeSummary(stateFilePath), json);
            WriteAtomic(AttentionQueuePaths.PluginSummary(stateFilePath), json);
            return true;
        });
    }

    public static List<AttentionQueueSource> ToSources(
        IReadOnlyList<ProjectModel> projects,
        IReadOnlyList<WorktreeModel> worktrees)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            names[project.Id] = project.Name;
        }

        var runs = new List<AttentionQueueSource>(projects.Count + worktrees.Count);
        foreach (var project in projects)
        {
            runs.Add(new AttentionQueueSource(
                WorktreeId: null,
                project.Id,
                project.Name,
                project.Name,
                project.RunSessionId,
                project.RunAgentType,
                project.RunStatus,
                project.RunNeedsReview,
                Summary: null,
                CompletedAt: null));
        }

        foreach (var worktree in worktrees)
        {
            names.TryGetValue(worktree.ProjectId, out var projectName);
            runs.Add(new AttentionQueueSource(
                worktree.Id,
                worktree.ProjectId,
                worktree.Name,
                projectName ?? "",
                worktree.RunSessionId,
                worktree.RunAgentType,
                worktree.RunStatus,
                worktree.RunNeedsReview,
                worktree.RunSummary,
                worktree.RunCompletedAt));
        }

        return runs;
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
        return $"Local\\PylonAttentionQueue_{hash}";
    }
}

/// <summary>
/// Publishes the queue one pass at a time, off the caller's thread. Every workspace change asks for a publish,
/// and two hooks can arrive milliseconds apart. Run side by side, the pass that holds the older state could
/// write last, and the card would stay stale until the next change. Each pass also reads the whole hook log.
/// Here a request that arrives while a pass runs waits, a newer request replaces the waiting one, and a pass
/// reads the workspace state when it starts, not when it was asked for. So the last write is the newest state.
/// </summary>
public sealed class AttentionQueuePublisher
{
    // The same gate the usage card publishes through.
    private readonly UsageLedgerPublishGate _gate = new();

    /// <summary>
    /// <paramref name="readState"/> is called by the pass itself, when it starts.
    /// The returned task ends when nothing is running or waiting any more.
    /// </summary>
    public Task Request(
        string stateFilePath,
        Func<(IReadOnlyList<ProjectModel> Projects, IReadOnlyList<WorktreeModel> Worktrees)> readState)
    {
        ArgumentNullException.ThrowIfNull(readState);
        return _gate.Request(() =>
        {
            var (projects, worktrees) = readState();
            // A pass that throws or cannot write leaves the previous summary in place. The gate moves on.
            AttentionQueueStore.TryPublish(stateFilePath, projects, worktrees, DateTimeOffset.Now);
        });
    }
}
