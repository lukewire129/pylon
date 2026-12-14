using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.WorktreeHygiene;

public sealed record WorktreeHygieneProject(string Id, string Name, string RootPath);

/// <summary>
/// A worktree Pylon has on its own list. <paramref name="ProjectId"/> lets the scanner notice an entry
/// git no longer lists; without it the link is only used to match git's worktrees back to Pylon's.
/// </summary>
public sealed record WorktreeHygieneLink(string WorktreeId, string Path, string? ProjectId = null, string? Branch = null);

/// <summary>A workspace tab reduced to the area it keeps open. The scanner does not take a view-model.</summary>
public readonly record struct WorktreeHygieneArea(string? ProjectId, string? WorktreeId, bool HasArea);

/// <summary>
/// Folders that currently have an open card or a live process.
/// A path counts when it is the worktree itself or a directory inside it.
/// </summary>
public sealed class WorktreeHygieneUsage
{
    public static WorktreeHygieneUsage None { get; } = new([], []);

    private readonly List<string> _open;
    private readonly List<string> _running;

    private WorktreeHygieneUsage(List<string> open, List<string> running)
    {
        _open = open;
        _running = running;
    }

    public bool IsOpen(string worktreePath) => Covers(worktreePath, _open);

    public bool IsRunning(string worktreePath) => Covers(worktreePath, _running);

    public static WorktreeHygieneUsage FromPaths(IEnumerable<string>? open, IEnumerable<string>? running) =>
        new(open?.Where(path => !string.IsNullOrWhiteSpace(path)).ToList() ?? [],
            running?.Where(path => !string.IsNullOrWhiteSpace(path)).ToList() ?? []);

    public static WorktreeHygieneUsage Capture(
        IReadOnlyList<ProjectModel> projects,
        IReadOnlyList<WorktreeModel> worktrees,
        IReadOnlyList<WorktreeHygieneArea> areas,
        string? activeProjectId,
        string? activeWorktreeId,
        string? selectedWorktreeId,
        IReadOnlyList<DaemonSessionInfo> sessions)
    {
        var open = new List<string>();
        var running = new List<string>();

        void OpenWorktree(string? worktreeId)
        {
            var path = worktrees.FirstOrDefault(w => string.Equals(w.Id, worktreeId, StringComparison.OrdinalIgnoreCase))?.Path;
            Add(open, path);
        }

        void OpenProject(string? projectId)
        {
            var path = projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase))?.RootPath;
            Add(open, path);
        }

        foreach (var area in areas)
        {
            if (!string.IsNullOrWhiteSpace(area.WorktreeId))
            {
                OpenWorktree(area.WorktreeId);
            }
            else if (area.HasArea)
            {
                OpenProject(area.ProjectId);
            }
        }

        if (!string.IsNullOrWhiteSpace(activeWorktreeId))
        {
            OpenWorktree(activeWorktreeId);
        }
        else if (!string.IsNullOrWhiteSpace(activeProjectId))
        {
            OpenProject(activeProjectId);
        }

        if (!string.IsNullOrWhiteSpace(selectedWorktreeId))
        {
            OpenWorktree(selectedWorktreeId);
        }

        foreach (var worktree in worktrees)
        {
            if (worktree.IsRunActive)
            {
                Add(running, worktree.Path);
            }
        }

        foreach (var project in projects)
        {
            if (project.RunStatus is WorktreeRunStatus.Running or WorktreeRunStatus.Waiting)
            {
                Add(running, project.RootPath);
            }
        }

        foreach (var session in sessions)
        {
            if (!session.IsRunning || string.IsNullOrWhiteSpace(session.WorkingDirectory))
            {
                continue;
            }

            // A live shell still has the folder as its working directory, even with no window attached.
            Add(open, session.WorkingDirectory);
            if (!string.IsNullOrWhiteSpace(session.ActiveAgent))
            {
                Add(running, session.WorkingDirectory);
            }
        }

        return new WorktreeHygieneUsage(open, running);
    }

    private static void Add(List<string> paths, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (paths.Any(existing => WorkspacePath.IsSame(existing, path)))
        {
            return;
        }

        paths.Add(path);
    }

    private static bool Covers(string worktreePath, List<string> paths) =>
        paths.Any(path => WorkspacePath.IsSameOrUnder(path, worktreePath));
}

/// <summary>
/// Disk usage remembered per worktree id. A folder is measured at most once a day.
/// The file stores ids and byte counts, not paths. Symbolic links are not followed, so a shared
/// node_modules is not walked and is not counted as if this worktree owned the target.
/// </summary>
public sealed class WorktreeHygieneSizeCache
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    public bool TryGetFresh(string id, DateTimeOffset now, out long bytes, out DateTimeOffset measuredAt)
    {
        bytes = 0;
        measuredAt = default;
        if (!_entries.TryGetValue(id, out var entry))
        {
            return false;
        }

        if (entry.MeasuredAt > now.AddHours(1) || now - entry.MeasuredAt >= MaxAge)
        {
            return false;
        }

        bytes = entry.Bytes;
        measuredAt = entry.MeasuredAt;
        return true;
    }

    public void Remember(string id, long bytes, DateTimeOffset measuredAt)
    {
        if (!WorktreeHygieneRules.IsId(id) || bytes < 0)
        {
            return;
        }

        _entries[id] = new CacheEntry(bytes, measuredAt);
    }

    public static WorktreeHygieneSizeCache Load(string path)
    {
        var cache = new WorktreeHygieneSizeCache();
        try
        {
            if (!File.Exists(path))
            {
                return cache;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != WorktreeHygieneSchema.Version ||
                !root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Object)
            {
                return cache;
            }

            foreach (var pair in entries.EnumerateObject())
            {
                if (!WorktreeHygieneRules.IsId(pair.Name) || pair.Value.ValueKind != JsonValueKind.Object ||
                    !pair.Value.TryGetProperty("bytes", out var bytesEl) || !bytesEl.TryGetInt64(out var bytes) || bytes < 0 ||
                    !pair.Value.TryGetProperty("measuredAt", out var atEl) || atEl.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(atEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var measuredAt))
                {
                    continue;
                }

                cache._entries[pair.Name] = new CacheEntry(bytes, measuredAt);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new WorktreeHygieneSizeCache();
        }

        return cache;
    }

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(new CacheFile(WorktreeHygieneSchema.Version, _entries), JsonOptions);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Byte size of the folder. Null when the folder itself is a link, so the walk cannot leave it.</summary>
    public static long? Measure(string path)
    {
        DirectoryInfo root;
        try
        {
            root = new DirectoryInfo(path);
            if (!root.Exists)
            {
                return 0;
            }

            if (root.Attributes.HasFlag(FileAttributes.ReparsePoint) || root.LinkTarget is not null)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root.FullName);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    AttributesToSkip = 0,
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                try
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null)
                    {
                        continue;
                    }

                    if (entry is FileInfo file)
                    {
                        total += file.Length;
                    }
                    else if (entry is DirectoryInfo)
                    {
                        pending.Push(entry.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // One unreadable file does not discard the rest of the measurement.
                }
            }
        }

        return total;
    }

    private sealed record CacheFile(int Version, Dictionary<string, CacheEntry> Entries);

    private sealed record CacheEntry(long Bytes, DateTimeOffset MeasuredAt);
}

public static class WorktreeHygieneScanner
{
    /// <summary>
    /// Null when every repository failed to list, so a publish does not replace a good summary with an empty one.
    /// An empty project list is a real empty summary.
    /// </summary>
    public static async Task<IReadOnlyList<WorktreeHygieneSnapshot>?> ScanAsync(
        IReadOnlyList<WorktreeHygieneProject> projects,
        IReadOnlyList<WorktreeHygieneLink> registered,
        WorktreeHygieneUsage usage,
        WorktreeHygieneSizeCache cache,
        DateTimeOffset now,
        CancellationToken cancellationToken = default,
        bool measure = true)
    {
        var rows = new List<WorktreeHygieneSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listedAny = false;
        var failed = false;
        foreach (var project in projects)
        {
            if (!LooksLikeRepository(project.RootPath))
            {
                continue;
            }

            var records = await WorktreeHygieneGit.ListAsync(project.RootPath, cancellationToken).ConfigureAwait(false);
            if (records is null)
            {
                failed = true;
                continue;
            }

            listedAny = true;
            var baseBranch = await WorktreeHygieneGit.FindBaseAsync(project.RootPath, cancellationToken).ConfigureAwait(false);
            var mainPath = records.Count > 0 ? records[0].Path : project.RootPath;
            foreach (var record in records)
            {
                var snapshot = await ReadAsync(project, record, mainPath, baseBranch, registered, usage, cache, now, measure, cancellationToken).ConfigureAwait(false);
                if (snapshot is not null && seen.Add(snapshot.Id))
                {
                    rows.Add(snapshot);
                }
            }

            foreach (var link in registered)
            {
                var unlisted = ReadUnlisted(project, link, records, usage, now);
                if (unlisted is not null && seen.Add(unlisted.Id))
                {
                    rows.Add(unlisted);
                }
            }
        }

        if (!listedAny && failed)
        {
            return null;
        }

        return rows;
    }

    /// <summary>Re-reads one worktree from git. Open and running come from the caller, because git does not know them.</summary>
    public static async Task<WorktreeHygieneSnapshot?> InspectAsync(
        WorktreeHygieneProject project,
        string worktreePath,
        bool isOpen,
        bool isRunning,
        string? registeredWorktreeId,
        long? sizeBytes,
        DateTimeOffset? sizeMeasuredAt,
        CancellationToken cancellationToken = default)
    {
        var records = await WorktreeHygieneGit.ListAsync(project.RootPath, cancellationToken).ConfigureAwait(false);
        if (records is null)
        {
            return null;
        }

        var record = records.FirstOrDefault(item => WorkspacePath.IsSame(item.Path, worktreePath));
        if (record is null)
        {
            return null;
        }

        var usage = WorktreeHygieneUsage.FromPaths(
            isOpen ? [worktreePath] : [],
            isRunning ? [worktreePath] : []);
        var links = string.IsNullOrWhiteSpace(registeredWorktreeId)
            ? Array.Empty<WorktreeHygieneLink>()
            : new[] { new WorktreeHygieneLink(registeredWorktreeId, worktreePath) };
        var baseBranch = await WorktreeHygieneGit.FindBaseAsync(project.RootPath, cancellationToken).ConfigureAwait(false);
        var mainPath = records[0].Path;
        var cache = new WorktreeHygieneSizeCache();
        if (sizeBytes is { } bytes && sizeMeasuredAt is { } measuredAt)
        {
            cache.Remember(WorktreeHygieneRules.IdFor(record.Path), bytes, measuredAt);
        }

        // Delete-time reads git again. It does not walk the tree; the card already has a size.
        return await ReadAsync(project, record, mainPath, baseBranch, links, usage, cache, sizeMeasuredAt ?? DateTimeOffset.Now, measure: false, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<WorktreeHygieneSnapshot?> ReadAsync(
        WorktreeHygieneProject project,
        GitWorktreeRecord record,
        string mainPath,
        string? baseBranch,
        IReadOnlyList<WorktreeHygieneLink> registered,
        WorktreeHygieneUsage usage,
        WorktreeHygieneSizeCache cache,
        DateTimeOffset now,
        bool measure,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.Path))
        {
            return null;
        }

        var id = WorktreeHygieneRules.IdFor(record.Path);
        var folderExists = Directory.Exists(record.Path);
        var isMain = record.Index == 0 ||
                     WorkspacePath.IsSame(record.Path, mainPath) ||
                     WorkspacePath.IsSame(record.Path, project.RootPath);
        int? uncommitted = folderExists
            ? await WorktreeHygieneGit.CountUncommittedAsync(record.Path, cancellationToken).ConfigureAwait(false)
            : 0;
        bool? merged = null;
        if (record.HeadSha is not null && baseBranch is not null)
        {
            merged = await WorktreeHygieneGit.IsAncestorAsync(project.RootPath, record.HeadSha, baseBranch, cancellationToken).ConfigureAwait(false);
        }

        var mergeKnown = merged is not null;
        var unpushed = record.HeadSha is null
            ? null
            : await WorktreeHygieneGit.CountUnpushedAsync(
                project.RootPath,
                string.IsNullOrEmpty(record.BranchRef) ? null : record.Branch,
                record.HeadSha,
                baseBranch,
                merged,
                cancellationToken).ConfigureAwait(false);
        var lastActivity = record.HeadSha is null
            ? null
            : await WorktreeHygieneGit.LastCommitAtAsync(project.RootPath, record.HeadSha, cancellationToken).ConfigureAwait(false);
        var (size, measuredAt) = ResolveSize(id, record.Path, folderExists, cache, now, measure);
        var registeredId = registered.FirstOrDefault(link => WorkspacePath.IsSame(link.Path, record.Path))?.WorktreeId;

        return new WorktreeHygieneSnapshot(
            id,
            SanitizeProjectId(project.Id),
            project.Name,
            project.RootPath,
            record.Path,
            registeredId,
            string.IsNullOrWhiteSpace(record.Branch) ? "HEAD" : record.Branch,
            record.BranchRef,
            record.HeadSha,
            isMain,
            folderExists,
            record.Locked,
            uncommitted,
            unpushed,
            Merged: merged == true,
            mergeKnown,
            mergeKnown ? baseBranch : null,
            usage.IsOpen(record.Path),
            usage.IsRunning(record.Path),
            size,
            measuredAt,
            lastActivity);
    }

    /// <summary>
    /// A worktree Pylon lists for this project that git's own list does not have: it was removed or pruned
    /// outside Pylon. Null when the link is another project's, or git still lists the folder.
    /// </summary>
    private static WorktreeHygieneSnapshot? ReadUnlisted(
        WorktreeHygieneProject project,
        WorktreeHygieneLink link,
        IReadOnlyList<GitWorktreeRecord> records,
        WorktreeHygieneUsage usage,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(link.Path) ||
            !string.Equals(link.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase) ||
            WorkspacePath.IsSame(link.Path, project.RootPath) ||
            records.Any(record => WorkspacePath.IsSame(record.Path, link.Path)))
        {
            return null;
        }

        var folderExists = Directory.Exists(link.Path);
        // Always measured: the prompt has to say whether a leftover folder is empty before it is deleted.
        var size = folderExists ? WorktreeHygieneSizeCache.Measure(link.Path) : 0;
        return new WorktreeHygieneSnapshot(
            WorktreeHygieneRules.IdFor(link.Path),
            SanitizeProjectId(project.Id),
            project.Name,
            project.RootPath,
            link.Path,
            link.WorktreeId,
            string.IsNullOrWhiteSpace(link.Branch) ? "HEAD" : link.Branch,
            BranchRef: null,
            HeadSha: null,
            IsMain: false,
            folderExists,
            Locked: false,
            UncommittedCount: null,
            UnpushedCount: null,
            Merged: false,
            MergeKnown: false,
            BaseBranch: null,
            usage.IsOpen(link.Path),
            usage.IsRunning(link.Path),
            size,
            size is null ? null : now,
            LastActivityAt: null,
            Unlisted: true);
    }

    private static (long? Bytes, DateTimeOffset? MeasuredAt) ResolveSize(
        string id,
        string path,
        bool folderExists,
        WorktreeHygieneSizeCache cache,
        DateTimeOffset now,
        bool measure)
    {
        if (!folderExists)
        {
            return (0, now);
        }

        if (cache.TryGetFresh(id, now, out var cached, out var cachedAt))
        {
            return (cached, cachedAt);
        }

        if (!measure)
        {
            return (null, null);
        }

        var measured = WorktreeHygieneSizeCache.Measure(path);
        if (measured is { } bytes)
        {
            cache.Remember(id, bytes, now);
            return (bytes, now);
        }

        return (null, null);
    }

    private static string SanitizeProjectId(string? projectId)
    {
        var trimmed = (projectId ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 80 || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Any(char.IsControl))
        {
            return "project";
        }

        return trimmed;
    }

    private static bool LooksLikeRepository(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Directory.Exists(path) &&
        (Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")));
}
