using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.Notifications;

public interface IPluginNotificationService : IDisposable
{
    IReadOnlyList<PluginNotification> Notifications { get; }
    int UnreadCount { get; }

    event Action? Changed;
    event Action<PluginNotification>? NotificationAdded;
    event Action<string, string?>? NavigateRequested;

    void ProcessItemsFile(PluginItemsFileChangedEvent ev);
    bool Enqueue(PluginNotification notification, bool allowToast = true);
    void MarkRead(string notificationId);
    void MarkAllRead();
    void Dismiss(string notificationId);
    void ClearAll();
    void RequestNavigate(string pluginId, string? itemId, string? notificationId = null);
}

/// <summary>
/// Core notification queue and deduplication engine.
/// Plugins only write facts into <c>items.json</c>; this service deduplicates by item id,
/// applies manifest config filters and quiet hours, queues in-app notifications, and dispatches
/// Windows toast notifications via <see cref="IWindowsToastNotifier"/>.
/// </summary>
public sealed class PluginNotificationService : IPluginNotificationService
{
    private const string DedupFileName = "notified.json";
    private const int MaxQueueSize = 100;
    private const int MaxDedupEntriesPerPlugin = 2000;
    private const int MaxIndividualToastsPerBatch = 3;

    private sealed class DedupBucket
    {
        public readonly HashSet<string> Set = new(StringComparer.Ordinal);
        public readonly Queue<string> Order = new();
    }

    private readonly object _gate = new();
    private readonly List<PluginNotification> _queue = [];
    private readonly Dictionary<string, DedupBucket> _dedup = new(StringComparer.Ordinal);
    private readonly string _dataDirectory;
    private readonly IWindowsToastNotifier? _toastNotifier;
    private readonly Func<DateTimeOffset> _nowProvider;
    private IPluginService? _pluginService;
    private bool _disposed;

    public event Action? Changed;
    public event Action<PluginNotification>? NotificationAdded;
    public event Action<string, string?>? NavigateRequested;

    public PluginNotificationService(
        IWindowsToastNotifier? toastNotifier = null,
        string? dataDirectory = null,
        Func<DateTimeOffset>? nowProvider = null,
        IPluginService? pluginService = null)
    {
        _toastNotifier = toastNotifier;
        _dataDirectory = dataDirectory ?? Path.Combine(PylonPaths.UserRootDirectory, "plugin-data");
        _nowProvider = nowProvider ?? (() => DateTimeOffset.Now);
        _pluginService = pluginService;

        if (_toastNotifier is not null)
        {
            _toastNotifier.Activated += OnToastActivated;
        }

        if (_pluginService is not null)
        {
            _pluginService.ItemsFileUpdated += ProcessItemsFile;
        }
    }

    public IReadOnlyList<PluginNotification> Notifications
    {
        get
        {
            lock (_gate)
            {
                return _queue.ToArray();
            }
        }
    }

    public int UnreadCount
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count(n => !n.IsRead);
            }
        }
    }

    public void ProcessItemsFile(PluginItemsFileChangedEvent ev)
    {
        if (string.IsNullOrWhiteSpace(ev.PluginId) || string.IsNullOrWhiteSpace(ev.ItemsFilePath))
        {
            return;
        }

        var nowLocal = _nowProvider();
        var nowUtc = nowLocal.ToUniversalTime();
        var candidates = PluginNotificationReader.ReadCandidates(ev.PluginId, ev.PluginName, ev.ItemsFilePath, nowUtc);
        if (candidates.Count == 0)
        {
            return;
        }

        var settings = PluginNotificationSettings.FromConfig(ev.Config);
        var allowToast = settings.NotifyToast && !settings.IsQuietHours(nowLocal);

        var added = new List<PluginNotification>();
        var dedupDirty = false;
        string[]? snapshotToSave = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var bucket = GetOrLoadBucketLocked(ev.PluginId);
            foreach (var candidate in candidates)
            {
                if (!bucket.Set.Add(candidate.DedupKey))
                {
                    continue;
                }

                bucket.Order.Enqueue(candidate.DedupKey);
                while (bucket.Order.Count > MaxDedupEntriesPerPlugin)
                {
                    var oldest = bucket.Order.Dequeue();
                    bucket.Set.Remove(oldest);
                }

                dedupDirty = true;

                if (!settings.IsKindEnabled(candidate.Kind))
                {
                    continue;
                }

                _queue.Insert(0, candidate);
                if (_queue.Count > MaxQueueSize)
                {
                    _queue.RemoveRange(MaxQueueSize, _queue.Count - MaxQueueSize);
                }

                added.Add(candidate);
            }

            if (dedupDirty)
            {
                snapshotToSave = bucket.Order.ToArray();
            }
        }

        if (snapshotToSave is not null)
        {
            SaveDedupKeys(ev.PluginId, snapshotToSave);
        }

        if (added.Count == 0)
        {
            return;
        }

        foreach (var item in added)
        {
            NotificationAdded?.Invoke(item);
        }

        Changed?.Invoke();

        if (allowToast && _toastNotifier is not null)
        {
            DispatchToasts(ev.PluginId, ev.PluginName, added);
        }
    }

    public bool Enqueue(PluginNotification notification, bool allowToast = true)
    {
        string[]? snapshotToSave = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(notification.DedupKey))
            {
                var bucket = GetOrLoadBucketLocked(notification.PluginId);
                if (!bucket.Set.Add(notification.DedupKey))
                {
                    return false;
                }

                bucket.Order.Enqueue(notification.DedupKey);
                while (bucket.Order.Count > MaxDedupEntriesPerPlugin)
                {
                    var oldest = bucket.Order.Dequeue();
                    bucket.Set.Remove(oldest);
                }

                snapshotToSave = bucket.Order.ToArray();
            }

            _queue.Insert(0, notification);
            if (_queue.Count > MaxQueueSize)
            {
                _queue.RemoveRange(MaxQueueSize, _queue.Count - MaxQueueSize);
            }
        }

        if (snapshotToSave is not null)
        {
            SaveDedupKeys(notification.PluginId, snapshotToSave);
        }

        NotificationAdded?.Invoke(notification);
        Changed?.Invoke();

        if (allowToast)
        {
            TryShowToast(notification);
        }

        return true;
    }

    public void MarkRead(string notificationId)
    {
        var changed = false;
        lock (_gate)
        {
            for (var i = 0; i < _queue.Count; i++)
            {
                if (string.Equals(_queue[i].Id, notificationId, StringComparison.Ordinal) && !_queue[i].IsRead)
                {
                    _queue[i] = _queue[i] with { IsRead = true };
                    changed = true;
                    break;
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void MarkAllRead()
    {
        var changed = false;
        lock (_gate)
        {
            for (var i = 0; i < _queue.Count; i++)
            {
                if (!_queue[i].IsRead)
                {
                    _queue[i] = _queue[i] with { IsRead = true };
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void Dismiss(string notificationId)
    {
        var removed = false;
        lock (_gate)
        {
            removed = _queue.RemoveAll(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal)) > 0;
        }

        if (removed)
        {
            Changed?.Invoke();
        }
    }

    public void ClearAll()
    {
        var changed = false;
        lock (_gate)
        {
            if (_queue.Count > 0)
            {
                _queue.Clear();
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public void RequestNavigate(string pluginId, string? itemId, string? notificationId = null)
    {
        if (!string.IsNullOrWhiteSpace(notificationId))
        {
            MarkRead(notificationId);
        }

        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            NavigateRequested?.Invoke(pluginId, itemId);
        }
    }

    private void OnToastActivated(string pluginId, string? itemId, string? notificationId)
        => RequestNavigate(pluginId, itemId, notificationId);

    private void DispatchToasts(string pluginId, string pluginName, List<PluginNotification> added)
    {
        if (added.Count <= MaxIndividualToastsPerBatch)
        {
            foreach (var item in added)
            {
                TryShowToast(item);
            }

            return;
        }

        var individualCount = MaxIndividualToastsPerBatch - 1;
        for (var i = 0; i < individualCount; i++)
        {
            TryShowToast(added[i]);
        }

        try
        {
            _toastNotifier?.ShowSummary(pluginId, pluginName, added.Count - individualCount);
        }
        catch
        {
            // Never let a toast failure break plugin polling.
        }
    }

    private void TryShowToast(PluginNotification notification)
    {
        try
        {
            _toastNotifier?.Show(notification);
        }
        catch
        {
            // Never let a toast failure break notification queueing.
        }
    }

    private DedupBucket GetOrLoadBucketLocked(string pluginId)
    {
        if (_dedup.TryGetValue(pluginId, out var existing))
        {
            return existing;
        }

        var bucket = new DedupBucket();
        var path = DedupFilePath(pluginId);
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("seen", out var seenEl)
                    && seenEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in seenEl.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } key && bucket.Set.Add(key))
                        {
                            bucket.Order.Enqueue(key);
                        }
                    }

                    while (bucket.Order.Count > MaxDedupEntriesPerPlugin)
                    {
                        var oldest = bucket.Order.Dequeue();
                        bucket.Set.Remove(oldest);
                    }
                }
            }
        }
        catch
        {
            // Corrupt dedup file: start fresh rather than blocking notifications.
        }

        _dedup[pluginId] = bucket;
        return bucket;
    }

    private void SaveDedupKeys(string pluginId, string[] keys)
    {
        try
        {
            var path = DedupFilePath(pluginId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            var json = JsonSerializer.Serialize(new { seen = keys });
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    private string DedupFilePath(string pluginId) => Path.Combine(_dataDirectory, pluginId, DedupFileName);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (_toastNotifier is not null)
        {
            _toastNotifier.Activated -= OnToastActivated;
        }

        if (_pluginService is not null)
        {
            _pluginService.ItemsFileUpdated -= ProcessItemsFile;
            _pluginService = null;
        }
    }
}
