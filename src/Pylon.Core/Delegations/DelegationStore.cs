using System.Text;
using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Core.Delegations;

/// <summary>
/// Thread-safe, atomic JSON persistence store for assistant bot delegations (~/.pylon/delegations.json)
/// with optional file-system watching so external updates from the assistant bot CLI appear immediately.
/// </summary>
public sealed class DelegationStore : IDisposable
{
    private readonly object _sync = new();
    private readonly string _filePath;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private DateTimeOffset _lastSelfWriteUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public string FilePath => _filePath;

    public event EventHandler<DelegationBoardState>? Changed;

    public DelegationStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? PylonPaths.DefaultDelegationsFilePath
            : Path.GetFullPath(filePath);
    }

    public DelegationBoardState Load()
    {
        lock (_sync)
        {
            return LoadCore();
        }
    }

    public DelegationBoardState Save(DelegationBoardState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        DelegationBoardState normalized;
        lock (_sync)
        {
            normalized = NormalizeBoard(state);
            WriteCore(normalized);
        }

        Changed?.Invoke(this, normalized);
        return normalized;
    }

    public DelegationBoardState Mutate(Func<DelegationBoardState, DelegationBoardState> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        DelegationBoardState updated;
        lock (_sync)
        {
            var current = LoadCore();
            updated = NormalizeBoard(updater(current));
            WriteCore(updated);
        }

        Changed?.Invoke(this, updated);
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

    public DelegationBoardState Remove(string delegationId)
    {
        if (string.IsNullOrWhiteSpace(delegationId))
        {
            return Load();
        }

        return Mutate(board =>
        {
            var list = board.Delegations
                .Where(d => !string.Equals(d.DelegationId, delegationId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            return board with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                Delegations = list
            };
        });
    }

    public void StartWatching()
    {
        lock (_sync)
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
        lock (_sync)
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

    private DelegationBoardState LoadCore()
    {
        if (!File.Exists(_filePath))
        {
            return DelegationBoardState.Empty();
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var raw = File.ReadAllText(_filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return DelegationBoardState.Empty();
                }

                // Allow either a full DelegationBoardState object or a bare array of DelegationItem objects.
                var trimmed = raw.TrimStart();
                if (trimmed.StartsWith('['))
                {
                    var items = JsonSerializer.Deserialize<List<DelegationItem>>(raw, DelegationJson.SerializerOptions) ?? [];
                    return NormalizeBoard(new DelegationBoardState(
                        DelegationBoardState.CurrentSchemaVersion,
                        DelegationBoardState.DefaultAssistantName,
                        DateTimeOffset.UtcNow,
                        items));
                }

                var parsed = JsonSerializer.Deserialize<DelegationBoardState>(raw, DelegationJson.SerializerOptions);
                return parsed is null ? DelegationBoardState.Empty() : NormalizeBoard(parsed);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(40);
            }
            catch
            {
                return DelegationBoardState.Empty();
            }
        }

        return DelegationBoardState.Empty();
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
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _lastSelfWriteUtc = DateTimeOffset.UtcNow;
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
        lock (_sync)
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
