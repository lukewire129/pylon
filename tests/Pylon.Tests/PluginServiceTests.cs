using System.Diagnostics;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.Catalog;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Plugins;

namespace Pylon.Tests;

public sealed class PluginServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-plugin-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    private string PluginsDir => Path.Combine(_root, "plugins");

    private string WritePlugin(string id, string? json = null, string? dir = null)
    {
        var folder = Path.Combine(dir ?? PluginsDir, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "plugin.json"),
            json ?? $$"""{ "pylon": 1, "id": "{{id}}", "name": "Plugin {{id}}", "version": "1.0.0", "run": { "command": "node", "args": ["main.js"] } }""");
        File.WriteAllText(Path.Combine(folder, "main.js"), "// plugin");
        return folder;
    }

    private PluginService CreateService(FakeLauncher launcher, NodeRuntimeInfo? node = null, IPluginCatalog? catalog = null, IPluginToolChecker? tools = null)
        => new(
            launcher,
            new FakeNodeProbe(node ?? Node(22)),
            PluginsDir,
            catalog,
            Path.Combine(_root, "data"),
            Path.Combine(_root, "plugins.json"),
            restartBackoff: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)],
            toolChecker: tools ?? new FakeToolChecker(),
            badgePollInterval: Timeout.InfiniteTimeSpan);

    private static NodeRuntimeInfo Node(int major) => new(true, @"C:\node\node.exe", new Version(major, 0, 0), $"Node.js {major}");

    // ---- manifest ----

    [Fact]
    public void Manifest_Valid_ParsesDefaults()
    {
        var dir = WritePlugin("hello");
        var result = PluginManifestParser.ParseFile(dir);

        Assert.True(result.IsValid, result.Error);
        Assert.Equal("hello", result.Manifest!.Id);
        Assert.Equal(PluginManifestParser.DefaultMinNodeMajor, result.Manifest.MinNodeMajor);
        Assert.Null(result.Manifest.Card);
    }

    [Theory]
    [InlineData("""{ "id": "Bad Id", "run": { "command": "node", "args": ["main.js"] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "python", "args": ["main.py"] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["../evil.js"] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["C:\\evil.js"] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["--eval", "x"] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node" } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "card": { "entry": "../x.html" } }""")]
    [InlineData("not json")]
    public void Manifest_Invalid_IsRejected(string json)
    {
        var dir = WritePlugin("hello", json);
        Assert.False(PluginManifestParser.ParseFile(dir).IsValid);
    }

    [Fact]
    public void Manifest_FolderNameMustMatchId()
    {
        var dir = WritePlugin("hello", """{ "id": "other", "run": { "command": "node", "args": ["main.js"] } }""");
        var result = PluginManifestParser.ParseFile(dir);
        Assert.False(result.IsValid);
        Assert.Contains("같아야", result.Error);
    }

    [Fact]
    public void Manifest_ReadsRequiredNodeMajor()
    {
        var dir = WritePlugin("hello", """{ "id": "hello", "requires": { "node": ">=24" }, "run": { "command": "node", "args": ["main.js"] } }""");
        Assert.Equal(24, PluginManifestParser.ParseFile(dir).Manifest!.MinNodeMajor);
    }

    // ---- service ----

    [Fact]
    public void Refresh_ListsPlugins_DisabledByDefault_AndBrokenOnesAreUnavailable()
    {
        WritePlugin("good");
        WritePlugin("broken", "{ nope");
        using var service = CreateService(new FakeLauncher());

        service.Refresh();

        var good = service.Plugins.Single(p => p.Id == "good");
        Assert.Equal(PluginStatus.Disabled, good.Status);
        Assert.False(good.IsEnabled);
        Assert.Equal(PluginStatus.Unavailable, service.Plugins.Single(p => p.Id == "broken").Status);
    }

    [Fact]
    public void SetEnabled_StartsProcess_WithPluginEnvironment_AndStopsOnDisable()
    {
        WritePlugin("good");
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();

        Assert.True(service.SetEnabled("good", true));

        var started = Assert.Single(launcher.Started);
        Assert.Equal(@"C:\node\node.exe", started.Spec.FileName);
        Assert.Equal("main.js", started.Spec.Args[0]);
        Assert.Equal("good", started.Spec.Environment["PYLON_PLUGIN_ID"]);
        Assert.StartsWith(@"C:\node", started.Spec.Environment["PATH"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PluginStatus.Running, service.Plugins.Single().Status);

        Assert.True(service.SetEnabled("good", false));
        Assert.True(started.Killed);
        Assert.Equal(PluginStatus.Disabled, service.Plugins.Single().Status);
    }

    [Fact]
    public void PluginProcessEnvironment_DoesNotInheritUnrelatedParentVariables()
    {
        const string secret = "PYLON_TEST_UNRELATED_SECRET";
        Environment.SetEnvironmentVariable(secret, "should-not-leak");
        try
        {
            WritePlugin("good");
            var launcher = new FakeLauncher();
            using var service = CreateService(launcher);
            service.Refresh();
            Assert.True(service.SetEnabled("good", true));

            var started = Assert.Single(launcher.Started);
            Assert.Equal("good", started.Spec.Environment["PYLON_PLUGIN_ID"]);
            Assert.True(started.Spec.Environment.ContainsKey("PATH"));
            Assert.False(started.Spec.Environment.ContainsKey(secret));

            var created = PluginProcessEnvironment.Create(new Dictionary<string, string> { ["PYLON_PLUGIN_ID"] = "good" });
            Assert.False(created.ContainsKey(secret));

            var startInfo = new ProcessStartInfo();
            startInfo.Environment[secret] = "should-not-leak";
            PluginProcessEnvironment.Apply(startInfo, created);
            Assert.False(startInfo.Environment.ContainsKey(secret));
            Assert.Equal("good", startInfo.Environment["PYLON_PLUGIN_ID"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secret, null);
        }
    }

    [Fact]
    public void SetEnabled_IsRefused_WhenNodeMissingOrTooOld()
    {
        WritePlugin("good");
        var launcher = new FakeLauncher();

        using (var missing = CreateService(launcher, NodeRuntimeInfo.Missing))
        {
            missing.Refresh();
            Assert.False(missing.SetEnabled("good", true));
            Assert.Equal(PluginStatus.Unavailable, missing.Plugins.Single().Status);
            Assert.Contains("Node.js", missing.Plugins.Single().Detail);
        }

        using var old = CreateService(launcher, Node(18));
        old.Refresh();
        Assert.False(old.SetEnabled("good", true));
        Assert.Empty(launcher.Started);
    }

    [Fact]
    public void IsEnabled_IsKnownFromTheSavedState_BeforeTheFirstRefresh()
    {
        WritePlugin("good");
        using (var first = CreateService(new FakeLauncher()))
        {
            first.Refresh();
            Assert.False(first.IsEnabled("good"));
            Assert.True(first.SetEnabled("good", true));
            Assert.True(first.IsEnabled("good"));
        }

        // The app asks this at start, before the plugin folder has been scanned.
        using var second = CreateService(new FakeLauncher());
        Assert.True(second.IsEnabled("good"));
        Assert.False(second.IsEnabled("never-installed"));
    }

    [Fact]
    public void EnabledState_Persists_AndStartEnabledRestoresIt()
    {
        WritePlugin("good");
        WritePlugin("other");
        var first = new FakeLauncher();
        using (var service = CreateService(first))
        {
            service.Refresh();
            service.SetEnabled("good", true);
        }

        var second = new FakeLauncher();
        using var restarted = CreateService(second);
        restarted.Refresh();
        restarted.StartEnabled();

        Assert.Equal("good", Assert.Single(second.Started).Spec.Environment["PYLON_PLUGIN_ID"]);
    }

    [Fact]
    public async Task CrashingPlugin_IsRestartedWithBackoff_ThenGivesUp()
    {
        WritePlugin("good");
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();
        service.SetEnabled("good", true);

        // 1 initial start + 3 restarts (short test backoff) -> 4 starts, then Failed.
        for (var expected = 1; expected <= 4; expected++)
        {
            await WaitUntilAsync(() => launcher.Started.Count >= expected, TimeSpan.FromSeconds(3));
            launcher.Started[expected - 1].Crash(1);
        }

        await WaitUntilAsync(() => service.Plugins.Single().Status == PluginStatus.Failed, TimeSpan.FromSeconds(2));
        Assert.Equal(4, launcher.Started.Count);
        Assert.Contains(service.GetLogs("good"), l => l.Contains("재시작을 멈춥니다"));

        // Toggling off and on again retries.
        service.SetEnabled("good", false);
        service.SetEnabled("good", true);
        Assert.Equal(5, launcher.Started.Count);
        Assert.Equal(PluginStatus.Running, service.Plugins.Single().Status);
    }

    [Fact]
    public void StopAll_KillsEveryRunningPlugin()
    {
        WritePlugin("a");
        WritePlugin("b");
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();
        service.SetEnabled("a", true);
        service.SetEnabled("b", true);

        service.StopAll();

        Assert.All(launcher.Started, p => Assert.True(p.Killed));
    }

    [Fact]
    public void Output_IsCollectedIntoLogs()
    {
        WritePlugin("good");
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();
        service.SetEnabled("good", true);

        launcher.Started[0].Emit("hello from plugin");

        Assert.Contains("hello from plugin", service.GetLogs("good"));
    }

    /// <summary>A "remote repository" that is a local folder: plugins live under &lt;root&gt;/plugins/&lt;id&gt;.</summary>
    private sealed class DirectoryRepo(string root) : IRemoteRepo
    {
        public Func<IReadOnlyList<RemoteFile>, IReadOnlyList<RemoteFile>>? Tamper;
        public bool Offline;

        public string ResolveRef() => Offline ? throw new InvalidOperationException("offline") : "main";

        public IReadOnlyList<RemoteFile> ListFiles(string directory, string gitRef)
        {
            if (Offline)
            {
                throw new InvalidOperationException("offline");
            }

            var dir = Path.Combine(root, directory);
            var files = !Directory.Exists(dir)
                ? []
                : Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                    .Select(f => new RemoteFile(
                        Path.GetRelativePath(root, f).Replace('\\', '/'),
                        new FileInfo(f).Length,
                        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(f)))))
                    .ToList<RemoteFile>();
            return Tamper?.Invoke(files) ?? files;
        }

        public byte[] ReadFile(string path, string gitRef)
        {
            var full = Path.Combine(root, path);
            return File.Exists(full) ? File.ReadAllBytes(full) : [];
        }
    }

    private string RemoteRoot => Path.Combine(_root, "remote");

    private PluginCatalog CreateCatalog(DirectoryRepo? repo = null, string? cache = null)
        => new(cache ?? Path.Combine(_root, "catalog"), runner: null,
            repoFactory: (_, _) => repo ?? new DirectoryRepo(RemoteRoot),
            defaultSourceUrl: "https://github.com/test/plugins");

    private void WriteRemotePlugin(string id, string? json = null) => WritePlugin(id, json, Path.Combine(RemoteRoot, "plugins"));

    [Fact]
    public void CatalogPlugins_AreNotInstalledUntilTheUserInstallsThem()
    {
        WriteRemotePlugin("sample");
        var catalog = CreateCatalog();
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();

        var offered = service.Plugins.Single();
        Assert.False(offered.IsInstalled);
        Assert.Equal("github.com/test/plugins", offered.SourceName);
        Assert.False(Directory.Exists(Path.Combine(PluginsDir, "sample")));

        var result = service.Install("sample");
        Assert.True(result.Succeeded, result.Message);
        var installed = service.Plugins.Single();
        Assert.True(installed.IsInstalled);
        Assert.True(installed.IsEnabled);
        Assert.True(File.Exists(Path.Combine(PluginsDir, "sample", "main.js")));
        Assert.NotNull(PluginInstallMarker.Read(Path.Combine(PluginsDir, "sample")));
        Assert.False(installed.HasUpdate);
    }

    [Fact]
    public async Task SidebarViewModel_InstallAndUpdate_AskBeforeChangingFiles()
    {
        WriteRemotePlugin("sample");
        var catalog = CreateCatalog();
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();
        using var vm = new PluginSidebarViewModel(service, new ImmediateUiDispatcher());
        var item = Assert.Single(vm.Catalog);

        PluginInstallPrompt? asked = null;
        vm.ConfirmInstall = prompt =>
        {
            asked = prompt;
            return false;
        };

        await vm.InstallCommand.ExecuteAsync(item);
        Assert.NotNull(asked);
        Assert.Contains("사용자 권한", asked!.Message);
        Assert.Contains("github.com/test/plugins", asked.Message);
        Assert.False(service.Plugins.Single().IsInstalled);

        vm.ConfirmInstall = _ => true;
        await vm.InstallCommand.ExecuteAsync(item);
        Assert.True(service.Plugins.Single().IsInstalled);

        WriteRemotePlugin("sample", """{ "pylon": 1, "id": "sample", "version": "1.1.0", "run": { "command": "node", "args": ["main.js"] } }""");
        catalog.Refresh();
        service.Refresh();
        item = Assert.Single(vm.Catalog);
        Assert.True(item.HasUpdate);

        asked = null;
        vm.ConfirmInstall = prompt =>
        {
            asked = prompt;
            return false;
        };
        await vm.UpdateCommand.ExecuteAsync(item);
        Assert.NotNull(asked);
        Assert.Contains("업데이트", asked!.Title);
        Assert.Equal("1.0.0", service.Plugins.Single().Version);
    }

    [Fact]
    public void UpdateIsOfferedWhenTheCatalogChanges_AndOnlyAppliedOnRequest()
    {
        WriteRemotePlugin("sample");
        var catalog = CreateCatalog();
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();
        service.Install("sample");

        // The user edits the installed copy; a refresh must not touch it.
        var installedScript = Path.Combine(PluginsDir, "sample", "main.js");
        File.WriteAllText(installedScript, "// edited by user");
        catalog.Refresh();
        service.Refresh();
        Assert.Equal("// edited by user", File.ReadAllText(installedScript));
        Assert.False(service.Plugins.Single().HasUpdate);

        // The catalog publishes a new version: flagged, but still not applied.
        WriteRemotePlugin("sample", """{ "pylon": 1, "id": "sample", "version": "1.1.0", "run": { "command": "node", "args": ["main.js"] } }""");
        catalog.Refresh();
        service.Refresh();
        Assert.True(service.Plugins.Single().HasUpdate);
        Assert.Equal("// edited by user", File.ReadAllText(installedScript));

        Assert.True(service.Update("sample").Succeeded);
        Assert.Equal("// plugin", File.ReadAllText(installedScript));
        var after = service.Plugins.Single();
        Assert.Equal("1.1.0", after.Version);
        Assert.False(after.HasUpdate);
        Assert.True(after.IsEnabled); // an update keeps the on/off state
    }

    [Fact]
    public void Download_NeverWritesOutsideThePluginFolder_OrTheInstallMarker()
    {
        WriteRemotePlugin("sample");
        File.WriteAllText(Path.Combine(RemoteRoot, "evil.txt"), "x");
        var repo = new DirectoryRepo(RemoteRoot)
        {
            Tamper = files => [.. files,
                new RemoteFile("plugins/sample/../../evil.txt", 1, "a"),
                new RemoteFile("plugins/sample/sub/../../escape.txt", 1, "b"),
                new RemoteFile("plugins/sample/C:/win.txt", 1, "c"),
                new RemoteFile("plugins/sample/.pylon-source.json", 1, "d")],
        };
        var catalog = CreateCatalog(repo);
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();

        Assert.True(service.Install("sample").Succeeded);
        Assert.False(File.Exists(Path.Combine(PluginsDir, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")) && File.ReadAllText(Path.Combine(_root, "evil.txt")) != "x");
        Assert.False(File.Exists(Path.Combine(PluginsDir, "sample", "escape.txt")));
        // The marker is ours: the "remote" one (a one-byte file) was skipped and ours parses.
        Assert.NotNull(PluginInstallMarker.Read(Path.Combine(PluginsDir, "sample")));
    }

    [Fact]
    public void Catalog_KeepsItsCache_WhenTheSourceCannotBeReached()
    {
        WriteRemotePlugin("sample");
        var cache = Path.Combine(_root, "catalog");
        var online = CreateCatalog(cache: cache);
        online.Refresh();
        Assert.Single(online.Plugins);

        // A new session with no network: the list still shows, and the source reports why.
        var offline = CreateCatalog(new DirectoryRepo(RemoteRoot) { Offline = true }, cache);
        Assert.Single(offline.Plugins);
        offline.Refresh();
        Assert.Single(offline.Plugins);
        Assert.Contains("offline", offline.Sources.Single().Error);
    }

    [Fact]
    public void Sources_CanBeAddedAndRemoved_ButNotTheBuiltInOne()
    {
        var catalog = CreateCatalog();
        Assert.True(catalog.Sources.Single().IsBuiltin);

        Assert.True(catalog.AddSource("https://gitlab.example.com/team/plugins#release").Succeeded);
        Assert.False(catalog.AddSource("https://gitlab.example.com/team/plugins#release").Succeeded);
        Assert.False(catalog.AddSource("http://insecure.example.com/a/b").Succeeded);
        Assert.Equal(2, catalog.Sources.Count);

        // Survives a restart.
        Assert.Equal(2, CreateCatalog().Sources.Count);

        Assert.True(catalog.RemoveSource(catalog.Sources.Last().Id));
        Assert.False(catalog.RemoveSource(catalog.Sources.Single().Id));
        Assert.Single(catalog.Sources);
    }

    [Theory]
    [InlineData("https://github.com/lukewire129/pylon", RepoHostKind.GitHub, "github.com", "lukewire129/pylon", null)]
    [InlineData("https://github.com/lukewire129/pylon.git#dev", RepoHostKind.GitHub, "github.com", "lukewire129/pylon", "dev")]
    [InlineData("lukewire129/pylon", RepoHostKind.GitHub, "github.com", "lukewire129/pylon", null)]
    [InlineData("https://github.com/o/r/tree/main/plugins", RepoHostKind.GitHub, "github.com", "o/r", "main")]
    [InlineData("https://git.example.com/group/sub/proj", RepoHostKind.GitLab, "git.example.com", "group/sub/proj", null)]
    [InlineData("https://gitlab.com/g/p/-/tree/main", RepoHostKind.GitLab, "gitlab.com", "g/p", "main")]
    public void RepoLocation_ParsesGitHubAndGitLabAddresses(string input, RepoHostKind kind, string host, string path, string? gitRef)
    {
        Assert.True(RepoLocation.TryParse(input, out var location, out var error), error);
        Assert.Equal((kind, host, path, gitRef), (location!.Kind, location.Host, location.Path, location.Ref));
        Assert.Equal("", location.Folder);
        Assert.Equal("plugins", location.PluginsDirectory);
    }

    [Theory]
    [InlineData("https://github.com/o/r/tree/dev/tools/pylon", "o/r", "dev", "tools/pylon")]
    [InlineData("https://github.com/o/r/tree/dev/tools/pylon/plugins", "o/r", "dev", "tools/pylon")]
    [InlineData("https://github.com/o/r/tree/dev/tools/pylon#v2", "o/r", "v2", "tools/pylon")]
    [InlineData("o/r/tree/main/sub", "o/r", "main", "sub")]
    [InlineData("https://gitlab.com/g/s/p/-/tree/main/tools/pylon", "g/s/p", "main", "tools/pylon")]
    [InlineData("https://gitlab.com/g/p/-/tree/main/plugins", "g/p", "main", "")]
    [InlineData("https://github.com/o/r?dir=tools/pylon#feature/x", "o/r", "feature/x", "tools/pylon")]
    [InlineData("https://github.com/o/r/blob/main/README.md", "o/r", null, "")]
    public void RepoLocation_ReadsBranchAndFolderFromTreeLinks(string input, string path, string? gitRef, string folder)
    {
        Assert.True(RepoLocation.TryParse(input, out var location, out var error), error);
        Assert.Equal((path, gitRef, folder), (location!.Path, location.Ref, location.Folder));
        Assert.Equal(folder.Length == 0 ? "plugins" : folder + "/plugins", location.PluginsDirectory);

        // sources.json stores Url: it must read back as the same place.
        Assert.True(RepoLocation.TryParse(location.Url, out var again, out error), error);
        Assert.Equal(location, again);
    }

    [Theory]
    [InlineData("o/r/tree/main/../secret")]
    [InlineData("https://github.com/o/r/tree/--evil/sub")]
    [InlineData("https://github.com/o/r?dir=a/../../b")]
    [InlineData("https://github.com/o/r?dir=-x")]
    public void RepoLocation_RejectsUnsafeTreeLinks(string input)
        => Assert.False(RepoLocation.TryParse(input, out _, out _));

    [Fact]
    public void Catalog_ReadsPluginsFromTheFolderOfATreeLink()
    {
        WritePlugin("nested", dir: Path.Combine(RemoteRoot, "tools", "pylon", "plugins"));
        WriteRemotePlugin("rootone");
        var catalog = new PluginCatalog(Path.Combine(_root, "catalog"), runner: null,
            repoFactory: (_, _) => new DirectoryRepo(RemoteRoot),
            defaultSourceUrl: "https://github.com/test/plugins/tree/main/tools/pylon");
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();

        Assert.Equal("nested", service.Plugins.Single().Id);
        Assert.True(service.Install("nested").Succeeded);
        Assert.True(File.Exists(Path.Combine(PluginsDir, "nested", "main.js")));
        Assert.True(File.Exists(Path.Combine(PluginsDir, "nested", "plugin.json")));
    }

    [Fact]
    public void Catalog_OffersOnlyManifestsWithThePylonSignature()
    {
        WriteRemotePlugin("ours");
        WriteRemotePlugin("other-tool", """{ "id": "other-tool", "version": "1.0.0", "run": { "command": "node", "args": ["main.js"] } }""");
        var catalog = CreateCatalog();
        catalog.Refresh();

        Assert.Equal("ours", catalog.Plugins.Single().Id);
    }

    [Fact]
    public void Manifest_Signature_IsReadAndChecked()
    {
        PluginManifestParseResult Parse(string signature) => PluginManifestParser.Parse(
            $$"""{ {{signature}} "id": "hello", "run": { "command": "node", "args": ["main.js"] } }""", Path.Combine(_root, "hello"));

        Assert.Equal(1, Parse("\"pylon\": 1,").Manifest!.Signature);
        // Installed plugins from before the signature keep working: only the catalog asks for it.
        Assert.Equal(0, Parse("").Manifest!.Signature);
        Assert.Null(Parse("\"pylon\": \"yes\",").Manifest);
        Assert.Null(Parse("\"pylon\": 0,").Manifest);
        Assert.Contains("더 새 Pylon", Parse("\"pylon\": 99,").Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://github.com/a/b")]
    [InlineData("https://github.com/onlyowner")]
    [InlineData("https://github.com/a/b#--evil")]
    [InlineData("https://-bad.example.com/a/b")]
    [InlineData("https://github.com/a/../b")]
    public void RepoLocation_RejectsUnsafeAddresses(string input)
        => Assert.False(RepoLocation.TryParse(input, out _, out _));

    [Theory]
    [InlineData("shot.png", "shot.png")]
    [InlineData("../shot.png", null)]
    [InlineData("shot.svg", null)]
    public void Manifest_Image_MustBeAPictureInsideThePluginFolder(string image, string? expected)
    {
        var json = $$"""{ "id": "pic", "image": "{{image}}", "run": { "command": "node", "args": ["main.js"] } }""";
        var parsed = PluginManifestParser.ParseFile(WritePlugin("pic", json));

        Assert.True(parsed.IsValid, parsed.Error);
        Assert.Equal(expected, parsed.Manifest!.Image);
    }

    private sealed class FakeDiscoverRunner : IPluginDiscoverRunner
    {
        public IReadOnlyDictionary<string, string>? Env;
        public PluginDiscoverResult Result = new(true, [new PluginPickOption("a/b", "a/b", "GitHub")], "");

        public PluginDiscoverResult Run(string nodePath, string scriptPath, string workingDirectory, IReadOnlyDictionary<string, string> env, TimeSpan timeout)
        {
            Env = env;
            return Result;
        }
    }

    private const string PickerManifest = """
        { "id": "pick", "run": { "command": "node", "args": ["main.js"] }, "discover": { "entry": "discover.js" },
          "config": [{ "key": "repos", "type": "lines", "picker": true }] }
        """;

    [Fact]
    public void Manifest_Picker_NeedsADiscoverScriptInsideTheFolder()
    {
        var ok = PluginManifestParser.ParseFile(WritePlugin("pick", PickerManifest));
        Assert.True(ok.IsValid, ok.Error);
        Assert.Equal("discover.js", ok.Manifest!.Discover);
        Assert.True(ok.Manifest.ConfigFields[0].Picker);

        var noScript = PluginManifestParser.ParseFile(WritePlugin("nopick",
            """{ "id": "nopick", "run": { "command": "node", "args": ["main.js"] }, "config": [{ "key": "repos", "type": "lines", "picker": true }] }"""));
        Assert.False(noScript.IsValid);

        var outside = PluginManifestParser.ParseFile(WritePlugin("out",
            """{ "id": "out", "run": { "command": "node", "args": ["main.js"] }, "discover": { "entry": "../x.js" } }"""));
        Assert.False(outside.IsValid);
    }

    [Fact]
    public void Discover_RunsTheScriptWithTheFormValues()
    {
        WritePlugin("pick", PickerManifest);
        var runner = new FakeDiscoverRunner();
        using var service = new PluginService(new FakeLauncher(), new FakeNodeProbe(Node(22)), PluginsDir, null,
            Path.Combine(_root, "data"), Path.Combine(_root, "plugins.json"), toolChecker: new FakeToolChecker(),
            badgePollInterval: Timeout.InfiniteTimeSpan, discoverRunner: runner);
        service.Refresh();

        var result = service.Discover("pick", new Dictionary<string, string> { ["host"] = "both" });

        Assert.True(result.Succeeded);
        Assert.Equal("a/b", result.Options.Single().Value);
        Assert.Contains("both", runner.Env!["PYLON_PLUGIN_CONFIG"]);
        Assert.True(runner.Env.ContainsKey("PATH"));
        Assert.False(service.Discover("nope", new Dictionary<string, string>()).Succeeded);
    }

    [Fact]
    public void DiscoverOutput_IsParsedDefensively()
    {
        var ok = PluginDiscoverParser.Parse("""{ "options": [{ "value": "a/b", "label": "a/b", "group": "GitHub" }, { "value": "a/b" }, { "value": "x\ny" }, { "nope": 1 }], "warnings": ["w"] }""");
        Assert.True(ok.Succeeded);
        Assert.Equal(["a/b"], ok.Options.Select(o => o.Value));
        Assert.Equal("w", ok.Message);

        Assert.False(PluginDiscoverParser.Parse("""{ "options": [], "error": "gh 로그인 필요" }""").Succeeded);
        Assert.False(PluginDiscoverParser.Parse("not json").Succeeded);
    }

    [Fact]
    public void ApplyingThePicker_KeepsHandTypedLines_AndDropsUncheckedOnes()
    {
        var merged = Pylon.Core.ViewModels.Features.Plugins.PluginConfigFieldViewModel.MergePicked(
            "gh@ghe.corp.com:o/r\r\na/old\r\na/keep",
            [("a/old", false), ("a/keep", true), ("a/new", true), ("a/skip", false)]);

        Assert.Equal(["gh@ghe.corp.com:o/r", "a/keep", "a/new"], merged.Split("\r\n"));
    }

    private const string ListManifest = """
        { "id": "multi", "run": { "command": "node", "args": ["main.js"] }, "discover": { "entry": "discover.js" },
          "requires": { "tools": [{ "name": "glab", "eachIn": "sources", "when": { "kind": "gitlab" }, "hostConfigKey": "host" }] },
          "config": [
            { "key": "sources", "label": "서버", "type": "list", "required": true, "itemTitle": "{kind} {host}", "addLabel": "서버 추가",
              "fields": [
                { "key": "kind", "type": "select", "options": ["github", "gitlab"], "default": "github", "required": true },
                { "key": "host", "type": "string" },
                { "key": "repos", "type": "lines", "required": true, "picker": true }
              ] },
            { "key": "interval", "type": "number", "default": 240, "min": 60 }
          ] }
        """;

    [Fact]
    public void ListField_IsSavedAsTypedObjects_AndLoadsBack()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("multi", ListManifest)).Manifest!;
        var field = manifest.ConfigFields[0];
        Assert.Equal(PluginConfigFieldType.List, field.Type);
        Assert.Equal(3, field.ItemFields!.Count);

        var items = new[]
        {
            new Dictionary<string, string> { ["kind"] = "github", ["host"] = "", ["repos"] = "a/b\nc/d" },
            new Dictionary<string, string> { ["kind"] = "gitlab", ["host"] = "git.example.com", ["repos"] = "g/p" },
        };
        var values = new Dictionary<string, string> { ["sources"] = PluginConfig.FormatItems(field, items), ["interval"] = "240" };
        Assert.Empty(PluginConfig.Validate(manifest, values));

        var data = Path.Combine(_root, "cfg");
        PluginConfig.Save(manifest, data, values);
        var json = File.ReadAllText(PluginConfig.FilePath(data, "multi"));
        using (var doc = System.Text.Json.JsonDocument.Parse(json))
        {
            var first = doc.RootElement.GetProperty("sources")[0];
            Assert.Equal("github", first.GetProperty("kind").GetString());
            Assert.Equal(["a/b", "c/d"], first.GetProperty("repos").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(240, doc.RootElement.GetProperty("interval").GetDouble());
        }

        var loaded = PluginConfig.ParseItems(PluginConfig.Load(manifest, data)["sources"]);
        Assert.Equal(2, loaded.Count);
        Assert.Equal("git.example.com", loaded[1]["host"]);
        Assert.Equal("a/b\nc/d", loaded[0]["repos"]);
    }

    [Fact]
    public void ListField_NeedsAnItem_AndEachItemsRequiredFields()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("multi", ListManifest)).Manifest!;
        var field = manifest.ConfigFields[0];

        var none = new Dictionary<string, string> { ["sources"] = "[]" };
        Assert.Equal("sources", PluginConfig.FirstMissingRequired(manifest, none)!.Key);
        Assert.Contains("sources", PluginConfig.Validate(manifest, none).Keys);

        var emptyRepos = new Dictionary<string, string>
        {
            ["sources"] = PluginConfig.FormatItems(field, [new Dictionary<string, string> { ["kind"] = "github", ["repos"] = "" }]),
        };
        Assert.NotNull(PluginConfig.FirstMissingRequired(manifest, emptyRepos));
        Assert.Contains("sources.0.repos", PluginConfig.Validate(manifest, emptyRepos).Keys);

        var badKind = new Dictionary<string, string>
        {
            ["sources"] = PluginConfig.FormatItems(field, [new Dictionary<string, string> { ["kind"] = "svn", ["repos"] = "a/b" }]),
        };
        Assert.Contains("sources.0.kind", PluginConfig.Validate(manifest, badKind).Keys);
    }

    [Fact]
    public void ListField_ToolsAreRequiredPerMatchingItem()
    {
        WritePlugin("multi", ListManifest);
        var tools = new FakeToolChecker();
        using var service = CreateService(new FakeLauncher(), tools: tools);
        service.Refresh();
        // Only a GitHub item: glab is not needed.
        PluginConfig.Save(
            PluginManifestParser.ParseFile(Path.Combine(PluginsDir, "multi")).Manifest!, Path.Combine(_root, "data"),
            new Dictionary<string, string>
            {
                ["sources"] = """[{"kind":"github","host":"","repos":["a/b"]}]""",
            });
        service.Refresh();
        Assert.Empty(service.Plugins.Single().ToolLines);

        PluginConfig.Save(
            PluginManifestParser.ParseFile(Path.Combine(PluginsDir, "multi")).Manifest!, Path.Combine(_root, "data"),
            new Dictionary<string, string>
            {
                ["sources"] = """[{"kind":"gitlab","host":"git.example.com","repos":["g/p"]},{"kind":"gitlab","host":"git.example.com","repos":["g/q"]}]""",
            });
        service.Refresh();
        Assert.Single(service.Plugins.Single().ToolLines); // one glab check for the shared host
    }

    private const string ManagedManifest = """
        { "id": "managed", "run": { "command": "node", "args": ["main.js"] },
          "config": [
            { "key": "sources", "type": "list", "hidden": true,
              "fields": [ { "key": "kind", "type": "select", "options": ["github", "gitlab"], "default": "github" },
                          { "key": "repos", "type": "lines", "required": true } ] },
            { "key": "interval", "type": "number", "default": 240, "min": 60 }
          ] }
        """;

    [Fact]
    public void CardManagedField_IsSavedByTheCard_AndKeptWhenTheFormIsSaved()
    {
        WritePlugin("managed", ManagedManifest);
        using var service = CreateService(new FakeLauncher());
        service.Refresh();

        // Nothing is required: the plugin can start empty and the card adds servers.
        Assert.NotEqual(PluginStatus.NeedsSetup, service.Plugins.Single().Status);
        Assert.Equal("[]", service.GetManagedConfig("managed")!["sources"]);

        var saved = service.SaveManagedConfig("managed", "sources", """[{"kind":"gitlab","repos":["g/p","g/q"]}]""");
        Assert.True(saved.Succeeded);
        Assert.Contains("gitlab", service.GetManagedConfig("managed")!["sources"]);

        // The settings form only knows the visible fields; saving it must not wipe the card's servers.
        Assert.True(service.SaveConfig("managed", new Dictionary<string, string> { ["interval"] = "120" }).Succeeded);
        var items = PluginConfig.ParseItems(service.GetManagedConfig("managed")!["sources"]);
        Assert.Equal("g/p\ng/q", items.Single()["repos"]);
        Assert.Equal("120", service.GetConfig("managed")!.Values["interval"]);

        // Invalid content from a card is refused with a keyed error; visible fields cannot be written this way.
        var bad = service.SaveManagedConfig("managed", "sources", """[{"kind":"github","repos":[]}]""");
        Assert.False(bad.Succeeded);
        Assert.Contains("sources.0.repos", bad.Errors.Keys);
        Assert.False(service.SaveManagedConfig("managed", "interval", "999").Succeeded);
    }

    [Fact]
    public void ListFieldViewModel_AddsAndRemovesItems_AndTitlesThem()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("multi", ListManifest)).Manifest!;
        var list = new PluginConfigFieldViewModel(manifest.ConfigFields[0], "[]", () => new Dictionary<string, string>());

        list.AddItemCommand.Execute(null);
        list.AddItemCommand.Execute(null);
        Assert.Equal(2, list.ListItems.Count);
        Assert.Equal("github", list.ListItems[0].Title);

        var second = list.ListItems[1];
        second.Fields.Single(f => f.Key == "kind").Value = "gitlab";
        second.Fields.Single(f => f.Key == "host").Value = "git.example.com";
        second.Fields.Single(f => f.Key == "repos").Value = "g/p";
        Assert.Equal("gitlab git.example.com", second.Title);

        var items = PluginConfig.ParseItems(list.GetValue());
        Assert.Equal(["github", "gitlab"], items.Select(i => i["kind"]));
        Assert.Equal("g/p", items[1]["repos"]);

        list.ListItems[0].RemoveCommand.Execute(null);
        Assert.Single(list.ListItems);
        Assert.Equal("gitlab", PluginConfig.ParseItems(list.GetValue()).Single()["kind"]);
    }

    [Fact]
    public void Uninstall_RemovesTheCopy_AndTheCatalogEntryComesBack()
    {
        WriteRemotePlugin("sample");
        var catalog = CreateCatalog();
        catalog.Refresh();
        using var service = CreateService(new FakeLauncher(), catalog: catalog);
        service.Refresh();
        service.Install("sample");

        Assert.True(service.Uninstall("sample").Succeeded);
        Assert.False(Directory.Exists(Path.Combine(PluginsDir, "sample")));
        Assert.False(service.Plugins.Single().IsInstalled);

        // A user's own plugin (not from any catalog) is never deleted.
        WritePlugin("mine");
        service.Refresh();
        Assert.False(service.Uninstall("mine").Succeeded);
        Assert.True(Directory.Exists(Path.Combine(PluginsDir, "mine")));
    }

    [Fact]
    public void Refresh_StartsEnabledPluginsOnceNodeAppears()
    {
        WritePlugin("good");
        var launcher = new FakeLauncher();
        var probe = new FakeNodeProbe(Node(22));
        using var service = new PluginService(launcher, probe, PluginsDir, null, Path.Combine(_root, "data"), Path.Combine(_root, "plugins.json"));
        service.Refresh();
        service.StartEnabled(); // app startup: from here on rescans (re)start enabled plugins
        service.SetEnabled("good", true);
        service.StopAll();
        launcher.Started.Clear();

        probe.Result = NodeRuntimeInfo.Missing;
        service.Refresh();
        Assert.Equal(PluginStatus.Unavailable, service.Plugins.Single().Status);
        Assert.Empty(launcher.Started);

        probe.Result = Node(22);
        service.Refresh();
        Assert.Single(launcher.Started);
        Assert.Equal(PluginStatus.Running, service.Plugins.Single().Status);
    }


    // ---- config + tools ----

    private const string WatchManifest = """
        {
          "id": "watch", "name": "Watch", "version": "1.0.0",
          "run": { "command": "node", "args": ["main.js"] },
          "requires": { "tools": [
            { "name": "gh",   "when": { "host": "github" } },
            { "name": "glab", "when": { "host": "gitlab" }, "hostConfigKey": "gitlabHost" } ] },
          "config": [
            { "key": "host", "label": "호스트", "type": "select", "options": ["github", "gitlab"], "default": "github", "required": true },
            { "key": "gitlabHost", "label": "GitLab 주소", "type": "string", "showWhen": { "host": "gitlab" } },
            { "key": "repos", "label": "레포", "type": "lines", "required": true },
            { "key": "interval", "label": "간격", "type": "number", "default": 300, "min": 60 }
          ]
        }
        """;

    private static Dictionary<string, string> Values(string host = "github", string repos = "a/b", string interval = "300", string gitlabHost = "")
        => new() { ["host"] = host, ["repos"] = repos, ["interval"] = interval, ["gitlabHost"] = gitlabHost };

    [Fact]
    public void Manifest_ParsesConfigFieldsAndTools()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("watch", WatchManifest)).Manifest!;

        Assert.Equal(4, manifest.ConfigFields.Count);
        Assert.Equal(PluginConfigFieldType.Lines, manifest.ConfigFields[2].Type);
        Assert.Equal(("gitlab", "gitlabHost"), (manifest.ToolRequirements[1].WhenValue, manifest.ToolRequirements[1].HostConfigKey));
        Assert.Equal("host", manifest.ConfigFields[1].ShowWhenKey);
    }

    [Theory]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "requires": { "tools": [{ "name": "powershell" }] } }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "config": [{ "key": "a", "type": "color" }] }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "config": [{ "key": "a", "type": "select" }] }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "config": [{ "key": "a" }, { "key": "a" }] }""")]
    [InlineData("""{ "id": "hello", "run": { "command": "node", "args": ["main.js"] }, "config": [{ "key": "bad key" }] }""")]
    public void Manifest_InvalidConfigOrTools_AreRejected(string json)
        => Assert.False(PluginManifestParser.ParseFile(WritePlugin("hello", json)).IsValid);

    [Fact]
    public void Config_Validate_ChecksRequiredNumberAndSelect_AndSkipsHiddenFields()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("watch", WatchManifest)).Manifest!;

        Assert.Empty(PluginConfig.Validate(manifest, Values()));
        Assert.Contains("repos", PluginConfig.Validate(manifest, Values(repos: "  ")).Keys);
        Assert.Contains("interval", PluginConfig.Validate(manifest, Values(interval: "10")).Keys);
        Assert.Contains("interval", PluginConfig.Validate(manifest, Values(interval: "abc")).Keys);
        Assert.Contains("host", PluginConfig.Validate(manifest, Values(host: "bitbucket")).Keys);
        // gitlabHost is only shown (and validated) for gitlab.
        var hidden = Values(gitlabHost: "!!");
        Assert.Empty(PluginConfig.Validate(manifest, hidden));
    }

    [Fact]
    public void Config_SaveThenLoad_RoundTripsTypedValues()
    {
        var manifest = PluginManifestParser.ParseFile(WritePlugin("watch", WatchManifest)).Manifest!;
        var data = Path.Combine(_root, "data");

        PluginConfig.Save(manifest, data, Values(repos: "a/b\n  c/d \n\n", interval: "120"));

        var json = File.ReadAllText(PluginConfig.FilePath(data, "watch"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(["a/b", "c/d"], doc.RootElement.GetProperty("repos").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(120, doc.RootElement.GetProperty("interval").GetDouble());

        var loaded = PluginConfig.Load(manifest, data);
        Assert.Equal("a/b\nc/d", loaded["repos"]);
        Assert.Equal("120", loaded["interval"]);
        Assert.Equal("github", loaded["host"]);
    }

    [Fact]
    public void RequiredSettingMissing_ShowsNeedsSetup_AndBlocksEnable_UntilConfigured()
    {
        WritePlugin("watch", WatchManifest);
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();

        var info = service.Plugins.Single();
        Assert.Equal(PluginStatus.NeedsSetup, info.Status);
        Assert.Contains("레포", info.Detail);
        Assert.False(info.CanToggle);
        Assert.False(service.SetEnabled("watch", true));

        Assert.True(service.SaveConfig("watch", Values()).Succeeded);
        Assert.Equal(PluginStatus.Disabled, service.Plugins.Single().Status);
        Assert.True(service.SetEnabled("watch", true));
        Assert.Single(launcher.Started);
    }

    [Fact]
    public void SaveConfig_WithInvalidValues_ReportsErrors_AndDoesNotTouchTheRunningPlugin()
    {
        WritePlugin("watch", WatchManifest);
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();
        service.SaveConfig("watch", Values());
        service.SetEnabled("watch", true);

        var result = service.SaveConfig("watch", Values(interval: "5"));

        Assert.False(result.Succeeded);
        Assert.Contains("interval", result.Errors.Keys);
        Assert.Single(launcher.Started);
        Assert.False(launcher.Started[0].Killed);
    }

    [Fact]
    public void SaveConfig_RestartsARunningPlugin_AfterStoppingTheOldOne()
    {
        WritePlugin("watch", WatchManifest);
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        service.Refresh();
        service.SaveConfig("watch", Values());
        service.SetEnabled("watch", true);

        Assert.True(service.SaveConfig("watch", Values(repos: "x/y")).Succeeded);

        Assert.Equal(2, launcher.Started.Count);
        Assert.True(launcher.Started[0].Killed);
        Assert.False(launcher.Started[1].Killed);
        Assert.Equal(PluginStatus.Running, service.Plugins.Single().Status);
        Assert.Equal("x/y", service.GetConfig("watch")!.Values["repos"]);
    }

    [Fact]
    public void RequiredTool_IsCheckedForTheChosenHostOnly()
    {
        WritePlugin("watch", WatchManifest);
        var tools = new FakeToolChecker { ["gh"] = new PluginToolStatus("gh", true, false, "gh에 로그인되어 있지 않습니다.") };
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher, tools: tools);
        service.Refresh();

        // github selected: gh is not logged in -> cannot run, and the reason says why.
        Assert.True(service.SaveConfig("watch", Values()).Succeeded);
        var info = service.Plugins.Single();
        Assert.Equal(PluginStatus.Unavailable, info.Status);
        Assert.Contains("로그인", info.Detail);
        Assert.False(service.SetEnabled("watch", true));
        Assert.Contains("gh", tools.Calls.Select(c => c.Name));
        Assert.DoesNotContain("glab", tools.Calls.Select(c => c.Name));

        // gitlab selected: glab is checked (with the configured host), gh no longer matters.
        Assert.True(service.SaveConfig("watch", Values(host: "gitlab", gitlabHost: "git.example.com")).Succeeded);
        Assert.Contains(("glab", "git.example.com"), tools.Calls);
        Assert.Equal(PluginStatus.Disabled, service.Plugins.Single().Status);
        Assert.True(service.SetEnabled("watch", true));
    }


    [Fact]
    public async Task SidebarViewModel_SaveConfig_ReportsFieldErrors_ThenShowsSavedMessage()
    {
        WritePlugin("watch", WatchManifest);
        using var service = CreateService(new FakeLauncher());
        service.Refresh();
        using var vm = new PluginSidebarViewModel(service, new ImmediateUiDispatcher());
        vm.SelectedItem = vm.Items.Single();
        Assert.True(vm.HasConfig);

        var repos = vm.ConfigFields.Single(f => f.Key == "repos");
        repos.Value = "";
        await vm.SaveConfigCommand.ExecuteAsync(null);
        Assert.Contains("레포", repos.Error);
        Assert.NotEqual("저장했습니다.", vm.ConfigMessage);

        vm.ConfigFields.Single(f => f.Key == "repos").Value = "a/b";
        await vm.SaveConfigCommand.ExecuteAsync(null);
        Assert.Equal("저장했습니다.", vm.ConfigMessage);
        Assert.Equal("a/b", vm.ConfigFields.Single(f => f.Key == "repos").Value);
        Assert.Equal(PluginStatus.Disabled, vm.Items.Single().Status);
    }

    [Fact]
    public void SidebarViewModel_ShowsFieldsOnlyWhenTheirShowWhenMatches()
    {
        WritePlugin("watch", WatchManifest);
        using var service = CreateService(new FakeLauncher());
        service.Refresh();
        using var vm = new PluginSidebarViewModel(service, new ImmediateUiDispatcher());
        vm.SelectedItem = vm.Items.Single();

        var gitlabHost = vm.ConfigFields.Single(f => f.Key == "gitlabHost");
        Assert.False(gitlabHost.IsVisible);

        vm.ConfigFields.Single(f => f.Key == "host").Value = "gitlab";
        Assert.True(gitlabHost.IsVisible);
    }

    [Fact]
    public void GetCard_ReturnsPageAndDataLocation_OnlyForPluginsWithACard()
    {
        WritePlugin("withcard", """{ "id": "withcard", "name": "C", "run": { "command": "node", "args": ["main.js"] }, "card": { "title": "목록", "entry": "ui/index.html" } }""");
        WritePlugin("nocard");
        using var service = CreateService(new FakeLauncher());
        service.Refresh();

        var card = service.GetCard("withcard")!;
        Assert.Equal("목록", card.Title);
        Assert.Equal("ui/index.html", card.Entry);
        Assert.Equal(Path.Combine(_root, "data", "withcard", "items.json"), card.ItemsFilePath);
        Assert.Null(service.GetCard("nocard"));
        Assert.True(service.Plugins.Single(p => p.Id == "withcard").HasCard);
    }

    [Fact]
    public void Badges_ReadFromItemsJson_UpdateSidebarViewModel_AndClearWhenDisabled()
    {
        WritePlugin("watch");
        WritePlugin("alerts");
        var launcher = new FakeLauncher();
        using var service = CreateService(launcher);
        using var vm = new PluginSidebarViewModel(service, new ImmediateUiDispatcher());

        service.Refresh();
        Assert.True(service.SetEnabled("watch", true));
        Assert.True(service.SetEnabled("alerts", true));

        var watchItems = Path.Combine(_root, "data", "watch", "items.json");
        var alertsItems = Path.Combine(_root, "data", "alerts", "items.json");
        File.WriteAllText(watchItems, """{ "badgeCount": 3, "items": [] }""");
        File.WriteAllText(alertsItems, """{ "badgeCount": 120, "items": [] }""");

        service.RefreshBadges();

        var watchVm = vm.Items.Single(i => i.Id == "watch");
        var alertsVm = vm.Items.Single(i => i.Id == "alerts");
        Assert.True(watchVm.HasBadge);
        Assert.Equal("3", watchVm.BadgeText);
        Assert.True(alertsVm.HasBadge);
        Assert.Equal("99+", alertsVm.BadgeText);
        Assert.Equal(123, vm.TotalBadgeCount);
        Assert.True(vm.HasTotalBadge);
        Assert.Equal("99+", vm.TotalBadgeText);

        // Disabling clears the badge from the sidebar without deleting items.json.
        Assert.True(service.SetEnabled("alerts", false));
        Assert.False(alertsVm.HasBadge);
        Assert.Equal(3, vm.TotalBadgeCount);
        Assert.Equal("3", vm.TotalBadgeText);
    }

    [Fact]
    public void Badges_DoNotDropToZero_WhenItemsJsonExceedsTheCardLimit()
    {
        WritePlugin("watch");
        using var service = CreateService(new FakeLauncher());
        using var vm = new PluginSidebarViewModel(service, new ImmediateUiDispatcher());
        service.Refresh();
        Assert.True(service.SetEnabled("watch", true));

        var itemsPath = Path.Combine(_root, "data", "watch", "items.json");
        File.WriteAllText(itemsPath, """{ "badgeCount": 4, "items": [] }""");
        service.RefreshBadges();
        var watch = vm.Items.Single(i => i.Id == "watch");
        Assert.Equal("4", watch.BadgeText);

        var length = ItemsJsonFixtures.WriteKoreanRepoWatch(itemsPath, badgeCount: 7);
        Assert.True(length > PluginItemsLimits.MaxFileBytes);
        service.RefreshBadges();
        Assert.Equal(7, watch.BadgeCount);
        Assert.Equal("7", watch.BadgeText);

        using (var stream = new FileStream(itemsPath, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.SetLength(PluginItemsLimits.MaxLookupBytes + 1);
        }

        service.RefreshBadges();
        Assert.Equal(7, watch.BadgeCount);

        File.WriteAllText(itemsPath, "{");
        service.RefreshBadges();
        Assert.Equal(7, watch.BadgeCount);

        File.WriteAllText(itemsPath, """{ "badgeCount": 0, "items": [] }""");
        service.RefreshBadges();
        Assert.Equal(0, watch.BadgeCount);
        Assert.False(watch.HasBadge);
    }

    [Fact]
    public void DevPluginsDirectory_CopiesNewerWorkspaceFilesIntoInstalledFolder_PreservingMarker()
    {
        var devRoot = Path.Combine(_root, "dev-plugins");
        static string WriteAt(string root, string id, string version, string body, DateTime? timestampUtc = null)
        {
            var dir = Path.Combine(root, id);
            Directory.CreateDirectory(dir);
            var manifestPath = Path.Combine(dir, "plugin.json");
            var mainPath = Path.Combine(dir, "main.js");
            File.WriteAllText(manifestPath, $$"""{ "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "run": { "command": "node", "args": ["main.js"] } }""");
            File.WriteAllText(mainPath, body);
            if (timestampUtc is { } ts)
            {
                File.SetLastWriteTimeUtc(manifestPath, ts);
                File.SetLastWriteTimeUtc(mainPath, ts);
            }

            return dir;
        }

        var older = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newer = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        // 1. Workspace has a newer timestamp even with a lower version -> copied into installed folder, .pylon-source.json kept.
        var instDowngraded = WriteAt(PluginsDir, "dev-newer", "1.3.0", "// old", older);
        var markerPath = Path.Combine(instDowngraded, ".pylon-source.json");
        File.WriteAllText(markerPath, """{ "sourceId": "s", "url": "https://example.com/o/r", "stamp": "abc" }""");
        WriteAt(devRoot, "dev-newer", "0.0.1", "// from-dev", newer);

        // 2. Installed has a newer timestamp -> untouched even if workspace version is higher.
        var instNewer = WriteAt(PluginsDir, "inst-newer", "1.0.0", "// keep-inst", newer);
        WriteAt(devRoot, "inst-newer", "2.0.0", "// old-in-dev", older);

        // 3. Exists only in workspace (not installed) -> not auto-installed.
        WriteAt(devRoot, "dev-only", "0.1.0", "// dev-only");

        using var service = new PluginService(
            new FakeLauncher(),
            new FakeNodeProbe(Node(22)),
            PluginsDir,
            catalog: null,
            Path.Combine(_root, "data"),
            Path.Combine(_root, "plugins.json"),
            toolChecker: new FakeToolChecker(),
            badgePollInterval: Timeout.InfiniteTimeSpan,
            devPluginsDirectory: devRoot);
        service.Refresh();

        var byId = service.Plugins.ToDictionary(p => p.Id, StringComparer.Ordinal);
        Assert.Equal(instDowngraded, byId["dev-newer"].Directory);
        Assert.Equal("0.0.1", byId["dev-newer"].Version);
        Assert.Equal("// from-dev", File.ReadAllText(Path.Combine(instDowngraded, "main.js")));
        Assert.True(File.Exists(markerPath));
        Assert.True(byId["dev-newer"].CanUninstall);

        Assert.Equal("1.0.0", byId["inst-newer"].Version);
        Assert.Equal("// keep-inst", File.ReadAllText(Path.Combine(instNewer, "main.js")));
        Assert.False(byId.ContainsKey("dev-only"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20);
        }
    }

    private sealed class FakeToolChecker : IPluginToolChecker
    {
        private readonly Dictionary<string, PluginToolStatus> _byName = new();
        public List<(string Name, string? Host)> Calls { get; } = [];

        public PluginToolStatus this[string name]
        {
            set => _byName[name] = value;
        }

        public PluginToolStatus Check(string name, string? host)
        {
            Calls.Add((name, host));
            return _byName.TryGetValue(name, out var status) ? status : new PluginToolStatus(name, true, true, $"{name} 설치됨 · 로그인됨");
        }
    }

    private sealed class FakeNodeProbe(NodeRuntimeInfo result) : INodeRuntimeProbe
    {
        public NodeRuntimeInfo Result { get; set; } = result;
        public NodeRuntimeInfo Probe() => Result;
    }

    private sealed class FakeLauncher : IPluginProcessLauncher
    {
        public List<FakeProcess> Started { get; } = [];

        public IPluginProcess Start(PluginLaunchSpec spec, Action<string> onOutput, Action<int> onExited)
        {
            var process = new FakeProcess(spec, onOutput, onExited);
            Started.Add(process);
            return process;
        }
    }

    private sealed class FakeProcess(PluginLaunchSpec spec, Action<string> onOutput, Action<int> onExited) : IPluginProcess
    {
        public PluginLaunchSpec Spec { get; } = spec;
        public bool Killed { get; private set; }
        public bool HasExited { get; private set; }

        public void Emit(string line) => onOutput(line);

        public void Crash(int code)
        {
            HasExited = true;
            onExited(code);
        }

        public void Kill() => Killed = true;
        public void Dispose() => Killed = true;
    }
}
