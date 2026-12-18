using System.Text.Json;
using Pylon.Core.Plugins.Catalog;
using Pylon.Core.Plugins.Notifications;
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
    int BadgeCount = 0,
    bool IsInstalled = true,
    bool CanUninstall = false,
    string? ImagePath = null,
    bool HasUpdate = false,
    string? SourceName = null)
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
    /// <summary>Raised when a running plugin writes a new <c>items.json</c> (used by core notification processing).</summary>
    event Action<PluginItemsFileChangedEvent>? ItemsFileUpdated;

    /// <summary>Re-checks Node.js, syncs bundled plugins into ~/.pylon/plugins and rescans the folder.</summary>
    void Refresh();
    /// <summary>Starts every plugin the user switched on (call once at app start).</summary>
    void StartEnabled();
    bool SetEnabled(string id, bool enabled);
    /// <summary>True when the user has this plugin switched on (known from the saved state, before the first <see cref="Refresh"/>).</summary>
    bool IsEnabled(string id);
    /// <summary>Downloads a catalog plugin into the plugins folder and switches it on (it starts once its settings are filled in). Blocks: call off the UI thread.</summary>
    CatalogOperationResult Install(string id);
    /// <summary>Replaces an installed plugin with the catalog's newer files; it keeps its on/off state, settings and data. Blocks.</summary>
    CatalogOperationResult Update(string id);
    /// <summary>Stops an installed catalog plugin and removes its files (settings and data are kept).</summary>
    CatalogOperationResult Uninstall(string id);

    IReadOnlyList<PluginSourceInfo> Sources { get; }
    DateTimeOffset? CatalogRefreshed { get; }
    /// <summary>Reads every plugin source (gh / glab) and updates the catalog. Blocks: call off the UI thread.</summary>
    void RefreshCatalog();
    CatalogOperationResult AddSource(string url);
    bool RemoveSource(string sourceId);
    IReadOnlyList<string> GetLogs(string id);
    PluginConfigView? GetConfig(string id);
    /// <summary>Validates and stores the settings, re-checks required tools and restarts the plugin if it is on.</summary>
    PluginConfigSaveResult SaveConfig(string id, IReadOnlyDictionary<string, string> values);
    /// <summary>Current values of the fields the plugin's own card page manages (manifest "hidden": true), as stored JSON text.</summary>
    IReadOnlyDictionary<string, string>? GetManagedConfig(string id);
    /// <summary>Saves one card-managed field (a list as JSON) like the settings form would: validates, writes, restarts the plugin.</summary>
    PluginConfigSaveResult SaveManagedConfig(string id, string key, string json);
    /// <summary>Runs the plugin's discover script with the (unsaved) form values and returns what it offers to pick from. Blocks: call off the UI thread.</summary>
    PluginDiscoverResult Discover(string id, IReadOnlyDictionary<string, string> values);
    PluginCardInfo? GetCard(string id);
    /// <summary>Re-reads badgeCount from each running plugin's items.json and notifies listeners if any changed.</summary>
    void RefreshBadges();
    void StopAll();
}

public sealed class PluginService : IPluginService
{
    private const int MaxLogLines = 500;
    private const int MaxConsecutiveFailures = 3;
    private static readonly TimeSpan HealthyRunTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultBadgePollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan[] DefaultBackoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private sealed class Slot
    {
        public string Id = "";
        public string Directory = "";
        public PluginManifest? Manifest;
        public string? ManifestError;
        public PluginInstallMarker? Marker;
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
    private readonly IPluginCatalog? _catalog;
    private readonly string _dataDirectory;
    private readonly string _stateFilePath;
    private readonly string? _devPluginsDirectory;
    private readonly TimeSpan[] _backoff;
    private readonly IPluginToolChecker _toolChecker;
    private readonly IPluginDiscoverRunner _discoverRunner;
    private readonly Dictionary<string, PluginToolStatus> _toolStatus = new(StringComparer.Ordinal);
    private readonly Timer? _badgeTimer;
    private int _badgePollBusy;
    private bool _disposed;
    private bool _started;
    private IReadOnlyList<PluginInfo> _snapshot = [];
    private List<PluginInfo> _available = [];

    public string PluginsDirectory { get; }
    public NodeRuntimeInfo Node { get; private set; } = NodeRuntimeInfo.Missing;
    public IReadOnlyList<PluginInfo> Plugins { get { lock (_gate) { return _snapshot; } } }
    public event Action? Changed;
    public event Action<PluginItemsFileChangedEvent>? ItemsFileUpdated;

    public PluginService(
        IPluginProcessLauncher launcher,
        INodeRuntimeProbe nodeProbe,
        string? pluginsDirectory = null,
        IPluginCatalog? catalog = null,
        string? dataDirectory = null,
        string? stateFilePath = null,
        TimeSpan[]? restartBackoff = null,
        IPluginToolChecker? toolChecker = null,
        TimeSpan? badgePollInterval = null,
        IPluginDiscoverRunner? discoverRunner = null,
        string? devPluginsDirectory = null)
    {
        _discoverRunner = discoverRunner ?? new NodePluginDiscoverRunner();
        _toolChecker = toolChecker ?? new PluginToolChecker();
        _backoff = restartBackoff is { Length: > 0 } ? restartBackoff : DefaultBackoff;
        _launcher = launcher;
        _nodeProbe = nodeProbe;
        PluginsDirectory = pluginsDirectory ?? Path.Combine(PylonPaths.UserRootDirectory, "plugins");
        _devPluginsDirectory = string.IsNullOrWhiteSpace(devPluginsDirectory) ? null : devPluginsDirectory;
        _catalog = catalog;
        if (_catalog is not null)
        {
            _catalog.Changed += OnCatalogChanged;
        }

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
        SyncNewerDevPlugins();
        List<Slot> removed = [];
        List<(string Name, string? Host)> needed;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Node = node;

            var found = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(PluginsDirectory))
            {
                foreach (var dir in Directory.GetDirectories(PluginsDirectory))
                {
                    var id = Path.GetFileName(dir);
                    if (id.StartsWith('.'))
                    {
                        continue;
                    }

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
                    slot.Marker = PluginInstallMarker.Read(dir);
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
            _available = ScanAvailable();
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

    public bool IsEnabled(string id)
    {
        lock (_gate)
        {
            return _enabled.Contains(id);
        }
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

    private void OnCatalogChanged()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _available = ScanAvailable();
        }

        PublishSnapshot();
    }

    public IReadOnlyList<PluginSourceInfo> Sources => _catalog?.Sources ?? [];
    public DateTimeOffset? CatalogRefreshed => _catalog?.LastRefreshed;

    public void RefreshCatalog() => _catalog?.Refresh();

    public CatalogOperationResult AddSource(string url)
        => _catalog?.AddSource(url) ?? new CatalogOperationResult(false, "플러그인 소스를 사용할 수 없습니다.");

    public bool RemoveSource(string sourceId) => _catalog?.RemoveSource(sourceId) ?? false;

    public CatalogOperationResult Install(string id) => InstallCore(id, isUpdate: false);

    public CatalogOperationResult Update(string id) => InstallCore(id, isUpdate: true);

    private string StagingRoot
        => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(PluginsDirectory))) ?? PluginsDirectory, "plugin-staging");

    private CatalogOperationResult InstallCore(string id, bool isUpdate)
    {
        var failed = (string message) => new CatalogOperationResult(false, message);
        CatalogPlugin? entry;
        lock (_gate)
        {
            if (_disposed || _catalog is null)
            {
                return failed("플러그인 소스를 사용할 수 없습니다.");
            }

            entry = _catalog.Plugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        }

        if (entry is null)
        {
            return failed("카탈로그에서 찾을 수 없는 플러그인입니다. 새로고침 후 다시 시도해 주세요.");
        }

        // Download first, into a staging folder: nothing of the running plugin changes until the files are complete.
        var staging = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(staging, id);
        try
        {
            var download = _catalog!.Download(entry, staged);
            if (!download.Succeeded)
            {
                return download;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return failed("종료 중입니다.");
                }

                if (_slots.TryGetValue(id, out var slot))
                {
                    StopLocked(slot); // files are about to change; it restarts below if enabled
                }
            }

            DrainGraveyard();
            var target = Path.Combine(PluginsDirectory, id);
            try
            {
                if (Directory.Exists(target))
                {
                    Directory.Delete(target, recursive: true);
                }

                Directory.CreateDirectory(PluginsDirectory);
                Directory.Move(staged, target);
            }
            catch (Exception ex)
            {
                return failed($"설치 폴더를 바꾸지 못했습니다: {ex.Message}");
            }

            lock (_gate)
            {
                if (!isUpdate)
                {
                    _enabled.Add(id);
                    SaveEnabledState();
                }

                if (_slots.TryGetValue(id, out var existing))
                {
                    existing.Failures = 0;
                    existing.Failed = false;
                }
            }
        }
        finally
        {
            TryDeleteDirectory(staging);
        }

        Refresh();
        return new CatalogOperationResult(true, string.Empty);
    }

    public CatalogOperationResult Uninstall(string id)
    {
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var slot))
            {
                return new CatalogOperationResult(false, "설치된 플러그인이 아닙니다.");
            }

            if (!CanUninstallLocked(slot))
            {
                // A folder the user made themselves is never deleted from here.
                return new CatalogOperationResult(false, "카탈로그에서 설치한 플러그인만 제거할 수 있습니다.");
            }

            StopLocked(slot);
            _enabled.Remove(id);
            SaveEnabledState();
        }

        DrainGraveyard();
        try
        {
            var target = Path.Combine(PluginsDirectory, id);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
        catch (Exception ex)
        {
            return new CatalogOperationResult(false, $"파일을 지우지 못했습니다: {ex.Message}");
        }

        Refresh();
        return new CatalogOperationResult(true, string.Empty);
    }

    /// <summary>Installed from a catalog (marker), or an older copy of a plugin the catalog still offers (requires _gate).</summary>
    private bool CanUninstallLocked(Slot slot)
        => slot.Marker is not null || (_catalog?.Plugins.Any(p => string.Equals(p.Id, slot.Id, StringComparison.Ordinal)) ?? false);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Leftover staging files are harmless; the next install uses a new folder.
        }
    }

    private static string? ResolveImage(string directory, PluginManifest manifest)
    {
        if (manifest.Image is null)
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(directory, manifest.Image));
        return File.Exists(full) ? full : null;
    }

    /// <summary>Catalog plugins that are not installed yet; the first source that offers an id wins (requires _gate).</summary>
    private List<PluginInfo> ScanAvailable()
    {
        var list = new List<PluginInfo>();
        foreach (var plugin in (_catalog?.Plugins ?? []).GroupBy(p => p.Id, StringComparer.Ordinal).Select(g => g.First()))
        {
            if (_slots.ContainsKey(plugin.Id))
            {
                continue;
            }

            var tools = plugin.Tools.Select(n => $"필요 도구: {n}").ToList();
            list.Add(new PluginInfo(plugin.Id, plugin.Name, plugin.Version, plugin.Description, false, PluginStatus.Disabled,
                "설치 안 됨", plugin.HasCard, string.Empty, tools, 0, IsInstalled: false,
                ImagePath: plugin.ImagePath, SourceName: plugin.SourceName));
        }

        return list;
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

    public IReadOnlyDictionary<string, string>? GetManagedConfig(string id)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(id, out var slot) || slot.Manifest is null)
            {
                return null;
            }

            return slot.Manifest.ConfigFields.Where(f => f.Hidden)
                .ToDictionary(f => f.Key, f => slot.Config.TryGetValue(f.Key, out var v) ? v : string.Empty, StringComparer.Ordinal);
        }
    }

    public PluginConfigSaveResult SaveManagedConfig(string id, string key, string json)
    {
        Dictionary<string, string> values;
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var slot) || slot.Manifest is null)
            {
                return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = "플러그인을 찾을 수 없습니다." });
            }

            var field = slot.Manifest.ConfigFields.FirstOrDefault(f => f.Hidden && string.Equals(f.Key, key, StringComparison.Ordinal));
            if (field is null)
            {
                return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = "카드에서 바꿀 수 없는 설정입니다." });
            }

            values = new Dictionary<string, string>(slot.Config, StringComparer.Ordinal)
            {
                [key] = field.Type == PluginConfigFieldType.List ? PluginConfig.FormatItems(field, PluginConfig.ParseItems(json)) : json,
            };
        }

        return SaveConfig(id, values);
    }

    public PluginConfigSaveResult SaveConfig(string id, IReadOnlyDictionary<string, string> submitted)
    {
        PluginManifest manifest;
        IReadOnlyDictionary<string, string> values;
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var existing) || existing.Manifest is null)
            {
                return new PluginConfigSaveResult(false, new Dictionary<string, string> { [""] = "플러그인을 찾을 수 없습니다." });
            }

            manifest = existing.Manifest;
            // Fields the form does not show (managed by the plugin's card) keep their stored value.
            var merged = new Dictionary<string, string>(existing.Config, StringComparer.Ordinal);
            foreach (var (k, v) in submitted)
            {
                merged[k] = v;
            }

            values = merged;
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

    public PluginDiscoverResult Discover(string id, IReadOnlyDictionary<string, string> values)
    {
        string scriptPath, directory, nodePath;
        lock (_gate)
        {
            if (_disposed || !_slots.TryGetValue(id, out var slot) || slot.Manifest?.Discover is not { } entry)
            {
                return PluginDiscoverResult.Fail("이 플러그인은 목록 가져오기를 지원하지 않습니다.");
            }

            if (!Node.IsAvailable || Node.Path is null)
            {
                return PluginDiscoverResult.Fail("Node.js가 설치되어 있지 않습니다.");
            }

            directory = slot.Directory;
            scriptPath = Path.GetFullPath(Path.Combine(slot.Directory, entry));
            nodePath = Node.Path;
        }

        var env = PluginProcessEnvironment.Create(new Dictionary<string, string>
        {
            ["PYLON_PLUGIN_ID"] = id,
            ["PYLON_PLUGIN_DIR"] = directory,
            ["PYLON_PLUGIN_DATA_DIR"] = Path.Combine(_dataDirectory, id),
            ["PYLON_PLUGIN_CONFIG"] = JsonSerializer.Serialize(values),
        }, nodePath);
        return _discoverRunner.Run(nodePath, scriptPath, directory, env, TimeSpan.FromSeconds(60));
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
            if (_catalog is not null)
            {
                _catalog.Changed -= OnCatalogChanged;
            }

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
            if (req.EachIn is not null)
            {
                // One requirement per item of a list field whose [when] matches; the host comes from that item.
                if (slot.Config.TryGetValue(req.EachIn, out var listJson))
                {
                    foreach (var item in PluginConfig.ParseItems(listJson))
                    {
                        if (req.WhenKey is not null
                            && !(item.TryGetValue(req.WhenKey, out var itemValue) && string.Equals(itemValue, req.WhenValue, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        string? itemHost = null;
                        if (req.HostConfigKey is not null && item.TryGetValue(req.HostConfigKey, out var ih) && !string.IsNullOrWhiteSpace(ih))
                        {
                            itemHost = ih.Trim();
                        }

                        yield return (req.Name, itemHost);
                    }
                }

                continue;
            }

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
            PluginProcessEnvironment.Create(new Dictionary<string, string>
            {
                ["PYLON_PLUGIN_ID"] = slot.Id,
                ["PYLON_PLUGIN_DIR"] = slot.Directory,
                ["PYLON_PLUGIN_DATA_DIR"] = dataDir
            }, Node.Path));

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
                .Select(BuildInfo)
                .Concat(_available)
                .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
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

        var toolLines = ActiveTools(slot).Distinct()
            .Select(t => _toolStatus.TryGetValue(ToolKey(t.Name, t.Host), out var st) ? st.Detail : $"{t.Name} 확인 중…")
            .ToList();

        var badgeCount = status == PluginStatus.Running ? slot.BadgeCount : 0;
        var offered = _catalog?.Plugins.FirstOrDefault(p => string.Equals(p.Id, slot.Id, StringComparison.Ordinal));
        // Installed from a catalog: newer when its files changed there. An older copy without a marker: newer when the version is higher.
        var hasUpdate = offered is not null
            && (slot.Marker is null ? IsNewer(offered.Version, version) : slot.Marker.SourceId == offered.SourceId && slot.Marker.Stamp != offered.Stamp);
        return new PluginInfo(slot.Id, name, version, description, enabled, status, detail, hasCard, slot.Directory, toolLines, badgeCount, true,
            CanUninstallLocked(slot),
            slot.Manifest is null ? null : ResolveImage(slot.Directory, slot.Manifest),
            hasUpdate,
            slot.Marker is not null ? offered?.SourceName ?? slot.Marker.Url : offered?.SourceName);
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

                var count = PluginItemsFile.TryReadBadgeCount(info);
                if (count is null)
                {
                    // Unreadable, or larger than the lookup ceiling. Keep the badge the sidebar already shows.
                    continue;
                }

                updates.Add((id, count.Value, info.LastWriteTimeUtc, info.Length));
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
        var fileEvents = new List<PluginItemsFileChangedEvent>();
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

                    if (length > 0 && ItemsFileUpdated is not null)
                    {
                        var path = Path.Combine(_dataDirectory, slot.Id, PluginCardInfo.ItemsFileName);
                        var name = slot.Manifest?.Name ?? slot.Id;
                        var configCopy = new Dictionary<string, string>(slot.Config, StringComparer.Ordinal);
                        fileEvents.Add(new PluginItemsFileChangedEvent(slot.Id, name, path, configCopy));
                    }
                }
            }
        }

        foreach (var ev in fileEvents)
        {
            try
            {
                ItemsFileUpdated?.Invoke(ev);
            }
            catch
            {
                // Never let a notification listener break badge polling.
            }
        }

        return changed;
    }

    private static bool IsNewer(string candidate, string current)
        => Version.TryParse(candidate, out var a) && Version.TryParse(current, out var b)
            ? a > b
            : !string.Equals(candidate, current, StringComparison.Ordinal);

    /// <summary>
    /// In Debug builds, when a plugin that is already installed in <see cref="PluginsDirectory"/> also exists
    /// in the workspace's <c>plugins/</c> folder and the workspace copy has a newer file modification timestamp
    /// (regardless of version), copies the workspace files into the installed folder while preserving the
    /// catalog install marker (<c>.pylon-source.json</c>).
    /// </summary>
    private void SyncNewerDevPlugins()
    {
        if (_devPluginsDirectory is null
            || !Directory.Exists(_devPluginsDirectory)
            || !Directory.Exists(PluginsDirectory)
            || string.Equals(Path.GetFullPath(_devPluginsDirectory), Path.GetFullPath(PluginsDirectory), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var devDir in Directory.GetDirectories(_devPluginsDirectory))
        {
            var id = Path.GetFileName(devDir);
            if (id.StartsWith('.'))
            {
                continue;
            }

            var installedDir = Path.Combine(PluginsDirectory, id);
            if (!Directory.Exists(installedDir))
            {
                continue;
            }

            var devParsed = PluginManifestParser.ParseFile(devDir);
            var installedParsed = PluginManifestParser.ParseFile(installedDir);
            if (!IsDevNewer(devDir, devParsed, installedDir, installedParsed))
            {
                continue;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (_slots.TryGetValue(id, out var running) && running.Process is not null)
                {
                    StopLocked(running);
                }
            }

            DrainGraveyard();
            TryMirrorDevPlugin(devDir, installedDir);
        }
    }

    private static bool IsDevNewer(string devDir, PluginManifestParseResult devParsed, string installedDir, PluginManifestParseResult installedParsed)
    {
        if (devParsed.Manifest is null)
        {
            return false;
        }

        if (installedParsed.Manifest is null)
        {
            return true;
        }

        return LatestWriteTimeUtc(devDir) > LatestWriteTimeUtc(installedDir);
    }

    private static void TryMirrorDevPlugin(string sourceDir, string targetDir)
    {
        try
        {
            // Remove existing non-hidden files/subfolders in targetDir so deleted dev files don't linger,
            // while preserving .pylon-source.json and other dot-prefixed metadata.
            foreach (var file in Directory.GetFiles(targetDir))
            {
                if (!Path.GetFileName(file).StartsWith('.'))
                {
                    File.Delete(file);
                }
            }

            foreach (var sub in Directory.GetDirectories(targetDir))
            {
                if (!Path.GetFileName(sub).StartsWith('.'))
                {
                    Directory.Delete(sub, recursive: true);
                }
            }

            CopyDirectoryContents(sourceDir, targetDir);
        }
        catch
        {
            // Best-effort dev sync: ignore transient file locks.
        }
    }

    private static void CopyDirectoryContents(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith('.'))
            {
                continue;
            }

            var dest = Path.Combine(targetDir, name);
            File.Copy(file, dest, overwrite: true);
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
        }

        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.'))
            {
                continue;
            }

            CopyDirectoryContents(sub, Path.Combine(targetDir, name));
        }
    }

    private static DateTime LatestWriteTimeUtc(string directory)
    {
        var latest = DateTime.MinValue;
        try
        {
            var stack = new Stack<string>();
            stack.Push(directory);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    if (Path.GetFileName(file).StartsWith('.'))
                    {
                        continue;
                    }

                    var t = File.GetLastWriteTimeUtc(file);
                    if (t > latest)
                    {
                        latest = t;
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (Path.GetFileName(sub).StartsWith('.'))
                    {
                        continue;
                    }

                    stack.Push(sub);
                }
            }
        }
        catch
        {
            // Ignore transient I/O errors; fall back to whatever timestamp was seen.
        }

        return latest;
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
