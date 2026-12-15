namespace Pylon.Core.Services;

public interface IWorkspaceFileWatcherService : IDisposable
{
    event EventHandler<string>? FilesChanged;
    string? WatchedPath { get; }
    void Watch(string? directoryPath);
}

/// <summary>
/// Watches only the currently focused project/worktree directory for working-tree edits
/// and git index updates (add/commit/reset), while staying strictly separate from
/// <see cref="GitHeadWatcherService"/> (which watches HEAD across all repositories).
/// </summary>
public sealed class WorkspaceFileWatcherService : IWorkspaceFileWatcherService
{
    public const int DefaultDebounceMs = 350;
    private const int WatcherBufferSize = 65536;

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        ".idea",
        ".vscode",
        ".next",
        ".nuxt",
        ".turbo",
        ".cache",
        "dist",
        "build",
        "out",
        "target",
        "__pycache__",
        ".venv",
        "venv",
        "coverage",
        "TestResults",
        ".pytest_cache",
        ".gradle",
        ".mypy_cache",
        ".ruff_cache"
    };

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store",
        "Thumbs.db"
    };

    private static readonly string[] IgnoredFileExtensions =
    [
        ".tmp",
        ".temp",
        ".lock",
        ".swp",
        ".swo"
    ];

    private readonly int _debounceMs;
    private readonly object _sync = new();
    private WatchSession? _session;
    private bool _disposed;

    public event EventHandler<string>? FilesChanged;

    public string? WatchedPath
    {
        get
        {
            lock (_sync)
            {
                return _session?.TargetPath;
            }
        }
    }

    public WorkspaceFileWatcherService(int debounceMs = DefaultDebounceMs)
    {
        _debounceMs = Math.Max(20, debounceMs);
    }

    public void Watch(string? directoryPath)
    {
        var normalized = NormalizePath(directoryPath);
        if (string.IsNullOrWhiteSpace(normalized) || !Directory.Exists(normalized))
        {
            StopWatching();
            return;
        }

        WatchSession? oldSession = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_session is not null &&
                string.Equals(_session.TargetPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            oldSession = _session;
            _session = TryCreateSession(normalized);
        }

        oldSession?.Dispose();
    }

    private void StopWatching()
    {
        WatchSession? oldSession;
        lock (_sync)
        {
            oldSession = _session;
            _session = null;
        }

        oldSession?.Dispose();
    }

    private WatchSession? TryCreateSession(string targetPath)
    {
        FileSystemWatcher? worktreeWatcher = null;
        FileSystemWatcher? gitIndexWatcher = null;

        try
        {
            worktreeWatcher = new FileSystemWatcher(targetPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime,
                InternalBufferSize = WatcherBufferSize,
                EnableRaisingEvents = false
            };

            // Watch only the git index file (Filter = "index*") to catch `git add/commit/reset`
            // without overlapping GitHeadWatcherService (which watches "HEAD*").
            var gitDir = GitHeadWatcherService.ResolveGitDir(targetPath);
            if (!string.IsNullOrWhiteSpace(gitDir) && Directory.Exists(gitDir))
            {
                try
                {
                    gitIndexWatcher = new FileSystemWatcher(gitDir)
                    {
                        IncludeSubdirectories = false,
                        Filter = "index*",
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                        EnableRaisingEvents = false
                    };
                }
                catch
                {
                    gitIndexWatcher?.Dispose();
                    gitIndexWatcher = null;
                }
            }

            var session = new WatchSession(targetPath, worktreeWatcher, gitIndexWatcher, _debounceMs, OnSessionChanged);
            session.Start();
            return session;
        }
        catch
        {
            worktreeWatcher?.Dispose();
            gitIndexWatcher?.Dispose();
            return null;
        }
    }

    private void OnSessionChanged(string targetPath)
    {
        lock (_sync)
        {
            if (_disposed ||
                _session is null ||
                !string.Equals(_session.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        FilesChanged?.Invoke(this, targetPath);
    }

    public static bool ShouldIgnoreWorktreeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return true;
        }

        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (IgnoredDirectoryNames.Contains(segment))
            {
                return true;
            }
        }

        var fileName = segments[^1];
        if (IgnoredFileNames.Contains(fileName))
        {
            return true;
        }

        if (fileName.EndsWith('~') || fileName.StartsWith("~$", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var ext in IgnoredFileExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }

    public void Dispose()
    {
        WatchSession? oldSession;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            oldSession = _session;
            _session = null;
        }

        oldSession?.Dispose();
    }

    private sealed class WatchSession : IDisposable
    {
        private readonly FileSystemWatcher _worktreeWatcher;
        private readonly FileSystemWatcher? _gitIndexWatcher;
        private readonly int _debounceMs;
        private readonly Action<string> _onChanged;
        private readonly object _debounceSync = new();
        private CancellationTokenSource? _debounceCts;
        private bool _disposed;

        public string TargetPath { get; }

        public WatchSession(
            string targetPath,
            FileSystemWatcher worktreeWatcher,
            FileSystemWatcher? gitIndexWatcher,
            int debounceMs,
            Action<string> onChanged)
        {
            TargetPath = targetPath;
            _worktreeWatcher = worktreeWatcher;
            _gitIndexWatcher = gitIndexWatcher;
            _debounceMs = debounceMs;
            _onChanged = onChanged;
        }

        public void Start()
        {
            _worktreeWatcher.Changed += OnWorktreeEvent;
            _worktreeWatcher.Created += OnWorktreeEvent;
            _worktreeWatcher.Deleted += OnWorktreeEvent;
            _worktreeWatcher.Renamed += OnWorktreeRenamed;
            _worktreeWatcher.Error += OnWatcherError;
            _worktreeWatcher.EnableRaisingEvents = true;

            if (_gitIndexWatcher is not null)
            {
                _gitIndexWatcher.Changed += OnGitIndexEvent;
                _gitIndexWatcher.Created += OnGitIndexEvent;
                _gitIndexWatcher.Deleted += OnGitIndexEvent;
                _gitIndexWatcher.Renamed += OnGitIndexRenamed;
                _gitIndexWatcher.Error += OnWatcherError;
                _gitIndexWatcher.EnableRaisingEvents = true;
            }
        }

        private void OnWorktreeEvent(object sender, FileSystemEventArgs e)
        {
            if (ShouldIgnoreWorktreeRelativePath(e.Name))
            {
                return;
            }

            ScheduleNotify();
        }

        private void OnWorktreeRenamed(object sender, RenamedEventArgs e)
        {
            if (ShouldIgnoreWorktreeRelativePath(e.Name) && ShouldIgnoreWorktreeRelativePath(e.OldName))
            {
                return;
            }

            ScheduleNotify();
        }

        private void OnGitIndexEvent(object sender, FileSystemEventArgs e)
        {
            if (string.Equals(e.Name, "index", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleNotify();
            }
        }

        private void OnGitIndexRenamed(object sender, RenamedEventArgs e)
        {
            if (string.Equals(e.Name, "index", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleNotify();
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // On internal buffer overflow or transient watcher error, trigger a debounced refresh
            // so the UI catches up with missed events.
            ScheduleNotify();
        }

        private void ScheduleNotify()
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
                    await Task.Delay(_debounceMs, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    _onChanged(TargetPath);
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

            DisposeWatcher(_worktreeWatcher, isWorktree: true);
            if (_gitIndexWatcher is not null)
            {
                DisposeWatcher(_gitIndexWatcher, isWorktree: false);
            }
        }

        private void DisposeWatcher(FileSystemWatcher watcher, bool isWorktree)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                if (isWorktree)
                {
                    watcher.Changed -= OnWorktreeEvent;
                    watcher.Created -= OnWorktreeEvent;
                    watcher.Deleted -= OnWorktreeEvent;
                    watcher.Renamed -= OnWorktreeRenamed;
                }
                else
                {
                    watcher.Changed -= OnGitIndexEvent;
                    watcher.Created -= OnGitIndexEvent;
                    watcher.Deleted -= OnGitIndexEvent;
                    watcher.Renamed -= OnGitIndexRenamed;
                }

                watcher.Error -= OnWatcherError;
                watcher.Dispose();
            }
            catch
            {
                // Ignore disposal errors.
            }
        }
    }
}
