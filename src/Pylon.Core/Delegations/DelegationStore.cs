using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Core.Delegations;

/// <summary>
/// Thread-safe, cross-process locked, atomic JSON persistence store for assistant bot delegations
/// (~/.pylon/delegations.json) with optional file-system watching so external updates from the
/// assistant bot CLI appear immediately.
/// </summary>
public sealed class DelegationStore : IDisposable
{
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CrossProcessLockTimeout = TimeSpan.FromSeconds(10);

    private readonly object _watcherSync = new();
    private readonly object _pathLock;
    private readonly string _filePath;
    private readonly string _lockFilePath;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private DateTimeOffset _lastSelfWriteUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public string FilePath => _filePath;

    /// <summary>
    /// Directory where handoff markdown context files should be written for this store instance
    /// (isolated next to <see cref="FilePath"/> when using a custom/isolated store).
    /// </summary>
    public string HandoffsDirectory => PylonPaths.ResolveDelegationHandoffsDirectory(_filePath);

    public event EventHandler<DelegationBoardState>? Changed;

    public DelegationStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? PylonPaths.DefaultDelegationsFilePath
            : Path.GetFullPath(filePath);
        _lockFilePath = $"{_filePath}.lock";
        _pathLock = PathLocks.GetOrAdd(_filePath, static _ => new object());
    }

    public DelegationBoardState Load()
    {
        return ExecuteWithLock(LoadCore);
    }

    public DelegationBoardState Save(DelegationBoardState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var normalized = ExecuteWithLock(() =>
        {
            var next = NormalizeBoard(state);
            WriteCore(next);
            return next;
        });

        Changed?.Invoke(this, normalized);
        return normalized;
    }

    public DelegationBoardState Mutate(Func<DelegationBoardState, DelegationBoardState> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        var (changed, updated) = ExecuteWithLock(() =>
        {
            var current = LoadCore();
            var rawNext = updater(current);
            if (ReferenceEquals(rawNext, current))
            {
                return (false, current);
            }

            var next = NormalizeBoard(rawNext);
            WriteCore(next);
            return (true, next);
        });

        if (changed)
        {
            Changed?.Invoke(this, updated);
        }

        return updated;
    }

    public DelegationBoardState Upsert(DelegationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Mutate(board =>
        {
            var now = DateTimeOffset.UtcNow;
            var list = board.Delegations.ToList();
            var idx = list.FindIndex(d => string.Equals(d.DelegationId, item.DelegationId, StringComparison.OrdinalIgnoreCase));
            var normalizedItem = NormalizeItem(item, idx >= 0 ? list[idx] : null, now);
            if (idx >= 0)
            {
                list[idx] = normalizedItem;
            }
            else
            {
                list.Insert(0, normalizedItem);
            }

            return board with
            {
                UpdatedAt = now,
                Delegations = list
            };
        });
    }

    public bool TryRemove(string delegationId, out DelegationBoardState updatedBoard)
    {
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            updatedBoard = Load();
            return false;
        }

        var trimmed = delegationId.Trim();
        var (removed, board) = ExecuteWithLock(() =>
        {
            var current = LoadCore();
            var list = current.Delegations
                .Where(d => !string.Equals(d.DelegationId, trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (list.Count == current.Delegations.Count)
            {
                return (false, current);
            }

            var next = NormalizeBoard(current with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                Delegations = list
            });
            WriteCore(next);
            return (true, next);
        });

        updatedBoard = board;
        if (removed)
        {
            Changed?.Invoke(this, board);
        }

        return removed;
    }

    public DelegationBoardState Remove(string delegationId)
    {
        TryRemove(delegationId, out var board);
        return board;
    }

    public void StartWatching()
    {
        lock (_watcherSync)
        {
            if (_disposed || _watcher is not null)
            {
                return;
            }

            var directory = Path.GetDirectoryName(_filePath);
            var fileName = Path.GetFileName(_filePath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(directory);
                _watcher = new FileSystemWatcher(directory, fileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                _watcher.Changed += OnWatchedFileChanged;
                _watcher.Created += OnWatchedFileChanged;
                _watcher.Renamed += OnWatchedFileChanged;
                _watcher.Deleted += OnWatchedFileChanged;
            }
            catch
            {
                _watcher?.Dispose();
                _watcher = null;
            }
        }
    }

    public void ReloadAndNotify()
    {
        var state = Load();
        Changed?.Invoke(this, state);
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        lock (_watcherSync)
        {
            if (_disposed)
            {
                return;
            }

            if ((DateTimeOffset.UtcNow - _lastSelfWriteUtc) < TimeSpan.FromMilliseconds(250))
            {
                return;
            }

            _debounceTimer ??= new Timer(_ => NotifyFromWatch(), null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(120, Timeout.Infinite);
        }
    }

    private void NotifyFromWatch()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var state = Load();
            Changed?.Invoke(this, state);
        }
        catch
        {
            // Ignore transient read errors while another process is still replacing the file.
        }
    }

    private T ExecuteWithLock<T>(Func<T> action)
    {
        lock (_pathLock)
        {
            var dir = Path.GetDirectoryName(_lockFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var lockStream = AcquireCrossProcessFileLock(_lockFilePath, CrossProcessLockTimeout);
            return action();
        }
    }

    private static FileStream AcquireCrossProcessFileLock(string lockPath, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        var delayMs = 5;
        Exception? lastError = null;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (sw.Elapsed >= timeout)
                {
                    throw new IOException($"Timed out waiting for delegation store lock '{lockPath}'.", lastError);
                }

                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs + 5, 25);
            }
        }
    }

    private DelegationBoardState LoadCore()
    {
        if (!File.Exists(_filePath))
        {
            return DelegationBoardState.Empty();
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                string raw;
                using (var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    raw = reader.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new JsonException($"Delegation store file '{_filePath}' is empty.");
                }

                // Allow either a full DelegationBoardState object or a bare array of DelegationItem objects.
                var trimmed = raw.TrimStart();
                if (trimmed.StartsWith('['))
                {
                    var items = JsonSerializer.Deserialize<List<DelegationItem>>(raw, DelegationJson.SerializerOptions)
                        ?? throw new JsonException($"Delegation store file '{_filePath}' resolved to null.");
                    return NormalizeBoard(new DelegationBoardState(
                        DelegationBoardState.CurrentSchemaVersion,
                        DelegationBoardState.DefaultAssistantName,
                        DateTimeOffset.UtcNow,
                        items));
                }

                var parsed = JsonSerializer.Deserialize<DelegationBoardState>(raw, DelegationJson.SerializerOptions)
                    ?? throw new JsonException($"Delegation store file '{_filePath}' resolved to null.");
                return NormalizeBoard(parsed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }

        throw new IOException($"Failed to read delegation store file '{_filePath}'.");
    }

    private void WriteCore(DelegationBoardState state)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(state, DelegationJson.SerializerOptions);
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, utf8NoBom))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            _lastSelfWriteUtc = DateTimeOffset.UtcNow;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    File.Move(tempPath, _filePath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 7)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup race */ }
            }
        }
    }

    private static DelegationBoardState NormalizeBoard(DelegationBoardState board)
    {
        var now = board.UpdatedAt == default ? DateTimeOffset.UtcNow : board.UpdatedAt;
        var name = string.IsNullOrWhiteSpace(board.AssistantName)
            ? DelegationBoardState.DefaultAssistantName
            : board.AssistantName.Trim();
        var items = (board.Delegations ?? [])
            .Where(d => d is not null && !string.IsNullOrWhiteSpace(d.DelegationId))
            .Select(d => NormalizeItem(d, existing: null, now))
            .ToList();

        return new DelegationBoardState(
            DelegationBoardState.CurrentSchemaVersion,
            name,
            now,
            items);
    }

    private static DelegationItem NormalizeItem(DelegationItem item, DelegationItem? existing, DateTimeOffset now)
    {
        var progress = Math.Clamp(item.Progress, 0, 100);
        if (item.Status is DelegationStatus.WaitingDecision or DelegationStatus.Done && progress == 0)
        {
            progress = 100;
        }

        var agentType = DelegationAgentNames.NormalizeWireKey(item.AgentType);
        var nextTargets = item.NextTargets is { Count: > 0 }
            ? item.NextTargets.Select(DelegationAgentNames.NormalizeWireKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : DelegationAgentNames.DefaultNextTargets(agentType).ToList();

        var reportedAt = item.ReportedAt;
        if (item.Status == DelegationStatus.WaitingDecision && reportedAt is null)
        {
            reportedAt = existing?.Status == DelegationStatus.WaitingDecision
                ? existing.ReportedAt ?? now
                : now;
        }

        return item with
        {
            DelegationId = item.DelegationId.Trim(),
            Title = string.IsNullOrWhiteSpace(item.Title) ? item.DelegationId.Trim() : item.Title.Trim(),
            Repo = (item.Repo ?? string.Empty).Trim(),
            AgentType = agentType,
            SessionId = (item.SessionId ?? string.Empty).Trim(),
            Progress = progress,
            SpeechBubble = item.SpeechBubble ?? string.Empty,
            ReportSummary = item.ReportSummary ?? string.Empty,
            Findings = item.Findings ?? [],
            NextTargets = nextTargets,
            CreatedAt = item.CreatedAt ?? existing?.CreatedAt ?? now,
            UpdatedAt = item.UpdatedAt ?? now,
            ReportedAt = reportedAt
        };
    }

    public void Dispose()
    {
        lock (_watcherSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
                _watcher = null;
            }
        }
    }
}
