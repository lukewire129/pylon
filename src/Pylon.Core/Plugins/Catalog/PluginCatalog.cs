using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pylon.Core.Services;

namespace Pylon.Core.Plugins.Catalog;

/// <summary>A plugin offered by a source (its plugin.json was read; its files are downloaded only when installed).</summary>
public sealed record CatalogPlugin(
    string SourceId,
    string SourceName,
    string Ref,
    string Id,
    string Name,
    string Version,
    string Description,
    bool HasCard,
    IReadOnlyList<string> Tools,
    string? ImagePath,
    string Stamp,
    IReadOnlyList<RemoteFile> Files);

public sealed record PluginSourceInfo(string Id, string Url, string Display, bool IsBuiltin, string Error, int PluginCount);

public sealed record CatalogOperationResult(bool Succeeded, string Message);

/// <summary>Where a plugin was installed from; written next to its files so updates and removal know the origin.</summary>
public sealed record PluginInstallMarker(string SourceId, string Url, string Ref, string Stamp, string Version, DateTimeOffset InstalledAt)
{
    public const string FileName = ".pylon-source.json";

    public static PluginInstallMarker? Read(string pluginDirectory)
    {
        try
        {
            var path = Path.Combine(pluginDirectory, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<PluginInstallMarker>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    public void Write(string pluginDirectory)
        => File.WriteAllText(Path.Combine(pluginDirectory, FileName), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

public interface IPluginCatalog
{
    IReadOnlyList<PluginSourceInfo> Sources { get; }
    IReadOnlyList<CatalogPlugin> Plugins { get; }
    DateTimeOffset? LastRefreshed { get; }
    event Action? Changed;

    /// <summary>Reads every source through gh / glab. Blocks (network, processes): call off the UI thread.</summary>
    void Refresh();

    CatalogOperationResult AddSource(string url);
    bool RemoveSource(string sourceId);

    /// <summary>Downloads the plugin's files into <paramref name="destinationDirectory"/> (which must not exist) and writes the install marker.</summary>
    CatalogOperationResult Download(CatalogPlugin plugin, string destinationDirectory);
}

/// <summary>
/// The plugin catalog: the built-in source (this app's own repository) plus the repositories the user added.
/// The list is cached on disk so it shows offline; plugin files are downloaded only on install / update.
/// </summary>
public sealed class PluginCatalog : IPluginCatalog
{
    public const string DefaultSourceUrl = "https://github.com/lukewire129/pylon";
    public const string RemoteDirectory = "plugins";

    private const int MaxPluginsPerSource = 100;
    private const int MaxFilesPerPlugin = 200;
    private const long MaxFileBytes = 6L * 1024 * 1024;
    private const long MaxPluginBytes = 24L * 1024 * 1024;
    private const long MaxImageBytes = 2L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly ICliRunner _runner;
    private readonly Func<ICliRunner, RepoLocation, IRemoteRepo> _repoFactory;
    private readonly string _root;
    private readonly RepoLocation _builtin;
    private readonly List<RepoLocation> _extra = [];
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private List<CatalogPlugin> _plugins = [];
    private DateTimeOffset? _lastRefreshed;

    public event Action? Changed;

    public PluginCatalog(string? rootDirectory = null, ICliRunner? runner = null, Func<ICliRunner, RepoLocation, IRemoteRepo>? repoFactory = null, string? defaultSourceUrl = null)
    {
        _root = rootDirectory ?? Path.Combine(PylonPaths.UserRootDirectory, "plugin-catalog");
        _runner = runner ?? new ProcessCliRunner();
        _repoFactory = repoFactory ?? RemoteRepoFactory.Create;
        RepoLocation.TryParse(defaultSourceUrl ?? DefaultSourceUrl, out var builtin, out _);
        _builtin = builtin ?? new RepoLocation(RepoHostKind.GitHub, "github.com", "lukewire129/pylon", null);
        LoadSources();
        LoadCache();
    }

    public IReadOnlyList<PluginSourceInfo> Sources
    {
        get
        {
            lock (_gate)
            {
                return AllLocations().Select(l => new PluginSourceInfo(
                    l.Id,
                    l.Url,
                    l.Display,
                    l == _builtin,
                    _errors.TryGetValue(l.Id, out var e) ? e : string.Empty,
                    _plugins.Count(p => p.SourceId == l.Id))).ToList();
            }
        }
    }

    public IReadOnlyList<CatalogPlugin> Plugins { get { lock (_gate) { return _plugins; } } }
    public DateTimeOffset? LastRefreshed { get { lock (_gate) { return _lastRefreshed; } } }

    private IEnumerable<RepoLocation> AllLocations() => new[] { _builtin }.Concat(_extra);

    // ---- sources ----

    public CatalogOperationResult AddSource(string url)
    {
        if (!RepoLocation.TryParse(url, out var location, out var error) || location is null)
        {
            return new CatalogOperationResult(false, error);
        }

        lock (_gate)
        {
            if (AllLocations().Any(l => l.Id == location.Id))
            {
                return new CatalogOperationResult(false, "이미 등록된 저장소입니다.");
            }

            _extra.Add(location);
            SaveSources();
        }

        Changed?.Invoke();
        return new CatalogOperationResult(true, location.Display);
    }

    public bool RemoveSource(string sourceId)
    {
        lock (_gate)
        {
            var removed = _extra.RemoveAll(l => l.Id == sourceId) > 0;
            if (!removed)
            {
                return false; // the built-in source cannot be removed
            }

            _plugins = _plugins.Where(p => p.SourceId != sourceId).ToList();
            _errors.Remove(sourceId);
            SaveSources();
            SaveCache();
        }

        Changed?.Invoke();
        return true;
    }

    private string SourcesFile => Path.Combine(_root, "sources.json");
    private string CacheFile => Path.Combine(_root, "catalog.json");

    private void LoadSources()
    {
        try
        {
            if (!File.Exists(SourcesFile))
            {
                return;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(SourcesFile));
            if (doc.RootElement.TryGetProperty("sources", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String))
                {
                    if (RepoLocation.TryParse(el.GetString(), out var l, out _) && l is not null && AllLocations().All(x => x.Id != l.Id))
                    {
                        _extra.Add(l);
                    }
                }
            }
        }
        catch
        {
            // Unreadable list: only the built-in source remains.
        }
    }

    private void SaveSources()
    {
        try
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(SourcesFile, JsonSerializer.Serialize(new { sources = _extra.Select(l => l.Url).ToArray() }, Json));
        }
        catch
        {
            // Best effort: the sources still apply for this session.
        }
    }

    private sealed record CacheDoc(DateTimeOffset FetchedAt, List<CatalogPlugin> Plugins);

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile))
            {
                return;
            }

            var cache = JsonSerializer.Deserialize<CacheDoc>(File.ReadAllText(CacheFile));
            if (cache is not null)
            {
                _plugins = cache.Plugins.Where(p => AllLocations().Any(l => l.Id == p.SourceId)).ToList();
                _lastRefreshed = cache.FetchedAt;
            }
        }
        catch
        {
            // Corrupt cache: the next refresh rebuilds it.
        }
    }

    private void SaveCache()
    {
        try
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(new CacheDoc(_lastRefreshed ?? DateTimeOffset.UtcNow, _plugins), Json));
        }
        catch
        {
            // Best effort.
        }
    }

    // ---- refresh ----

    public void Refresh()
    {
        List<RepoLocation> locations;
        List<CatalogPlugin> previous;
        lock (_gate)
        {
            locations = AllLocations().ToList();
            previous = _plugins;
        }

        var result = new List<CatalogPlugin>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var location in locations)
        {
            try
            {
                result.AddRange(ReadSource(location, previous.Where(p => p.SourceId == location.Id).ToList()));
            }
            catch (Exception ex)
            {
                // Keep what we showed last time so an offline start or a logged-out CLI does not empty the catalog.
                errors[location.Id] = ex.Message;
                result.AddRange(previous.Where(p => p.SourceId == location.Id));
            }
        }

        lock (_gate)
        {
            _plugins = result; // source order: the built-in source first, so it wins a duplicated id
            _errors.Clear();
            foreach (var (key, value) in errors)
            {
                _errors[key] = value;
            }

            if (errors.Count < locations.Count)
            {
                _lastRefreshed = DateTimeOffset.UtcNow;
            }

            SaveCache();
        }

        Changed?.Invoke();
    }

    private List<CatalogPlugin> ReadSource(RepoLocation location, List<CatalogPlugin> previous)
    {
        var repo = _repoFactory(_runner, location);
        var gitRef = repo.ResolveRef();
        var files = repo.ListFiles(location.PluginsDirectory, gitRef);
        var prefix = location.PluginsDirectory + "/";
        var plugins = new List<CatalogPlugin>();

        foreach (var group in files.GroupBy(f => f.Path[prefix.Length..].Split('/')[0], StringComparer.Ordinal).Take(MaxPluginsPerSource))
        {
            var id = group.Key;
            var manifestFile = group.FirstOrDefault(f => f.Path == $"{prefix}{id}/{PluginManifestParser.FileName}");
            if (manifestFile is null)
            {
                continue; // a folder without plugin.json is not a plugin
            }

            try
            {
                var json = Encoding.UTF8.GetString(repo.ReadFile(manifestFile.Path, gitRef));
                // Only the manifest is checked here; the folder is virtual, nothing is written.
                var parsed = PluginManifestParser.Parse(json, Path.Combine(_root, "validate", id));
                if (parsed.Manifest is not { } manifest)
                {
                    continue;
                }

                if (manifest.Signature == 0)
                {
                    continue; // no "pylon" key: a plugin.json of some other tool, not ours to offer
                }

                var stamp = Stamp(group);
                var old = previous.FirstOrDefault(p => p.Id == id);
                plugins.Add(new CatalogPlugin(
                    location.Id,
                    location.Display,
                    gitRef,
                    id,
                    manifest.Name,
                    manifest.Version,
                    manifest.Description,
                    manifest.Card is not null,
                    manifest.ToolRequirements.Select(t => t.Name).Distinct().ToList(),
                    FetchImage(repo, location, gitRef, manifest, group.ToList(), stamp, old),
                    stamp,
                    group.Select(f => f with { Path = f.Path }).ToList()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One broken plugin must not hide the others; a source-wide failure surfaces from the listing above.
                if (previous.FirstOrDefault(p => p.Id == id) is { } old)
                {
                    plugins.Add(old);
                }
            }
        }

        return plugins;
    }

    private static string Stamp(IEnumerable<RemoteFile> files)
    {
        var text = string.Join('\n', files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => $"{f.Path}:{f.Sha}"));
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private string? FetchImage(IRemoteRepo repo, RepoLocation location, string gitRef, PluginManifest manifest, List<RemoteFile> files, string stamp, CatalogPlugin? old)
    {
        if (manifest.Image is null)
        {
            return null;
        }

        var remote = files.FirstOrDefault(f => string.Equals(f.Path, $"{location.PluginsDirectory}/{manifest.Id}/{manifest.Image.Replace('\\', '/')}", StringComparison.Ordinal));
        if (remote is null || (remote.Size > MaxImageBytes && remote.Size != 0))
        {
            return null;
        }

        if (old is not null && old.Stamp == stamp && old.ImagePath is not null && File.Exists(old.ImagePath))
        {
            return old.ImagePath;
        }

        try
        {
            var bytes = repo.ReadFile(remote.Path, gitRef);
            if (bytes.Length > MaxImageBytes)
            {
                return null;
            }

            var dir = Path.Combine(_root, "images", Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(location.Id)))[..12], manifest.Id);
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, $"{stamp[..10]}{Path.GetExtension(remote.Path).ToLowerInvariant()}");
            File.WriteAllBytes(target, bytes);
            return target;
        }
        catch
        {
            return null; // the card falls back to the letter tile
        }
    }

    // ---- download ----

    public CatalogOperationResult Download(CatalogPlugin plugin, string destinationDirectory)
    {
        RepoLocation? location;
        lock (_gate)
        {
            location = AllLocations().FirstOrDefault(l => l.Id == plugin.SourceId);
        }

        if (location is null)
        {
            return new CatalogOperationResult(false, "등록되지 않은 소스입니다.");
        }

        var prefix = $"{location.PluginsDirectory}/{plugin.Id}/";
        var files = plugin.Files.Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (files.Count == 0 || files.Count > MaxFilesPerPlugin)
        {
            return new CatalogOperationResult(false, files.Count == 0 ? "내려받을 파일이 없습니다." : $"파일이 너무 많습니다. (최대 {MaxFilesPerPlugin}개)");
        }

        try
        {
            var repo = _repoFactory(_runner, location);
            Directory.CreateDirectory(destinationDirectory);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory)) + Path.DirectorySeparatorChar;
            long total = 0;
            foreach (var file in files)
            {
                var relative = file.Path[prefix.Length..];
                var segments = relative.Split('/');
                if (relative.Length == 0 || relative.Contains('\\') || relative.Contains(':')
                    || segments.Any(s => s is "" or "." or ".." || s.Contains(':'))
                    || string.Equals(segments[^1], PluginInstallMarker.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // unsafe or reserved name: never written
                }

                var target = Path.GetFullPath(Path.Combine(destinationDirectory, relative));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var bytes = repo.ReadFile(file.Path, plugin.Ref);
                total += bytes.Length;
                if (bytes.Length > MaxFileBytes || total > MaxPluginBytes)
                {
                    return new CatalogOperationResult(false, "플러그인이 너무 큽니다.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
            }

            // What was downloaded must still be the plugin the catalog promised.
            var parsed = PluginManifestParser.ParseFile(destinationDirectory);
            if (parsed.Manifest is null || !string.Equals(parsed.Manifest.Id, plugin.Id, StringComparison.Ordinal))
            {
                return new CatalogOperationResult(false, parsed.Error ?? "내려받은 플러그인의 plugin.json이 올바르지 않습니다.");
            }

            new PluginInstallMarker(plugin.SourceId, location.Url, plugin.Ref, plugin.Stamp, parsed.Manifest.Version, DateTimeOffset.UtcNow).Write(destinationDirectory);
            return new CatalogOperationResult(true, string.Empty);
        }
        catch (Exception ex)
        {
            return new CatalogOperationResult(false, $"내려받지 못했습니다: {ex.Message}");
        }
    }
}
