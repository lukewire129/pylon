using System.Collections.Concurrent;
using Grove.Core.Core.Domain;

namespace Grove.Core.Core.Services;

public interface IGitHeadWatcherService : IDisposable
{
    event EventHandler<(string TargetId, bool IsProject, string BranchName)>? BranchChanged;
    void SyncWatchedTargets(IReadOnlyList<ProjectModel> projects, IReadOnlyList<WorktreeModel> worktrees);
}

public sealed class GitHeadWatcherService : IGitHeadWatcherService
{
    private const int DebounceMs = 80;

    private readonly object _sync = new();
    private readonly Dictionary<string, WatchedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event EventHandler<(string TargetId, bool IsProject, string BranchName)>? BranchChanged;

    public void SyncWatchedTargets(IReadOnlyList<ProjectModel> projects, IReadOnlyList<WorktreeModel> worktrees)
    {
        if (_disposed)
        {
            return;
        }

        var desired = new Dictionary<string, (string TargetId, bool IsProject, string GitDir, string InitialBranch)>(StringComparer.OrdinalIgnoreCase);

        foreach (var proj in projects)
        {
            if (!proj.IsRealPath || string.IsNullOrWhiteSpace(proj.RootPath))
            {
                continue;
            }

            var gitDir = ResolveGitDir(proj.RootPath);
            if (!string.IsNullOrWhiteSpace(gitDir))
            {
                var key = $"proj:{proj.Id}";
                desired[key] = (proj.Id, true, gitDir, proj.DefaultBranch);
            }
        }

        foreach (var wt in worktrees)
        {
            if (!wt.IsRealPath || string.IsNullOrWhiteSpace(wt.Path))
            {
                continue;
            }

            var gitDir = ResolveGitDir(wt.Path);
            if (!string.IsNullOrWhiteSpace(gitDir))
            {
                var key = $"wt:{wt.Id}";
                desired[key] = (wt.Id, false, gitDir, wt.BranchName);
            }
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var toRemove = _entries.Keys
                .Where(k => !desired.TryGetValue(k, out var target) ||
                            !string.Equals(_entries[k].GitDir, target.GitDir, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var key in toRemove)
            {
                _entries[key].Dispose();
                _entries.Remove(key);
            }

            foreach (var (key, target) in desired)
            {
                if (_entries.ContainsKey(key))
                {
                    continue;
                }

                var entry = TryCreateEntry(target.TargetId, target.IsProject, target.GitDir, target.InitialBranch);
                if (entry is not null)
                {
                    _entries[key] = entry;
                }
            }
        }
    }

    public static string? ResolveGitDir(string repoOrWorktreePath)
    {
        if (string.IsNullOrWhiteSpace(repoOrWorktreePath) || !Directory.Exists(repoOrWorktreePath))
        {
            return null;
        }

        var dotGitPath = Path.Combine(repoOrWorktreePath, ".git");
        if (Directory.Exists(dotGitPath))
        {
            return dotGitPath;
        }

        if (File.Exists(dotGitPath))
        {
            try
            {
                var firstLine = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(firstLine) &&
                    firstLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = firstLine["gitdir:".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var resolved = Path.IsPathRooted(raw)
                            ? Path.GetFullPath(raw)
                            : Path.GetFullPath(Path.Combine(repoOrWorktreePath, raw));
                        if (Directory.Exists(resolved))
                        {
                            return resolved;
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient I/O errors on .git file.
            }
        }

        return null;
    }

    public static string? TryReadBranchFromHeadFile(string headFilePath)
    {
        if (string.IsNullOrWhiteSpace(headFilePath))
        {
            return null;
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(headFilePath))
                {
                    return null;
                }

                using var fs = new FileStream(headFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                var line = reader.ReadLine()?.Trim();
                if (string.IsNullOrWhiteSpace(line))
                {
                    return null;
                }

                const string headsPrefix = "ref: refs/heads/";
                if (line.StartsWith(headsPrefix, StringComparison.Ordinal))
                {
                    return line[headsPrefix.Length..].Trim();
                }

                const string refPrefix = "ref: ";
                if (line.StartsWith(refPrefix, StringComparison.Ordinal))
                {
                    var rawRef = line[refPrefix.Length..].Trim();
                    var lastSlash = rawRef.LastIndexOf('/');
                    return lastSlash >= 0 && lastSlash < rawRef.Length - 1
                        ? rawRef[(lastSlash + 1)..]
                        : rawRef;
                }

                // Detached HEAD commit hash -> short 7-char SHA
                return line.Length >= 7 ? line[..7] : line;
            }
            catch (IOException)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private WatchedEntry? TryCreateEntry(string targetId, bool isProject, string gitDir, string initialBranch)
    {
        try
        {
            var headPath = Path.Combine(gitDir, "HEAD");
            var watcher = new FileSystemWatcher(gitDir)
            {
                Filter = "HEAD*",
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = false
            };

            var entry = new WatchedEntry(targetId, isProject, gitDir, headPath, initialBranch, watcher, OnHeadDetected);
            watcher.Changed += entry.OnFileSystemEvent;
            watcher.Created += entry.OnFileSystemEvent;
            watcher.Renamed += entry.OnRenamedEvent;
            watcher.EnableRaisingEvents = true;
            return entry;
        }
        catch
        {
            return null;
        }
    }

    private void OnHeadDetected(string targetId, bool isProject, string branchName)
    {
        if (_disposed)
        {
            return;
        }

        BranchChanged?.Invoke(this, (targetId, isProject, branchName));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                entry.Dispose();
            }

            _entries.Clear();
        }
    }

    private sealed class WatchedEntry : IDisposable
    {
        private readonly string _targetId;
        private readonly bool _isProject;
        private readonly string _headPath;
        private readonly FileSystemWatcher _watcher;
        private readonly Action<string, bool, string> _onBranchChanged;
        private readonly object _debounceSync = new();
        private CancellationTokenSource? _debounceCts;
        private string _lastBranch;
        private bool _disposed;

        public string GitDir { get; }

        public WatchedEntry(
            string targetId,
            bool isProject,
            string gitDir,
            string headPath,
            string initialBranch,
            FileSystemWatcher watcher,
            Action<string, bool, string> onBranchChanged)
        {
            _targetId = targetId;
            _isProject = isProject;
            GitDir = gitDir;
            _headPath = headPath;
            _lastBranch = initialBranch?.Trim() ?? string.Empty;
            _watcher = watcher;
            _onBranchChanged = onBranchChanged;
        }

        public void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            if (string.Equals(e.Name, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleCheck();
            }
        }

        public void OnRenamedEvent(object sender, RenamedEventArgs e)
        {
            if (string.Equals(e.Name, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleCheck();
            }
        }

        private void ScheduleCheck()
        {
            CancellationToken token;
            lock (_debounceSync)
            {
                if (_disposed)
                {
                    return;
                }

                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = new CancellationTokenSource();
                token = _debounceCts.Token;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(DebounceMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    var branch = TryReadBranchFromHeadFile(_headPath);
                    if (string.IsNullOrWhiteSpace(branch))
                    {
                        return;
                    }

                    bool changed;
                    lock (_debounceSync)
                    {
                        changed = !string.Equals(_lastBranch, branch, StringComparison.Ordinal);
                        if (changed)
                        {
                            _lastBranch = branch;
                        }
                    }

                    if (changed && !_disposed)
                    {
                        _onBranchChanged(_targetId, _isProject, branch);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Debounced by a newer event.
                }
                catch
                {
                    // Best-effort watcher; never crash background thread.
                }
            }, CancellationToken.None);
        }

        public void Dispose()
        {
            lock (_debounceSync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
            }

            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Changed -= OnFileSystemEvent;
                _watcher.Created -= OnFileSystemEvent;
                _watcher.Renamed -= OnRenamedEvent;
                _watcher.Dispose();
            }
            catch
            {
                // Ignore watcher disposal errors.
            }
        }
    }
}
