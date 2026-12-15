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
