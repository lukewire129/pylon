using Grove.Core.Core.Plugins;

namespace Grove.Tests;

public sealed class PluginServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "grove-plugin-test-" + Guid.NewGuid().ToString("N"));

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
            json ?? $$"""{ "id": "{{id}}", "name": "Plugin {{id}}", "version": "1.0.0", "run": { "command": "node", "args": ["main.js"] } }""");
        File.WriteAllText(Path.Combine(folder, "main.js"), "// plugin");
        return folder;
    }

    private PluginService CreateService(FakeLauncher launcher, NodeRuntimeInfo? node = null, string? bundled = null)
        => new(
            launcher,
            new FakeNodeProbe(node ?? Node(22)),
            PluginsDir,
            bundled,
            Path.Combine(_root, "data"),
            Path.Combine(_root, "plugins.json"),
            restartBackoff: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);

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
        Assert.Equal("good", started.Spec.Environment["GROVE_PLUGIN_ID"]);
        Assert.Equal(PluginStatus.Running, service.Plugins.Single().Status);

        Assert.True(service.SetEnabled("good", false));
        Assert.True(started.Killed);
        Assert.Equal(PluginStatus.Disabled, service.Plugins.Single().Status);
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

        Assert.Equal("good", Assert.Single(second.Started).Spec.Environment["GROVE_PLUGIN_ID"]);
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

    [Fact]
    public void BundledPlugins_AreCopiedOnce_AndUpdatedOnlyWhenNewer()
    {
        var bundled = Path.Combine(_root, "bundled");
        WritePlugin("sample", dir: bundled);

        using var service = CreateService(new FakeLauncher(), bundled: bundled);
        service.Refresh();
        Assert.Single(service.Plugins);

        // User edits the installed copy; same version must not overwrite it.
        var installedScript = Path.Combine(PluginsDir, "sample", "main.js");
        File.WriteAllText(installedScript, "// edited by user");
        service.Refresh();
        Assert.Equal("// edited by user", File.ReadAllText(installedScript));

        // Newer bundled version replaces it.
        WritePlugin("sample", """{ "id": "sample", "version": "1.1.0", "run": { "command": "node", "args": ["main.js"] } }""", bundled);
        service.Refresh();
        Assert.Equal("// plugin", File.ReadAllText(installedScript));
        Assert.Equal("1.1.0", service.Plugins.Single().Version);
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
