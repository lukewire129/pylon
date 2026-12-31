using System.Diagnostics;
using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Inspector;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;
using Pylon.Core.ViewModels.Shell;

namespace Pylon.Tests;

public sealed class WorkspaceFileWatcherTests
{
    [Fact]
    public async Task WorkspaceFileWatcher_DetectsWorktreeEdits_AndIgnoresGitHeadAndNoisyDirectories()
    {
        var tempDir = CreateTempDirectory("pylon-wf-noise");
        try
        {
            var gitDir = Path.Combine(tempDir, ".git");
            var nodeModulesDir = Path.Combine(tempDir, "node_modules", "pkg");
            var binDir = Path.Combine(tempDir, "bin", "Debug");
            var srcDir = Path.Combine(tempDir, "src");
            Directory.CreateDirectory(gitDir);
            Directory.CreateDirectory(nodeModulesDir);
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/main\n", Encoding.UTF8);

            var events = new List<string>();
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var watcher = new WorkspaceFileWatcherService(debounceMs: 60);
            watcher.FilesChanged += (_, path) =>
            {
                lock (events)
                {
                    events.Add(path);
                }

                tcs.TrySetResult(path);
            };

            watcher.Watch(tempDir);
            Assert.Equal(Path.GetFullPath(tempDir), watcher.WatchedPath);

            // Writes inside .git/HEAD, node_modules, bin, and temp lock files must NOT trigger FilesChanged
            File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/feature\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(nodeModulesDir, "index.js"), "module.exports = 1;\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(binDir, "app.dll"), "binary", Encoding.UTF8);
            File.WriteAllText(Path.Combine(srcDir, "draft.tmp"), "temp", Encoding.UTF8);

            await Task.Delay(220);
            lock (events)
            {
                Assert.Empty(events);
            }

            // A real source file edit MUST trigger FilesChanged
            File.WriteAllText(Path.Combine(srcDir, "App.cs"), "public class App {}\n", Encoding.UTF8);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            Assert.Same(tcs.Task, completed);
            Assert.Equal(Path.GetFullPath(tempDir), await tcs.Task);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task WorkspaceFileWatcher_DetectsGitIndexAtomicRename()
    {
        var tempDir = CreateTempDirectory("pylon-wf-index");
        try
        {
            var gitDir = Path.Combine(tempDir, ".git");
            Directory.CreateDirectory(gitDir);
            File.WriteAllText(Path.Combine(gitDir, "index"), "v1", Encoding.UTF8);

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new WorkspaceFileWatcherService(debounceMs: 60);
            watcher.FilesChanged += (_, path) => tcs.TrySetResult(path);
            watcher.Watch(tempDir);

            // Simulate git atomic index update: index.lock -> index
            var lockPath = Path.Combine(gitDir, "index.lock");
            var indexPath = Path.Combine(gitDir, "index");
            File.WriteAllText(lockPath, "v2", Encoding.UTF8);
            File.Move(lockPath, indexPath, overwrite: true);

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            Assert.Same(tcs.Task, completed);
            Assert.Equal(Path.GetFullPath(tempDir), await tcs.Task);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task WorkspaceFileWatcher_SwitchesWatchedTarget_AndStopsWatchingPreviousPath()
    {
        var dirA = CreateTempDirectory("pylon-wf-a");
        var dirB = CreateTempDirectory("pylon-wf-b");
        try
        {
            var observed = new List<string>();
            var tcsB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var watcher = new WorkspaceFileWatcherService(debounceMs: 60);
            watcher.FilesChanged += (_, path) =>
            {
                lock (observed)
                {
                    observed.Add(path);
                }

                if (string.Equals(path, Path.GetFullPath(dirB), StringComparison.OrdinalIgnoreCase))
                {
                    tcsB.TrySetResult(path);
                }
            };

            watcher.Watch(dirA);
            watcher.Watch(dirB);
            Assert.Equal(Path.GetFullPath(dirB), watcher.WatchedPath);

            // Editing dirA after switching to dirB should not fire
            File.WriteAllText(Path.Combine(dirA, "a.txt"), "changed", Encoding.UTF8);
            await Task.Delay(220);
            lock (observed)
            {
                Assert.Empty(observed);
            }

            // Editing dirB should fire
            File.WriteAllText(Path.Combine(dirB, "b.txt"), "changed", Encoding.UTF8);
            var completed = await Task.WhenAny(tcsB.Task, Task.Delay(3000));
            Assert.Same(tcsB.Task, completed);

            // Stopping watcher clears WatchedPath
            watcher.Watch(null);
            Assert.Null(watcher.WatchedPath);
        }
        finally
        {
            TryDeleteDirectory(dirA);
            TryDeleteDirectory(dirB);
        }
    }

    [Fact]
    public async Task MainShell_WatchesFocusedTarget_AndLiveReloadsInspectorAndOpenGitDiffTab()
    {
        var tempRepo = CreateTempDirectory("pylon-wf-shell");
        try
        {
            InitGitRepo(tempRepo);
            var trackedFile = Path.Combine(tempRepo, "hello.txt");
            File.WriteAllText(trackedFile, "line1\nline2\n", Encoding.UTF8);
            RunGit(tempRepo, "add hello.txt");
            RunGit(tempRepo, "commit -m \"initial\"");

            // Make an initial edit so hello.txt appears in ChangedFiles
            File.WriteAllText(trackedFile, "line1\nline2-v1\n", Encoding.UTF8);

            var gitService = new GitService();
            var fileSystem = new FileSystemService();
            var diffService = new DiffService();
            var markdownService = new MarkdownRenderService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create());
            var proj = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt-watch", "main", Path: tempRepo));

            var fakeWatcher = new FakeWorkspaceFileWatcherService();
            var dispatcher = new ImmediateUiDispatcher();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, markdownService, new FakeLocalApiInfo());
            var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
            var shell = new MainShellViewModel(
                state,
                new FakeLocalApiInfo(),
                dispatcher,
                sidebar,
                workspace,
                inspector,
                fileSystem: fileSystem,
                gitService: gitService,
                workspaceFileWatcher: fakeWatcher,
                diffService: diffService);

            try
            {
                await inspector.LoadWorktreeAsync(wt, forceRefresh: true);
                Assert.Equal(Path.GetFullPath(tempRepo), fakeWatcher.WatchedPath);

                var initialChange = Assert.Single(inspector.ChangedFiles, c => c.RelativePath == "hello.txt");
                await inspector.OpenChangedFileAsync(initialChange);

                var diffTabs = workspace.GetOpenLiveDiffTabs(tempRepo);
                var diffTab = Assert.Single(diffTabs);
                diffTab.IsSideBySide = true;
                Assert.Contains(diffTab.Document.UnifiedLines, l => l.Text.Contains("line2-v1", StringComparison.Ordinal));

                // External modification: update hello.txt and add a new untracked file
                File.WriteAllText(trackedFile, "line1\nline2-v2\nline3-added\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(tempRepo, "added.txt"), "brand new\n", Encoding.UTF8);

                fakeWatcher.EmitChanged(tempRepo);

                // Wait for async refresh + diff tab reload
                await WaitUntilAsync(() =>
                    inspector.FileTree.Any(n => n.Name == "added.txt") &&
                    inspector.ChangedFiles.Any(c => c.RelativePath == "added.txt") &&
                    diffTab.Document.UnifiedLines.Any(l => l.Text.Contains("line3-added", StringComparison.Ordinal)));

                Assert.True(diffTab.IsSideBySide);
                Assert.Contains(inspector.FileTree, n => n.Name == "added.txt");
                Assert.Contains(inspector.ChangedFiles, c => c.RelativePath == "added.txt");
                Assert.Contains(diffTab.Document.UnifiedLines, l => l.Text.Contains("line2-v2", StringComparison.Ordinal));
                Assert.Contains(diffTab.Document.UnifiedLines, l => l.Text.Contains("line3-added", StringComparison.Ordinal));

                // Revert hello.txt externally -> open diff tab reflects "변경 없음"
                File.WriteAllText(trackedFile, "line1\nline2\n", Encoding.UTF8);
                fakeWatcher.EmitChanged(tempRepo);

                await WaitUntilAsync(() =>
                    !inspector.ChangedFiles.Any(c => c.RelativePath == "hello.txt") &&
                    diffTab.Document.StatusLabel == "변경 없음");

                Assert.Equal(0, diffTab.Document.Additions);
                Assert.Equal(0, diffTab.Document.Deletions);
            }
            finally
            {
                shell.Shutdown();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRepo);
        }
    }

    [Fact]
    public async Task MainShell_LiveReloadsOpenCodeAndMarkdownTabs_AndSkipsDirtyTabs()
    {
        var tempRepo = CreateTempDirectory("pylon-wf-files");
        try
        {
            InitGitRepo(tempRepo);
            var codeFile = Path.Combine(tempRepo, "app.cs");
            var mdFile = Path.Combine(tempRepo, "notes.md");
            var dirtyFile = Path.Combine(tempRepo, "dirty.txt");
            File.WriteAllText(codeFile, "class V1 {}", Encoding.UTF8);
            File.WriteAllText(mdFile, "# Title V1", Encoding.UTF8);
            File.WriteAllText(dirtyFile, "original", Encoding.UTF8);
            RunGit(tempRepo, "add .");
            RunGit(tempRepo, "commit -m \"initial\"");

            var gitService = new GitService();
            var fileSystem = new FileSystemService();
            var diffService = new DiffService();
            var markdownService = new MarkdownRenderService();
            var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create());
            var proj = state.GetAllProjects().First();
            var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt-files", "main", Path: tempRepo));

            var fakeWatcher = new FakeWorkspaceFileWatcherService();
            var dispatcher = new ImmediateUiDispatcher();
            var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
            var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, markdownService, new FakeLocalApiInfo());
            var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
            var shell = new MainShellViewModel(
                state,
                new FakeLocalApiInfo(),
                dispatcher,
                sidebar,
                workspace,
                inspector,
                fileSystem: fileSystem,
                gitService: gitService,
                workspaceFileWatcher: fakeWatcher,
                diffService: diffService);

            try
            {
                await inspector.LoadWorktreeAsync(wt, forceRefresh: true);

                var codeNode = Assert.Single(inspector.FileTree, n => n.Name == "app.cs");
                var mdNode = Assert.Single(inspector.FileTree, n => n.Name == "notes.md");
                var dirtyNode = Assert.Single(inspector.FileTree, n => n.Name == "dirty.txt");

                await inspector.OpenFileNodeAsync(codeNode);
                var mdRead = await fileSystem.ReadFileAsync(mdNode);
                workspace.OpenOrFocusDocument(mdNode, mdRead.Content, proj.Id, proj.Name, mdRead.IsReadOnly, mdRead.ReadOnlyReason, openInSplit: true);
                var dirtyRead = await fileSystem.ReadFileAsync(dirtyNode);
                workspace.OpenOrFocusDocument(dirtyNode, dirtyRead.Content, proj.Id, proj.Name, dirtyRead.IsReadOnly, dirtyRead.ReadOnlyReason, openInSplit: true);

                var openTabs = workspace.GetOpenFileTabs(tempRepo);
                var codeTab = Assert.Single(openTabs.OfType<CodeViewerTabViewModel>(), t => t.FilePath == codeFile);
                var mdTab = Assert.Single(openTabs.OfType<MarkdownViewerTabViewModel>(), t => t.FilePath == mdFile);
                var dirtyTab = Assert.Single(openTabs.OfType<CodeViewerTabViewModel>(), t => t.FilePath == dirtyFile);

                Assert.Equal("class V1 {}", codeTab.Content);
                Assert.Equal("# Title V1", mdTab.MarkdownContent);
                Assert.Contains("Title V1", mdTab.RenderedBodyHtml, StringComparison.Ordinal);

                // User edits dirty.txt without saving
                dirtyTab.Content = "unsaved local edit";
                Assert.True(dirtyTab.IsDirty);

                // External process modifies all three files
                File.WriteAllText(codeFile, "class V2 { int X; }", Encoding.UTF8);
                File.WriteAllText(mdFile, "# Title V2\n\nUpdated body", Encoding.UTF8);
                File.WriteAllText(dirtyFile, "external overwrite", Encoding.UTF8);

                fakeWatcher.EmitChanged(tempRepo);

                await WaitUntilAsync(() =>
                    codeTab.Content == "class V2 { int X; }" &&
                    mdTab.MarkdownContent == "# Title V2\n\nUpdated body" &&
                    mdTab.RenderedBodyHtml.Contains("Title V2", StringComparison.Ordinal));

                Assert.False(codeTab.IsDirty);
                Assert.False(mdTab.IsDirty);
                Assert.Contains("Title V2", mdTab.RenderedBodyHtml, StringComparison.Ordinal);
                Assert.Contains("Updated body", mdTab.RenderedBodyHtml, StringComparison.Ordinal);

                // Unsaved local edits must be preserved
                Assert.True(dirtyTab.IsDirty);
                Assert.Equal("unsaved local edit", dirtyTab.Content);
            }
            finally
            {
                shell.Shutdown();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRepo);
        }
    }

    [Fact]
    public async Task MainShell_WebViewTabs_IgnoreUnrelatedFolderChanges_AndPromptBannerInsteadOfAutoReload()
    {
        var tempRepo = CreateTempDirectory("pylon-wf-webview");
        try
        {
            InitGitRepo(tempRepo);
                var pdfFile = Path.Combine(tempRepo, "guide.pdf");
                var htmlFile = Path.Combine(tempRepo, "preview.html");
                var cssFile = Path.Combine(tempRepo, "styles.css");
                var otherFile = Path.Combine(tempRepo, "other.txt");
                File.WriteAllText(pdfFile, "%PDF-1.4 v1", Encoding.UTF8);
                File.WriteAllText(htmlFile, "<h1>v1</h1>", Encoding.UTF8);
                File.WriteAllText(cssFile, "body { color: black; }", Encoding.UTF8);
                File.WriteAllText(otherFile, "hello", Encoding.UTF8);
                RunGit(tempRepo, "add .");
                RunGit(tempRepo, "commit -m \"initial\"");

                var gitService = new GitService();
                var fileSystem = new FileSystemService();
                var diffService = new DiffService();
                var markdownService = new MarkdownRenderService();
                var state = new WorkspaceStateService(gitService, SampleWorkspaceSeed.Create());
                var proj = state.GetAllProjects().First();
                var wt = state.AddWorktree(new WorktreeCreateRequest(proj.Id, "wt-webview", "main", Path: tempRepo));

                var fakeWatcher = new FakeWorkspaceFileWatcherService();
                var dispatcher = new ImmediateUiDispatcher();
                var sidebar = new LeftSidebarViewModel(state, new FakeFolderPickerService());
                var workspace = new WorkspaceTabsViewModel(new FakePowerShellSessionFactory(), dispatcher, markdownService, new FakeLocalApiInfo());
                var inspector = new RightInspectorViewModel(state, gitService, fileSystem, diffService);
                var shell = new MainShellViewModel(
                    state,
                    new FakeLocalApiInfo(),
                    dispatcher,
                    sidebar,
                    workspace,
                    inspector,
                    fileSystem: fileSystem,
                    gitService: gitService,
                    workspaceFileWatcher: fakeWatcher,
                    diffService: diffService);

                try
                {
                    await inspector.LoadWorktreeAsync(wt, forceRefresh: true);

                    var pdfNode = Assert.Single(inspector.FileTree, n => n.Name == "guide.pdf");
                    var htmlNode = Assert.Single(inspector.FileTree, n => n.Name == "preview.html");

                    await inspector.OpenFileNodeAsync(pdfNode);
                    var htmlRead = await fileSystem.ReadFileAsync(htmlNode);
                    workspace.OpenOrFocusDocument(htmlNode, htmlRead.Content, proj.Id, proj.Name, htmlRead.IsReadOnly, htmlRead.ReadOnlyReason, openInSplit: true);

                    var openTabs = workspace.GetOpenFileTabs(tempRepo).OfType<WebBrowserTabViewModel>().ToList();
                    var pdfTab = Assert.Single(openTabs, t => t.FilePath == pdfFile);
                    var htmlTab = Assert.Single(openTabs, t => t.FilePath == htmlFile);

                    Assert.False(pdfTab.SupportsAutoReload);
                    Assert.False(pdfTab.IsAutoReloadEnabled);
                    Assert.True(htmlTab.SupportsAutoReload);
                    Assert.True(htmlTab.IsAutoReloadEnabled);

                    var pdfReloadCount = 0;
                    var htmlReloadCount = 0;
                    var htmlSourcePreviewCount = 0;
                    pdfTab.ReloadRequested += (_, _) => pdfReloadCount++;
                    htmlTab.ReloadRequested += (_, _) => htmlReloadCount++;
                    htmlTab.SourcePreviewUpdated += (_, _) => htmlSourcePreviewCount++;

                    // 1) Unrelated file in the same folder changes -> neither PDF nor HTML should reload or show a banner.
                    File.WriteAllText(otherFile, "hello updated by agent", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);

                    await WaitUntilAsync(() => inspector.ChangedFiles.Any(c => c.RelativePath == "other.txt"));
                    Assert.False(pdfTab.HasExternalUpdate);
                    Assert.False(htmlTab.HasExternalUpdate);
                    Assert.Equal(0, pdfReloadCount);
                    Assert.Equal(0, htmlReloadCount);

                    // 2) HTML auto-reloads cleanly by default (no banner, no duplicate SourcePreviewUpdated),
                    //    while PDF shows the manual banner without auto-reloading.
                    File.WriteAllText(pdfFile, "%PDF-1.4 v2-longer-content", Encoding.UTF8);
                    File.WriteAllText(htmlFile, "<h1>v2 updated</h1>", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);

                    await WaitUntilAsync(() => pdfTab.HasExternalUpdate && htmlReloadCount == 1);
                    Assert.Equal(0, pdfReloadCount);
                    Assert.False(htmlTab.HasExternalUpdate);
                    Assert.Equal("<h1>v2 updated</h1>", htmlTab.SourceContent);
                    Assert.Contains("자동 갱신", htmlTab.SaveStatusMessage, StringComparison.Ordinal);
                    Assert.Equal(0, htmlSourcePreviewCount);

                    // 3) Sibling CSS asset changes also auto-reload the HTML viewer.
                    File.WriteAllText(cssFile, "body { color: rebeccapurple; font-size: 16px; }", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);

                    await WaitUntilAsync(() => htmlReloadCount == 2);
                    Assert.False(htmlTab.HasExternalUpdate);

                    // 4) Pausing auto-reload on HTML switches it to manual banner mode; re-enabling applies pending reload.
                    htmlTab.ToggleAutoReloadCommand.Execute(null);
                    Assert.False(htmlTab.IsAutoReloadEnabled);

                    File.WriteAllText(htmlFile, "<h1>v3 paused</h1>", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);

                    await WaitUntilAsync(() => htmlTab.HasExternalUpdate);
                    Assert.Equal(2, htmlReloadCount);
                    Assert.Equal("<h1>v2 updated</h1>", htmlTab.SourceContent);

                    htmlTab.ToggleAutoReloadCommand.Execute(null);
                    Assert.True(htmlTab.IsAutoReloadEnabled);
                    await WaitUntilAsync(() => htmlReloadCount == 3 && !htmlTab.HasExternalUpdate);
                    Assert.Equal("<h1>v3 paused</h1>", htmlTab.SourceContent);

                    // 5) Unsaved local edits (IsDirty) are protected even while auto-reload is ON.
                    htmlTab.SourceContent = "<h1>unsaved local edit</h1>";
                    Assert.True(htmlTab.IsDirty);

                    File.WriteAllText(htmlFile, "<h1>v4 external while dirty</h1>", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);

                    await WaitUntilAsync(() => htmlTab.HasExternalUpdate);
                    Assert.Equal(3, htmlReloadCount);
                    Assert.Equal("<h1>unsaved local edit</h1>", htmlTab.SourceContent);

                    // 6) Dismissing PDF banner hides it until the PDF changes again, and manual reload works.
                    pdfTab.DismissExternalUpdateCommand.Execute(null);
                    Assert.False(pdfTab.HasExternalUpdate);

                    File.WriteAllText(otherFile, "another unrelated change", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);
                    await Task.Delay(120);
                    Assert.False(pdfTab.HasExternalUpdate);
                    Assert.Equal(0, pdfReloadCount);

                    File.WriteAllText(pdfFile, "%PDF-1.4 v3-even-longer-content", Encoding.UTF8);
                    fakeWatcher.EmitChanged(tempRepo);
                    await WaitUntilAsync(() => pdfTab.HasExternalUpdate);

                    await pdfTab.ApplyExternalReloadCommand.ExecuteAsync(null);
                    Assert.False(pdfTab.HasExternalUpdate);
                    Assert.Equal(1, pdfReloadCount);
                }
                finally
                {
                    shell.Shutdown();
                }
        }
        finally
        {
            TryDeleteDirectory(tempRepo);
        }
    }

    [Fact]
    public void Markdown_setBodyHtml_preserves_window_scroll_coordinates()
    {
        var renderer = new MarkdownRenderService();
        var html = renderer.RenderToOfflineHtml("# Hello", "doc.md", AppThemeMode.Dark);

        Assert.Contains("window.scrollX", html, StringComparison.Ordinal);
        Assert.Contains("window.scrollY", html, StringComparison.Ordinal);
        Assert.Contains("window.scrollTo", html, StringComparison.Ordinal);
    }

    private sealed class FakeWorkspaceFileWatcherService : IWorkspaceFileWatcherService
    {
        public event EventHandler<string>? FilesChanged;
        public string? WatchedPath { get; private set; }

        public void Watch(string? directoryPath)
        {
            WatchedPath = string.IsNullOrWhiteSpace(directoryPath)
                ? null
                : Path.GetFullPath(directoryPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public void EmitChanged(string directoryPath)
        {
            var normalized = Path.GetFullPath(directoryPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            FilesChanged?.Invoke(this, normalized);
        }

        public void Dispose()
        {
            WatchedPath = null;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(30);
        }

        Assert.True(predicate(), $"Condition was not satisfied within {timeoutMs}ms.");
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void InitGitRepo(string path)
    {
        RunGit(path, "init");
        RunGit(path, "config user.email test@pylon.local");
        RunGit(path, "config user.name PylonTest");
    }

    private static void RunGit(string workingDirectory, string args)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(10000);
        Assert.True(process.ExitCode == 0, $"git {args} failed ({process.ExitCode}): {stderr}");
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race.
        }
    }
}
