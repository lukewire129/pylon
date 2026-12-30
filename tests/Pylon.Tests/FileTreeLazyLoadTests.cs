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

    [Fact]
    public async Task Reloading_same_target_preserves_expanded_folders_and_node_instances_while_merging_changes()
    {
        var subADir = Directory.CreateDirectory(Path.Combine(_root, "src", "SubA")).FullName;
        var subBDir = Directory.CreateDirectory(Path.Combine(_root, "src", "SubB")).FullName;
        var docsDir = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        var removedFile = Path.Combine(subADir, "Old.cs");
        await File.WriteAllTextAsync(removedFile, "class Old {}");
        await File.WriteAllTextAsync(Path.Combine(subBDir, "B.cs"), "class B {}");
        await File.WriteAllTextAsync(Path.Combine(docsDir, "README.md"), "# docs");

        var fs = new FileSystemService();
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var project = await state.RegisterLocalProjectAsync(_root, activeWorkId: null);
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());

        await inspector.LoadProjectAsync(project, forceRefresh: true);

        var srcNode = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "src");
        var subANode = Assert.Single(srcNode.Children, n => n.IsDirectory && n.Name == "SubA");
        var subBNode = Assert.Single(srcNode.Children, n => n.IsDirectory && n.Name == "SubB");
        var docsNode = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "docs");

        srcNode.IsExpanded = true;
        subANode.IsExpanded = true;
        Assert.False(subBNode.IsExpanded);
        Assert.False(docsNode.IsExpanded);

        // Mutate files on disk and reload the same target
        File.Delete(removedFile);
        await File.WriteAllTextAsync(Path.Combine(subADir, "Added.cs"), "class Added {}");
        Directory.CreateDirectory(Path.Combine(_root, "tests"));

        await inspector.RefreshCurrentTargetQuietlyAsync();

        var reloadedSrc = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "src");
        var reloadedSubA = Assert.Single(reloadedSrc.Children, n => n.IsDirectory && n.Name == "SubA");
        var reloadedSubB = Assert.Single(reloadedSrc.Children, n => n.IsDirectory && n.Name == "SubB");
        var reloadedDocs = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "docs");

        Assert.Same(srcNode, reloadedSrc);
        Assert.Same(subANode, reloadedSubA);
        Assert.True(reloadedSrc.IsExpanded);
        Assert.True(reloadedSubA.IsExpanded);
        Assert.False(reloadedSubB.IsExpanded);
        Assert.False(reloadedDocs.IsExpanded);
        Assert.DoesNotContain(reloadedSubA.Children, f => f.Name == "Old.cs");
        Assert.Contains(reloadedSubA.Children, f => f.Name == "Added.cs");
        Assert.Contains(inspector.FileTree, n => n.IsDirectory && n.Name == "tests");

        // Explicitly collapsing SubA should remain collapsed across subsequent reloads
        reloadedSubA.IsExpanded = false;
        await inspector.RefreshCurrentTargetQuietlyAsync();

        Assert.True(reloadedSrc.IsExpanded);
        Assert.False(reloadedSubA.IsExpanded);
    }

    [Fact]
    public async Task Switching_projects_and_returning_restores_expanded_folder_state()
    {
        var repoA = Directory.CreateDirectory(Path.Combine(_root, "repo-a")).FullName;
        var repoB = Directory.CreateDirectory(Path.Combine(_root, "repo-b")).FullName;
        Directory.CreateDirectory(Path.Combine(repoA, "src", "Nested"));
        await File.WriteAllTextAsync(Path.Combine(repoA, "src", "Nested", "A.cs"), "class A {}");
        Directory.CreateDirectory(Path.Combine(repoB, "lib"));
        await File.WriteAllTextAsync(Path.Combine(repoB, "lib", "B.cs"), "class B {}");

        var fs = new FileSystemService();
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var projectA = await state.RegisterLocalProjectAsync(repoA, activeWorkId: null);
        var projectB = await state.RegisterLocalProjectAsync(repoB, activeWorkId: null);
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());

        await inspector.LoadProjectAsync(projectA, forceRefresh: true);
        var srcA = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "src");
        var nestedA = Assert.Single(srcA.Children, n => n.IsDirectory && n.Name == "Nested");
        srcA.IsExpanded = true;
        nestedA.IsExpanded = true;

        await inspector.LoadProjectAsync(projectB, forceRefresh: true);
        var libB = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "lib");
        libB.IsExpanded = true;

        // Return to Project A (cache hit)
        await inspector.LoadProjectAsync(projectA, forceRefresh: false);
        var restoredSrcA = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "src");
        var restoredNestedA = Assert.Single(restoredSrcA.Children, n => n.IsDirectory && n.Name == "Nested");
        Assert.True(restoredSrcA.IsExpanded);
        Assert.True(restoredNestedA.IsExpanded);

        // Return to Project B (bypassing cache so a fresh scan restores expanded state)
        inspector.InvalidateCachedPath(repoB);
        await inspector.LoadProjectAsync(projectB, forceRefresh: true);
        var restoredLibB = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "lib");
        Assert.True(restoredLibB.IsExpanded);
    }

    [Fact]
    public async Task Reloading_same_target_preserves_expanded_lazy_directories_and_updates_their_children()
    {
        var pkgDir = Directory.CreateDirectory(Path.Combine(_root, "node_modules", "sample-pkg")).FullName;
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "index.js"), "export {};");

        var fs = new FileSystemService();
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var project = await state.RegisterLocalProjectAsync(_root, activeWorkId: null);
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());

        await inspector.LoadProjectAsync(project, forceRefresh: true);
        var nodeModules = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "node_modules");
        nodeModules.IsExpanded = true;
        await inspector.LoadDirectoryChildrenAsync(nodeModules);

        var samplePkg = Assert.Single(nodeModules.Children, n => n.IsDirectory && n.Name == "sample-pkg");
        samplePkg.IsExpanded = true;
        await inspector.LoadDirectoryChildrenAsync(samplePkg);
        Assert.Contains(samplePkg.Children, f => f.Name == "index.js");

        // Add new files inside both the lazy folder and its nested subfolder
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "extra.js"), "export const x = 1;");
        var newPkgDir = Directory.CreateDirectory(Path.Combine(_root, "node_modules", "new-pkg")).FullName;
        await File.WriteAllTextAsync(Path.Combine(newPkgDir, "mod.js"), "export const y = 2;");

        await inspector.RefreshCurrentTargetQuietlyAsync();

        var reloadedModules = Assert.Single(inspector.FileTree, n => n.IsDirectory && n.Name == "node_modules");
        Assert.Same(nodeModules, reloadedModules);
        Assert.True(reloadedModules.IsExpanded);
        Assert.False(reloadedModules.HasUnloadedChildren);
        Assert.Contains(reloadedModules.Children, n => n.IsDirectory && n.Name == "new-pkg");

        var reloadedPkg = Assert.Single(reloadedModules.Children, n => n.IsDirectory && n.Name == "sample-pkg");
        Assert.Same(samplePkg, reloadedPkg);
        Assert.True(reloadedPkg.IsExpanded);
        Assert.False(reloadedPkg.HasUnloadedChildren);
        Assert.Contains(reloadedPkg.Children, f => f.Name == "index.js");
        Assert.Contains(reloadedPkg.Children, f => f.Name == "extra.js");
    }

    [Fact]
    public async Task Reloading_handles_file_replaced_by_directory_with_same_name()
    {
        var itemPath = Path.Combine(_root, "item");
        await File.WriteAllTextAsync(itemPath, "plain file");

        var fs = new FileSystemService();
        var git = new FakeGitService();
        var state = new WorkspaceStateService(git, seedData: null, new BotHarnessService(Path.Combine(_root, "bots")));
        var project = await state.RegisterLocalProjectAsync(_root, activeWorkId: null);
        var inspector = new RightInspectorViewModel(state, git, fs, new DiffService());

        await inspector.LoadProjectAsync(project, forceRefresh: true);
        var initialNode = Assert.Single(inspector.FileTree, n => n.Name == "item");
        Assert.False(initialNode.IsDirectory);

        File.Delete(itemPath);
        Directory.CreateDirectory(itemPath);
        await File.WriteAllTextAsync(Path.Combine(itemPath, "child.txt"), "hello");

        await inspector.RefreshCurrentTargetQuietlyAsync();
        var updatedNode = Assert.Single(inspector.FileTree, n => n.Name == "item");
        Assert.True(updatedNode.IsDirectory);
        Assert.Contains(updatedNode.Children, f => !f.IsDirectory && f.Name == "child.txt");
    }
}
