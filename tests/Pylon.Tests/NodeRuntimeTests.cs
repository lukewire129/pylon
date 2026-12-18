using Pylon.Core.Plugins;

namespace Pylon.Tests;

public sealed class NodeRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-node-test-" + Guid.NewGuid().ToString("N"));

    public NodeRuntimeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Fact]
    public void FindExisting_PrefersPathOverWellKnownInstallFolders()
    {
        var pathNode = WriteNode(Path.Combine(_root, "path-bin"));
        var programFilesNode = WriteNode(Path.Combine(_root, "Program Files", "nodejs"));
        var env = EmptySearch() with
        {
            PathEnv = Path.GetDirectoryName(pathNode)!,
            ProgramFiles = Path.Combine(_root, "Program Files")
        };

        Assert.Equal(pathNode, NodeLocator.FindExisting(env));
        Assert.True(File.Exists(programFilesNode));
    }

    [Fact]
    public void FindExisting_FindsFnmDefaultAlias_WhenPathHasNoNode()
    {
        var fnmRoot = Path.Combine(_root, "fnm");
        var install = Path.Combine(fnmRoot, "node-versions", "v26.15.1", "installation");
        var node = WriteNode(install);
        var alias = Path.Combine(fnmRoot, "aliases", "default");
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        Directory.CreateDirectory(alias);
        File.Copy(node, Path.Combine(alias, "node.exe"));

        var env = EmptySearch() with { FnmDir = fnmRoot, AppData = Path.Combine(_root, "AppData") };

        Assert.Equal(Path.GetFullPath(Path.Combine(alias, "node.exe")), NodeLocator.FindExisting(env));
    }

    [Fact]
    public void FindExisting_FindsLatestFnmInstall_WhenDefaultAliasIsMissing()
    {
        var fnmRoot = Path.Combine(_root, "fnm");
        WriteNode(Path.Combine(fnmRoot, "node-versions", "v22.11.0", "installation"));
        var latest = WriteNode(Path.Combine(fnmRoot, "node-versions", "v26.15.1", "installation"));
        var env = EmptySearch() with { FnmDir = fnmRoot };

        Assert.Equal(latest, NodeLocator.FindExisting(env));
    }

    [Fact]
    public void FindExisting_FindsNvmSymlinkAndVoltaAndScoop()
    {
        var nvm = WriteNode(Path.Combine(_root, "nvm-symlink"));
        Assert.Equal(nvm, NodeLocator.FindExisting(EmptySearch() with { NvmSymlink = Path.GetDirectoryName(nvm) }));

        var volta = WriteNode(Path.Combine(_root, "Volta", "bin"));
        Assert.Equal(volta, NodeLocator.FindExisting(EmptySearch() with { VoltaHome = Path.Combine(_root, "Volta") }));

        var scoopRoot = Path.Combine(_root, "scoop-user");
        var scoop = WriteNode(Path.Combine(scoopRoot, "scoop", "apps", "nodejs-lts", "current"));
        Assert.Equal(scoop, NodeLocator.FindExisting(EmptySearch() with { UserProfile = scoopRoot }));
    }

    [Fact]
    public void Probe_FindsNode_WhenPathDoesNotContainNode()
    {
        var current = NodeSearchEnvironment.Current();
        var stripped = current with { PathEnv = StripNodeDirectories(current.PathEnv) };
        if (NodeLocator.FindExisting(stripped) is null)
        {
            return;
        }

        var probed = new NodeRuntimeProbe(searchEnvironment: () => stripped).Probe();

        Assert.True(probed.IsAvailable, probed.Message);
        Assert.False(string.IsNullOrWhiteSpace(probed.Path));
        Assert.True(File.Exists(probed.Path));
        Assert.NotNull(probed.Version);
    }

    [Fact]
    public void PrependNodeDirectory_PutsNodeFolderFirstWithoutDuplicates()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Windows\system32;C:\node;C:\Windows"
        };

        PluginProcessEnvironment.PrependNodeDirectory(environment, @"C:\node\node.exe");

        var entries = environment["PATH"].Split(Path.PathSeparator);
        Assert.Equal(@"C:\node", entries[0]);
        Assert.Single(entries, e => e.TrimEnd('\\').Equals(@"C:\node", StringComparison.OrdinalIgnoreCase));
    }

    private static string StripNodeDirectories(string pathEnv)
        => string.Join(
            Path.PathSeparator,
            pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(dir => !File.Exists(Path.Combine(dir.Trim('"'), "node.exe"))));

    private NodeSearchEnvironment EmptySearch() => new(
        PathEnv: string.Empty,
        ProgramFiles: Path.Combine(_root, "missing-pf"),
        ProgramFilesX86: Path.Combine(_root, "missing-pfx86"),
        LocalAppData: Path.Combine(_root, "missing-local"),
        AppData: Path.Combine(_root, "missing-roaming"),
        UserProfile: Path.Combine(_root, "missing-user"),
        ProgramData: Path.Combine(_root, "missing-pd"),
        FnmDir: null,
        NvmHome: null,
        NvmSymlink: null,
        VoltaHome: null);

    private static string WriteNode(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.GetFullPath(Path.Combine(directory, "node.exe"));
        File.WriteAllBytes(path, [0]);
        return path;
    }
}
