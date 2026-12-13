using Pylon.Core.Plugins;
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
            json ?? $$"""{ "id": "{{id}}", "name": "Plugin {{id}}", "version": "1.0.0", "run": { "command": "node", "args": ["main.js"] } }""");
        File.WriteAllText(Path.Combine(folder, "main.js"), "// plugin");
        return folder;
    }

    private PluginService CreateService(FakeLauncher launcher, NodeRuntimeInfo? node = null, string? bundled = null, IPluginToolChecker? tools = null)
        => new(
            launcher,
            new FakeNodeProbe(node ?? Node(22)),
            PluginsDir,
            bundled,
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
