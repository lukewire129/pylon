using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

public sealed record CleanupItem(string Path, string Reason, long Bytes);

/// <summary>
/// Finds files under ~/.grove that Grove no longer needs, for "grove doctor --clean".
/// Only regenerable or ownerless files qualify: old state backups, stale logs, and context
/// snapshots whose worktree/project is no longer in state.json. Never touches state.json itself,
/// chats, scratch pads, plugins or works.
/// </summary>
public static class GroveCleaner
{
    public const int StateBackupsToKeep = 5;
    public static readonly TimeSpan LogMaxAge = TimeSpan.FromDays(14);
    public static readonly TimeSpan ContextMinAge = TimeSpan.FromDays(1);

    private static readonly string[] LogFileNames = ["doctor-report.txt", "smoke-trace.log", "startup-error.log"];

    /// <param name="ownerIds">Ids of every worktree and "proj-{id}" key in state.json; null when state could not be read (context snapshots are then left alone).</param>
    public static IReadOnlyList<CleanupItem> Find(string rootDirectory, IReadOnlySet<string>? ownerIds, DateTime nowUtc)
    {
        var items = new List<CleanupItem>();
        if (!Directory.Exists(rootDirectory))
        {
            return items;
        }

        items.AddRange(FindOldStateBackups(rootDirectory));
        items.AddRange(FindStaleLogs(rootDirectory, nowUtc));
        if (ownerIds is not null)
        {
            items.AddRange(FindOrphanContexts(Path.Combine(rootDirectory, "contexts"), ownerIds, nowUtc));
        }

        return items;
    }

    /// <summary>Owner keys as Grove names context files: worktree id, and "proj-" + project id.</summary>
    public static IReadOnlySet<string> OwnerIds(AppPersistedState state)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var wt in state.Worktrees)
        {
            ids.Add(GrovePaths.BuildSafeAsciiSegment(wt.Id, "wt"));
        }

        foreach (var p in state.Projects)
        {
            ids.Add(GrovePaths.BuildSafeAsciiSegment($"proj-{p.Id}", "wt"));
        }

        return ids;
    }

    /// <returns>The paths that could not be deleted (in use, no permission).</returns>
    public static IReadOnlyList<string> Delete(IEnumerable<CleanupItem> items)
    {
        var failed = new List<string>();
        foreach (var item in items)
        {
            try
            {
                File.Delete(item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(item.Path);
            }
        }

        return failed;
    }

    private static IEnumerable<CleanupItem> FindOldStateBackups(string root)
    {
        // state.json.bak-tickets (pre-rename format) is not an installer backup: it may be the only copy.
        return new DirectoryInfo(root).GetFiles("state.json.bak-*-to-*")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(StateBackupsToKeep)
            .Select(f => new CleanupItem(f.FullName, $"오래된 저장 파일 백업 (최근 {StateBackupsToKeep}개만 유지)", f.Length));
    }

    private static IEnumerable<CleanupItem> FindStaleLogs(string root, DateTime nowUtc)
    {
        foreach (var name in LogFileNames)
        {
            var file = new FileInfo(Path.Combine(root, name));
            if (file.Exists && nowUtc - file.LastWriteTimeUtc > LogMaxAge)
            {
                yield return new CleanupItem(file.FullName, $"{LogMaxAge.Days}일 넘은 점검·오류 기록", file.Length);
            }
        }
    }

    private static IEnumerable<CleanupItem> FindOrphanContexts(string contextsDir, IReadOnlySet<string> ownerIds, DateTime nowUtc)
    {
        if (!Directory.Exists(contextsDir))
        {
            yield break;
        }

        foreach (var file in new DirectoryInfo(contextsDir).GetFiles())
        {
            var key = file.Name.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase)
                ? file.Name[..^".meta.json".Length]
                : file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileNameWithoutExtension(file.Name)
                    : null;

            // A snapshot can be written just before its owner reaches state.json; give it a day.
            if (key is not null && !ownerIds.Contains(key) && nowUtc - file.LastWriteTimeUtc > ContextMinAge)
            {
                yield return new CleanupItem(file.FullName, "삭제된 작업트리·프로젝트의 컨텍스트 스냅샷", file.Length);
            }
        }
    }
}
