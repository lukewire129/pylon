using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;

namespace Pylon.Tests;

public sealed class FileTreeLazyLoadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pylon-filetree-tests-" + Guid.NewGuid().ToString("N"));

    public FileTreeLazyLoadTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup */ }
    }

    [Fact]
    public async Task Previously_excluded_folders_are_shown_and_loaded_lazily_on_expand()
    {
        var binDir = Directory.CreateDirectory(Path.Combine(_root, "bin", "Debug")).FullName;
        var nodeModulesPkgDir = Directory.CreateDirectory(Path.Combine(_root, "node_modules", "sample-pkg")).FullName;
        var gitDir = Directory.CreateDirectory(Path.Combine(_root, ".git")).FullName;
        var emptyDistDir = Directory.CreateDirectory(Path.Combine(_root, "dist")).FullName;
        var srcDir = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;

        await File.WriteAllTextAsync(Path.Combine(binDir, "app.dll"), "dll");
        await File.WriteAllTextAsync(Path.Combine(nodeModulesPkgDir, "index.js"), "export {};");
        await File.WriteAllTextAsync(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/main");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Program.cs"), "// hello");

        var fs = new FileSystemService();
        var tree = await fs.LoadFileTreeAsync("wt-1", _root, isRealPath: true);

        // Previously excluded folders are now visible at root
        var binNode = Assert.Single(tree, n => n.IsDirectory && n.Name == "bin");
        var nodeModulesNode = Assert.Single(tree, n => n.IsDirectory && n.Name == "node_modules");
        var gitNode = Assert.Single(tree, n => n.IsDirectory && n.Name == ".git");
        var distNode = Assert.Single(tree, n => n.IsDirectory && n.Name == "dist");
        var srcNode = Assert.Single(tree, n => n.IsDirectory && n.Name == "src");

        // Non-empty heavy folders start with a placeholder for lazy loading
        Assert.True(binNode.HasUnloadedChildren);
        Assert.True(Assert.Single(binNode.Children).IsPlaceholder);
        Assert.True(nodeModulesNode.HasUnloadedChildren);
        Assert.True(Assert.Single(nodeModulesNode.Children).IsPlaceholder);
        Assert.True(gitNode.HasUnloadedChildren);
        Assert.True(Assert.Single(gitNode.Children).IsPlaceholder);

        // Empty heavy folder does not get a fake placeholder
        Assert.False(distNode.HasUnloadedChildren);
        Assert.Empty(distNode.Children);

        // Regular folder still scans eagerly
        Assert.False(srcNode.HasUnloadedChildren);
        Assert.Contains(srcNode.Children, f => !f.IsDirectory && f.Name == "Program.cs");

        // Expanding node_modules via RightInspectorViewModel loads its direct children lazily
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());

        await inspector.LoadDirectoryChildrenAsync(nodeModulesNode);
        Assert.False(nodeModulesNode.HasUnloadedChildren);
        var pkgNode = Assert.Single(nodeModulesNode.Children);
        Assert.False(pkgNode.IsPlaceholder);
        Assert.Equal("sample-pkg", pkgNode.Name);
        Assert.Equal("node_modules/sample-pkg", pkgNode.RelativePath);
        Assert.True(pkgNode.HasUnloadedChildren);

        // Expanding nested subdirectory inside node_modules loads its files
        await inspector.LoadDirectoryChildrenAsync(pkgNode);
        Assert.False(pkgNode.HasUnloadedChildren);
        var indexJs = Assert.Single(pkgNode.Children);
        Assert.Equal("index.js", indexJs.Name);
        Assert.Equal("node_modules/sample-pkg/index.js", indexJs.RelativePath);
    }

    [Fact]
    public async Task Placeholder_node_cannot_be_opened_as_a_file()
    {
        var fs = new FileSystemService();
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var launcher = new FakeShellLauncherService();
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService(), shellLauncher: launcher);

        var fileOpened = false;
        inspector.FileOpenRequested += (_, _) => fileOpened = true;

        var placeholder = FileTreeNode.CreatePlaceholder();
        await inspector.OpenFileNodeAsync(placeholder);
        Assert.False(fileOpened);
        Assert.False(inspector.OpenFileTreeTargetWithDefaultApp(placeholder));
        Assert.Empty(launcher.OpenedFilesWithDefaultApp);
    }
}
