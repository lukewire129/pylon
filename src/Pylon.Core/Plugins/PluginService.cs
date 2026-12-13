using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins;

public enum PluginStatus
{
    /// <summary>Installed but switched off.</summary>
    Disabled,
    /// <summary>Switched on, process is up.</summary>
    Running,
    /// <summary>Switched on, process is starting or waiting to restart.</summary>
    Starting,
    /// <summary>Switched on but keeps crashing; stopped until toggled again.</summary>
    Failed,
    /// <summary>Cannot run: broken plugin.json, Node.js or a required tool (gh/glab) missing.</summary>
    Unavailable,
    /// <summary>Installed but a required setting is still empty.</summary>
    NeedsSetup
}

public sealed record PluginInfo(
    string Id,
    string Name,
    string Version,
    string Description,
    bool IsEnabled,
    PluginStatus Status,
    string Detail,
    bool HasCard,
    string Directory,
    IReadOnlyList<string> ToolLines,
    int BadgeCount = 0)
{
    public bool CanToggle => IsEnabled || Status is not (PluginStatus.Unavailable or PluginStatus.NeedsSetup);
}

public sealed record PluginConfigView(IReadOnlyList<PluginConfigField> Fields, IReadOnlyDictionary<string, string> Values);

public sealed record PluginConfigSaveResult(bool Succeeded, IReadOnlyDictionary<string, string> Errors);

/// <summary>What the card window needs: the page to show and the file the plugin writes its data to.</summary>
public sealed record PluginCardInfo(string PluginId, string Title, string PluginDirectory, string Entry, string DataDirectory)
{
    public const string ItemsFileName = "items.json";
    public string ItemsFilePath => Path.Combine(DataDirectory, ItemsFileName);
}

public interface IPluginService : IDisposable
{
    IReadOnlyList<PluginInfo> Plugins { get; }
    NodeRuntimeInfo Node { get; }
    string PluginsDirectory { get; }
    event Action? Changed;

    /// <summary>Re-checks Node.js, syncs bundled plugins into ~/.pylon/plugins and rescans the folder.</summary>
    void Refresh();
    /// <summary>Starts every plugin the user switched on (call once at app start).</summary>
    void StartEnabled();
    bool SetEnabled(string id, bool enabled);
    IReadOnlyList<string> GetLogs(string id);
    PluginConfigView? GetConfig(string id);
    /// <summary>Validates and stores the settings, re-checks required tools and restarts the plugin if it is on.</summary>
    PluginConfigSaveResult SaveConfig(string id, IReadOnlyDictionary<string, string> values);
    PluginCardInfo? GetCard(string id);
    /// <summary>Re-reads badgeCount from each running plugin's items.json and notifies listeners if any changed.</summary>
    void RefreshBadges();
    void StopAll();
}

public sealed class PluginService : IPluginService
{
    private const int MaxLogLines = 500;
    private const int MaxConsecutiveFailures = 3;
    private const long MaxItemsFileBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan HealthyRunTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultBadgePollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan[] DefaultBackoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private sealed class Slot
    {
        public string Id = "";
        public string Directory = "";
        public PluginManifest? Manifest;
        public string? ManifestError;
        public Dictionary<string, string> Config = new(StringComparer.Ordinal);
        public IPluginProcess? Process;
        public int Generation;
        public int Failures;
        public DateTimeOffset StartedAt;
        public bool Failed;
        public bool RestartPending;
        public CancellationTokenSource? RestartCts;
        public int BadgeCount;
        public DateTime BadgeLastWriteUtc;
        public long BadgeLastLength = -1;
        public readonly Queue<string> Logs = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);
    // Stopped processes are disposed outside _gate: Process.Dispose can wait for output/exit callbacks, and those take _gate.
    private readonly List<IPluginProcess> _graveyard = [];
    private readonly IPluginProcessLauncher _launcher;
    private readonly INodeRuntimeProbe _nodeProbe;
    private readonly string? _bundledDirectory;
    private readonly string _dataDirectory;
    private readonly string _stateFilePath;
    private readonly TimeSpan[] _backoff;
    private readonly IPluginToolChecker _toolChecker;
    private readonly Dictionary<string, PluginToolStatus> _toolStatus = new(StringComparer.Ordinal);
    private readonly Timer? _badgeTimer;
    private int _badgePollBusy;
    private bool _disposed;
    private bool _started;
    private IReadOnlyList<PluginInfo> _snapshot = [];

    public string PluginsDirectory { get; }
    public NodeRuntimeInfo Node { get; private set; } = NodeRuntimeInfo.Missing;
    public IReadOnlyList<PluginInfo> Plugins { get { lock (_gate) { return _snapshot; } } }
    public event Action? Changed;

    public PluginService(
        IPluginProcessLauncher launcher,
        INodeRuntimeProbe nodeProbe,
        string? pluginsDirectory = null,
        string? bundledDirectory = null,
        string? dataDirectory = null,
        string? stateFilePath = null,
        TimeSpan[]? restartBackoff = null,
        IPluginToolChecker? toolChecker = null,
        TimeSpan? badgePollInterval = null)
    {
        _toolChecker = toolChecker ?? new PluginToolChecker();
        _backoff = restartBackoff is { Length: > 0 } ? restartBackoff : DefaultBackoff;
        _launcher = launcher;
        _nodeProbe = nodeProbe;
        PluginsDirectory = pluginsDirectory ?? Path.Combine(PylonPaths.UserRootDirectory, "plugins");
        _bundledDirectory = bundledDirectory;
        _dataDirectory = dataDirectory ?? Path.Combine(PylonPaths.UserRootDirectory, "plugin-data");
        _stateFilePath = stateFilePath ?? Path.Combine(PylonPaths.UserRootDirectory, "plugins.json");
        LoadEnabledState();

        var poll = badgePollInterval ?? DefaultBadgePollInterval;
        if (poll > TimeSpan.Zero && poll != Timeout.InfiniteTimeSpan)
        {
            _badgeTimer = new Timer(_ => PollBadgesTick(), null, poll, poll);
        }
    }

    public void Refresh()
    {
        var node = _nodeProbe.Probe();
        List<Slot> removed = [];
        List<(string Name, string? Host)> needed;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Node = node;
            SyncBundledPlugins();

            var found = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(PluginsDirectory))
            {
                foreach (var dir in Directory.GetDirectories(PluginsDirectory))
                {
                    var id = Path.GetFileName(dir);
                    found.Add(id);
                    if (!_slots.TryGetValue(id, out var slot))
                    {
                        slot = new Slot { Id = id };
                        _slots[id] = slot;
                    }

                    slot.Directory = dir;
                    var parsed = PluginManifestParser.ParseFile(dir);
                    slot.Manifest = parsed.Manifest;
                    slot.ManifestError = parsed.Error;
                    slot.Config = parsed.Manifest is null
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : PluginConfig.Load(parsed.Manifest, _dataDirectory);
                }
            }

            foreach (var id in _slots.Keys.Where(k => !found.Contains(k)).ToList())
            {
                removed.Add(_slots[id]);
                _slots.Remove(id);
            }

            needed = _slots.Values.SelectMany(ActiveTools).ToList();
        }

        // `gh auth status` and friends start processes: never under the lock.
        var results = RunToolChecks(needed);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var (key, status) in results)
            {
                _toolStatus[key] = status;
            }

            foreach (var slot in removed)
            {
                StopLocked(slot);
            }

            foreach (var slot in _slots.Values)
            {
                // A manifest that became invalid or a Node/tool that disappeared must not keep a stale process alive.
                if (slot.Process is not null && !CanRun(slot, out _))
                {
                    StopLocked(slot);
                }
            }

            // After startup, a rescan also (re)starts enabled plugins: Node just got installed, or a bundled update replaced files.
            if (_started)
            {
                foreach (var slot in _slots.Values.Where(s => _enabled.Contains(s.Id) && !s.Failed))
                {
                    StartLocked(slot);
                }
            }
        }

        UpdateBadges();
        PublishSnapshot();
    }

    public void StartEnabled()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _started = true;
            foreach (var slot in _slots.Values.Where(s => _enabled.Contains(s.Id)))
            {
                StartLocked(slot);
            }
        }

        UpdateBadges();
        PublishSnapshot();
    }

    public bool SetEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var slot))
            {
                return false;
            }

            if (enabled)
            {
                if (!CanRun(slot, out _))
                {
                    return false;
                }

                _enabled.Add(id);
                slot.Failures = 0;
                slot.Failed = false;
                StartLocked(slot);
            }
            else
            {
                _enabled.Remove(id);
                StopLocked(slot);
            }

            SaveEnabledState();
        }

        if (enabled)
        {
            UpdateBadges();
        }

        PublishSnapshot();
        return true;
    }

    public PluginConfigView? GetConfig(string id)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(id, out var slot) || slot.Manifest is null || slot.Manifest.ConfigFields.Count == 0)
            {
                return null;
            }

            return new PluginConfigView(slot.Manifest.ConfigFields, new Dictionary<string, string>(slot.Config, StringComparer.Ordinal));
        }
    }

    public PluginConfigSaveResult SaveConfig(string id, IReadOnlyDictionary<string, string> values)
    {
        PluginManifest manifest;
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var existing) || existing.Manifest is null)
            {
                return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = "플러그인을 찾을 수 없습니다." });
            }

            manifest = existing.Manifest;
        }

        var errors = PluginConfig.Validate(manifest, values);
        if (errors.Count > 0)
        {
            return new PluginConfigSaveResult(false, errors);
        }

        try
        {
            PluginConfig.Save(manifest, _dataDirectory, values);
        }
        catch (Exception ex)
        {
            return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = $"설정을 저장할 수 없습니다: {ex.Message}" });
        }

        List<(string Name, string? Host)> needed;
        lock (_gate)
        {
            if (!_slots.TryGetValue(id, out var slot))
            {
                return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = "플러그인을 찾을 수 없습니다." });
            }

            slot.Config = PluginConfig.Load(manifest, _dataDirectory);
            needed = ActiveTools(slot).ToList();
        }

        var results = RunToolChecks(needed);

        lock (_gate)
        {
            if (!_disposed && _slots.TryGetValue(id, out var slot))
            {
                foreach (var (key, status) in results)
                {
                    _toolStatus[key] = status;
                }

                // New settings take effect through a restart; a plugin that can no longer run just stays stopped.
                StopLocked(slot);
                slot.Failures = 0;
                slot.Failed = false;
            }
        }

        DrainGraveyard(); // the old process must be gone before the new one starts

        lock (_gate)
        {
            if (!_disposed && _slots.TryGetValue(id, out var slot) && _enabled.Contains(id))
            {
                StartLocked(slot);
            }
        }

        PublishSnapshot();
        return new PluginConfigSaveResult(true, new Dictionary<string, string>());
    }

    public PluginCardInfo? GetCard(string id)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(id, out var slot) || slot.Manifest?.Card is not { } card)
            {
                return null;
            }

            return new PluginCardInfo(id, card.Title, slot.Directory, card.Entry, Path.Combine(_dataDirectory, id));
        }
    }

    public IReadOnlyList<string> GetLogs(string id)
    {
        lock (_gate)
        {
            return _slots.TryGetValue(id, out var slot) ? slot.Logs.ToArray() : [];
        }
    }

    public void RefreshBadges()
    {
        if (UpdateBadges())
        {
            PublishSnapshot();
        }
    }

    public void StopAll()
    {
        lock (_gate)
        {
            foreach (var slot in _slots.Values)
            {
                StopLocked(slot);
            }
        }

        PublishSnapshot();
    }

    public void Dispose()
    {
        _badgeTimer?.Dispose();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var slot in _slots.Values)
            {
                StopLocked(slot);
            }
        }

        DrainGraveyard();
    }

    // ---- internals (all *Locked members require _gate) ----

    private bool CanRun(Slot slot, out string reason) => CanRun(slot, out reason, out _);

    private bool CanRun(Slot slot, out string reason, out bool needsSetup)
    {
        needsSetup = false;
        if (slot.Manifest is null)
        {
            reason = slot.ManifestError ?? "plugin.json 오류";
            return false;
        }

        if (!Node.IsAvailable)
        {
            reason = "Node.js가 설치되어 있지 않습니다.";
            return false;
        }

        if (!Node.Meets(slot.Manifest.MinNodeMajor))
        {
            reason = $"Node.js {slot.Manifest.MinNodeMajor} 이상이 필요합니다. (현재 {Node.Version})";
            return false;
        }

        if (PluginConfig.FirstMissingRequired(slot.Manifest, slot.Config) is { } missing)
        {
            reason = $"설정이 필요합니다: {missing.Label}";
            needsSetup = true;
            return false;
        }

        foreach (var (name, host) in ActiveTools(slot))
        {
            if (!_toolStatus.TryGetValue(ToolKey(name, host), out var tool))
            {
                reason = $"{name} 확인 중입니다.";
                return false;
            }

            if (!tool.IsReady)
            {
                reason = tool.Detail;
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    private static string ToolKey(string name, string? host) => $"{name}|{host}";

    /// <summary>Tools the plugin needs with its current settings (e.g. gh only while host == github).</summary>
    private static IEnumerable<(string Name, string? Host)> ActiveTools(Slot slot)
    {
        if (slot.Manifest is null)
        {
            yield break;
        }

        foreach (var req in slot.Manifest.ToolRequirements)
        {
            if (req.WhenKey is not null
                && !(slot.Config.TryGetValue(req.WhenKey, out var current) && string.Equals(current, req.WhenValue, StringComparison.Ordinal)))
            {
                continue;
            }

            string? host = null;
            if (req.HostConfigKey is not null && slot.Config.TryGetValue(req.HostConfigKey, out var h) && !string.IsNullOrWhiteSpace(h))
            {
                host = h.Trim();
            }

            yield return (req.Name, host);
        }
    }

    private List<(string Key, PluginToolStatus Status)> RunToolChecks(IEnumerable<(string Name, string? Host)> needed)
    {
        var results = new List<(string, PluginToolStatus)>();
        foreach (var (name, host) in needed.Distinct())
        {
            results.Add((ToolKey(name, host), _toolChecker.Check(name, host)));
        }

        return results;
    }

    private void StartLocked(Slot slot)
    {
        if (_disposed || slot.Process is not null || slot.RestartPending || slot.Manifest is null || !CanRun(slot, out _))
        {
            return;
        }

        var manifest = slot.Manifest;
        var dataDir = Path.Combine(_dataDirectory, slot.Id);
        try
        {
            Directory.CreateDirectory(dataDir);
        }
        catch
        {
            // Plugin can still run without a data dir; it will fail on its own if it needs one.
        }

        var generation = ++slot.Generation;
        var spec = new PluginLaunchSpec(
            Node.Path!,
            manifest.Run.Args,
            slot.Directory,
            new Dictionary<string, string>
            {
                ["PYLON_PLUGIN_ID"] = slot.Id,
                ["PYLON_PLUGIN_DIR"] = slot.Directory,
                ["PYLON_PLUGIN_DATA_DIR"] = dataDir
            });

        try
        {
            slot.StartedAt = DateTimeOffset.UtcNow;
            slot.Process = _launcher.Start(
                spec,
                line => OnOutput(slot, generation, line),
                code => OnExited(slot, generation, code));
            slot.BadgeLastLength = -1; // pick up any existing items.json on next poll
            AppendLog(slot, $"[pylon] 시작됨 (node {Node.Version})");
        }
        catch (Exception ex)
        {
            slot.Process = null;
            AppendLog(slot, $"[pylon] 시작 실패: {ex.Message}");
            RegisterFailureLocked(slot, TimeSpan.Zero);
        }
    }

    private void StopLocked(Slot slot)
    {
        slot.Generation++; // invalidates callbacks of the old process
        slot.RestartCts?.Cancel();
        slot.RestartCts = null;
        slot.RestartPending = false;
        var process = slot.Process;
        slot.Process = null;
        if (process is not null)
        {
            AppendLog(slot, "[pylon] 중지됨");
            _graveyard.Add(process);
        }
    }

    /// <summary>Kills and disposes processes that were stopped under the lock. Call without holding _gate.</summary>
    private void DrainGraveyard()
    {
        IPluginProcess[] dead;
        lock (_gate)
        {
            dead = _graveyard.ToArray();
            _graveyard.Clear();
        }

        foreach (var process in dead)
        {
            try { process.Dispose(); } catch { /* already gone */ }
        }
    }

    private void OnOutput(Slot slot, int generation, string line)
    {
        lock (_gate)
        {
            if (slot.Generation == generation)
            {
                AppendLog(slot, line);
            }
        }
    }

    private void OnExited(Slot slot, int generation, int exitCode)
    {
        lock (_gate)
        {
            if (_disposed || slot.Generation != generation)
            {
                return; // intentional stop or superseded process
            }

            var ranFor = DateTimeOffset.UtcNow - slot.StartedAt;
            if (slot.Process is not null)
            {
                _graveyard.Add(slot.Process);
            }

            slot.Process = null;
            AppendLog(slot, $"[pylon] 종료됨 (코드 {exitCode}, {ranFor.TotalSeconds:0}초 실행)");
            RegisterFailureLocked(slot, ranFor);
        }

        DrainGraveyard();
        PublishSnapshot();
    }

    private void RegisterFailureLocked(Slot slot, TimeSpan ranFor)
    {
        if (!_enabled.Contains(slot.Id))
        {
            return;
        }

        slot.Failures = ranFor >= HealthyRunTime ? 1 : slot.Failures + 1;
        if (slot.Failures > MaxConsecutiveFailures)
        {
            slot.Failed = true;
            AppendLog(slot, $"[pylon] 연속 {MaxConsecutiveFailures}회 비정상 종료되어 재시작을 멈춥니다. 끄고 다시 켜면 재시도합니다.");
            return;
        }

        var delay = _backoff[Math.Min(slot.Failures - 1, _backoff.Length - 1)];
        slot.RestartPending = true;
        var cts = new CancellationTokenSource();
        slot.RestartCts = cts;
        var generation = slot.Generation;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed || slot.Generation != generation || !_enabled.Contains(slot.Id))
                {
                    return;
                }

                slot.RestartPending = false;
                slot.RestartCts = null;
                StartLocked(slot);
            }

            PublishSnapshot();
        });
    }

    private static void AppendLog(Slot slot, string line)
    {
        slot.Logs.Enqueue(line);
        while (slot.Logs.Count > MaxLogLines)
        {
            slot.Logs.Dequeue();
        }
    }

    private void PublishSnapshot()
    {
        DrainGraveyard();
        lock (_gate)
        {
            _snapshot = _slots.Values
                .OrderBy(s => s.Manifest?.Name ?? s.Id, StringComparer.CurrentCultureIgnoreCase)
                .Select(BuildInfo)
                .ToList();
        }

        Changed?.Invoke();
    }

    private PluginInfo BuildInfo(Slot slot)
    {
        var enabled = _enabled.Contains(slot.Id);
        var name = slot.Manifest?.Name ?? slot.Id;
        var version = slot.Manifest?.Version ?? string.Empty;
        var description = slot.Manifest?.Description ?? string.Empty;
        var hasCard = slot.Manifest?.Card is not null;

        PluginStatus status;
        string detail;
        if (!CanRun(slot, out var reason, out var needsSetup))
        {
            status = needsSetup ? PluginStatus.NeedsSetup : PluginStatus.Unavailable;
            detail = reason;
        }
        else if (!enabled)
        {
            status = PluginStatus.Disabled;
            detail = "사용 안 함";
        }
        else if (slot.Failed)
        {
            status = PluginStatus.Failed;
            detail = "오류로 중지됨";
        }
        else if (slot.Process is not null && !slot.Process.HasExited)
        {
            status = PluginStatus.Running;
            detail = "실행 중";
        }
        else
        {
            status = PluginStatus.Starting;
            detail = slot.RestartPending ? "재시작 대기 중" : "시작 중";
        }

        var toolLines = ActiveTools(slot)
            .Select(t => _toolStatus.TryGetValue(ToolKey(t.Name, t.Host), out var st) ? st.Detail : $"{t.Name} 확인 중…")
            .ToList();

        var badgeCount = status == PluginStatus.Running ? slot.BadgeCount : 0;
        return new PluginInfo(slot.Id, name, version, description, enabled, status, detail, hasCard, slot.Directory, toolLines, badgeCount);
    }

    private void PollBadgesTick()
    {
        if (Interlocked.Exchange(ref _badgePollBusy, 1) == 1)
        {
            return;
        }

        try
        {
            if (UpdateBadges())
            {
                PublishSnapshot();
            }
        }
        finally
        {
            Volatile.Write(ref _badgePollBusy, 0);
        }
    }

    private bool UpdateBadges()
    {
        List<(string Id, string Path, DateTime LastWriteUtc, long LastLength)> targets;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            targets = _slots.Values
                .Where(s => _enabled.Contains(s.Id) && s.Process is not null && !s.Process.HasExited)
                .Select(s => (s.Id, Path.Combine(_dataDirectory, s.Id, PluginCardInfo.ItemsFileName), s.BadgeLastWriteUtc, s.BadgeLastLength))
                .ToList();
        }

        if (targets.Count == 0)
        {
            return false;
        }

        var updates = new List<(string Id, int BadgeCount, DateTime LastWriteUtc, long LastLength)>();
        foreach (var (id, path, lastWriteUtc, lastLength) in targets)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    if (lastLength != 0)
                    {
                        updates.Add((id, 0, DateTime.MinValue, 0));
                    }

                    continue;
                }

                if (info.LastWriteTimeUtc == lastWriteUtc && info.Length == lastLength)
                {
                    continue;
                }

                var count = ReadBadgeCount(info);
                updates.Add((id, count, info.LastWriteTimeUtc, info.Length));
            }
            catch
            {
                // Mid-write or locked file: retry on the next tick.
            }
        }

        if (updates.Count == 0)
        {
            return false;
        }

        var changed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            foreach (var (id, count, writeUtc, length) in updates)
            {
                if (_slots.TryGetValue(id, out var slot))
                {
                    slot.BadgeLastWriteUtc = writeUtc;
                    slot.BadgeLastLength = length;
                    if (slot.BadgeCount != count)
                    {
                        slot.BadgeCount = count;
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    private static int ReadBadgeCount(FileInfo info)
    {
        if (info.Length > MaxItemsFileBytes)
        {
            return 0;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(info.FullName));
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("badgeCount", out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out var count))
        {
            return Math.Max(0, count);
        }

        return 0;
    }

    private void SyncBundledPlugins()
    {
        if (string.IsNullOrWhiteSpace(_bundledDirectory) || !Directory.Exists(_bundledDirectory))
        {
            return;
        }

        foreach (var source in Directory.GetDirectories(_bundledDirectory))
        {
            try
            {
                var id = Path.GetFileName(source);
                var target = Path.Combine(PluginsDirectory, id);
                var bundled = PluginManifestParser.ParseFile(source).Manifest;
                if (bundled is null)
                {
                    continue;
                }

                var installed = Directory.Exists(target) ? PluginManifestParser.ParseFile(target).Manifest : null;
                if (installed is not null && !IsNewer(bundled.Version, installed.Version))
                {
                    continue;
                }

                if (_slots.TryGetValue(id, out var slot))
                {
                    StopLocked(slot); // files are about to change; it restarts below if enabled
                }

                CopyDirectory(source, target);
                if (slot is not null && _enabled.Contains(id))
                {
                    slot.Failures = 0;
                    slot.Failed = false;
                }
            }
            catch
            {
                // A broken bundled copy must not block the other plugins.
            }
        }
    }

    private static bool IsNewer(string candidate, string current)
        => Version.TryParse(candidate, out var a) && Version.TryParse(current, out var b)
            ? a > b
            : !string.Equals(candidate, current, StringComparison.Ordinal);

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    private void LoadEnabledState()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
            {
                return;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(_stateFilePath));
            if (doc.RootElement.TryGetProperty("enabled", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                    {
                        _enabled.Add(id);
                    }
                }
            }
        }
        catch
        {
            // Corrupt state file: start with everything off rather than failing startup.
        }
    }

    private void SaveEnabledState()
    {
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(new { enabled = _enabled.OrderBy(x => x, StringComparer.Ordinal).ToArray() });
            var tmp = _stateFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch
        {
            // Best effort; the toggle still applies for this session.
        }
    }
}
