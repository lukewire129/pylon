using System.Collections.ObjectModel;
using Pylon.Core.Domain;

namespace Pylon.Core.Services;

public interface IFileSystemService
{
    Task<IReadOnlyList<FileTreeNode>> LoadFileTreeAsync(
        string worktreeId,
        string rootPath,
        bool isRealPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileTreeNode>> LoadDirectoryChildrenAsync(
        string worktreeId,
        string rootPath,
        string directoryPath,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FileTreeNode>>([]);

    Task<string> ReadFileContentAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default);

    async Task<FileReadResult> ReadFileAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        var content = await ReadFileContentAsync(node, cancellationToken);
        return new FileReadResult(content, IsReadOnly: node.IsVirtual);
    }

    Task WriteFileContentAsync(
        string fullPath,
        string content,
        CancellationToken cancellationToken = default);
}

public sealed class FileSystemService : IFileSystemService
{
    private const int MaxDepth = 16;
    private const int MaxEntriesPerDirectory = 1000;
    private const int MaxEntriesPerLazyDirectory = 5000;
    private const int MaxTotalNodes = 10_000;
    private const long MaxReadableFileBytes = 512 * 1024;
    private const int BinaryProbeByteCount = 8192;

    /// <summary>
    /// Directories that are typically very large (build outputs, dependencies, VCS metadata).
    /// Shown in the tree so users can inspect them, but their contents are loaded lazily on expand
    /// instead of eagerly during the initial recursive scan.
    /// </summary>
    private static readonly HashSet<string> LazyDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".idea",
        "bin",
        "obj",
        "node_modules",
        "TestResults",
        "dist",
        ".next",
        "target",
        "__pycache__",
        ".venv"
    };

    public Task<IReadOnlyList<FileTreeNode>> LoadFileTreeAsync(
        string worktreeId,
        string rootPath,
        bool isRealPath,
        CancellationToken cancellationToken = default)
    {
        if (!isRealPath || !Directory.Exists(rootPath))
        {
            var virtualTree = DemoFileRepository.BuildFileTree(worktreeId, rootPath);
            return Task.FromResult(virtualTree);
        }

        return Task.Run<IReadOnlyList<FileTreeNode>>(() =>
        {
            var totalCount = 0;
            var nodes = ScanDirectory(rootPath, rootPath, worktreeId, 0, ref totalCount, cancellationToken);
            return nodes;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<FileTreeNode>> LoadDirectoryChildrenAsync(
        string worktreeId,
        string rootPath,
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return Task.FromResult<IReadOnlyList<FileTreeNode>>([]);
        }

        var effectiveRoot = string.IsNullOrWhiteSpace(rootPath) ? directoryPath : rootPath;
        return Task.Run<IReadOnlyList<FileTreeNode>>(
            () => ScanSingleDirectoryLazy(effectiveRoot, directoryPath, worktreeId, cancellationToken),
            cancellationToken);
    }

    public async Task<string> ReadFileContentAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        var result = await ReadFileAsync(node, cancellationToken);
        return result.Content;
    }

    public async Task<FileReadResult> ReadFileAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        if (node.IsVirtual)
        {
            var entry = DemoFileRepository.FindFile(node.WorktreeId ?? string.Empty, node.RelativePath);
            var content = entry?.CurrentContent ?? "// 가상 파일을 찾을 수 없습니다.";
            return new FileReadResult(content, IsReadOnly: true, ReadOnlyReason: "샘플 파일은 읽기 전용입니다.");
        }

        if (!File.Exists(node.FullPath))
        {
            return new FileReadResult(
                "// 파일을 찾을 수 없습니다.",
                IsReadOnly: true,
                ReadOnlyReason: "파일이 디스크에 존재하지 않습니다.");
        }

        var fileInfo = new FileInfo(node.FullPath);
        if (fileInfo.Length > MaxReadableFileBytes)
        {
            return new FileReadResult(
                $"// 파일 크기가 커서 미리보기를 생략했습니다 ({fileInfo.Length:N0} bytes).",
                IsReadOnly: true,
                ReadOnlyReason: $"512 KB 초과 대용량 파일({fileInfo.Length:N0} bytes)은 원본 보호를 위해 읽기 전용으로 열립니다.");
        }

        if (await ContainsBinaryNullByteAsync(node.FullPath, cancellationToken))
        {
            return new FileReadResult(
                $"// 바이너리 파일은 텍스트 편집기에서 미리보기·편집할 수 없습니다 ({fileInfo.Length:N0} bytes).",
                IsReadOnly: true,
                ReadOnlyReason: "바이너리 파일은 원본 보호를 위해 읽기 전용으로 열립니다.");
        }

        var bytes = await File.ReadAllBytesAsync(node.FullPath, cancellationToken);
        var isHtml = string.Equals(node.Extension, ".html", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(node.Extension, ".htm", StringComparison.OrdinalIgnoreCase);
        var text = Pylon.Core.ViewModels.Features.Workspace.WebBrowserTabViewModel.DecodeTextBytesToString(bytes, isHtmlHint: isHtml);
        return new FileReadResult(text, IsReadOnly: false, ReadOnlyReason: null);
    }

    private static async Task<bool> ContainsBinaryNullByteAsync(string fullPath, CancellationToken cancellationToken)
    {
        var buffer = new byte[BinaryProbeByteCount];
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: BinaryProbeByteCount,
            useAsync: true);
        var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        if (Pylon.Core.ViewModels.Features.Workspace.WebBrowserTabViewModel.HasUtf16OrUtf32Bom(buffer.AsSpan(0, bytesRead)))
        {
            return false;
        }

        for (var i = 0; i < bytesRead; i++)
        {
            if (buffer[i] == 0)
            {
                return true;
            }
        }

        return false;
    }

    public async Task WriteFileContentAsync(
        string fullPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("파일 경로가 비어 있습니다.", nameof(fullPath));
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(fullPath, content ?? string.Empty, cancellationToken);
    }

    private static List<FileTreeNode> ScanDirectory(
        string rootPath,
        string currentPath,
        string worktreeId,
        int depth,
        ref int totalCount,
        CancellationToken cancellationToken)
    {
        var result = new List<FileTreeNode>();
        if (depth > MaxDepth || totalCount >= MaxTotalNodes || cancellationToken.IsCancellationRequested)
        {
            return result;
        }

        try
        {
            var directories = Directory.GetDirectories(currentPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxEntriesPerDirectory);

            foreach (var dir in directories)
            {
                if (totalCount >= MaxTotalNodes || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                // Skip symlinks / junctions to prevent infinite directory cycles.
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var name = Path.GetFileName(dir);
                totalCount++;
                var relative = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');

                var shouldDeferChildren = LazyDirectoryNames.Contains(name) ||
                                          depth >= MaxDepth ||
                                          totalCount >= MaxTotalNodes;
                if (shouldDeferChildren)
                {
                    var hasEntries = HasAnyVisibleChildEntry(dir);
                    var lazyChildren = new ObservableCollection<FileTreeNode>();
                    if (hasEntries)
                    {
                        lazyChildren.Add(FileTreeNode.CreatePlaceholder());
                    }

                    result.Add(new FileTreeNode
                    {
                        Name = name,
                        FullPath = dir,
                        RelativePath = relative,
                        IsDirectory = true,
                        IsVirtual = false,
                        WorktreeId = worktreeId,
                        HasUnloadedChildren = hasEntries,
                        Children = lazyChildren
                    });
                    continue;
                }

                var children = ScanDirectory(rootPath, dir, worktreeId, depth + 1, ref totalCount, cancellationToken);
                result.Add(new FileTreeNode
                {
                    Name = name,
                    FullPath = dir,
                    RelativePath = relative,
                    IsDirectory = true,
                    IsVirtual = false,
                    WorktreeId = worktreeId,
                    Children = new ObservableCollection<FileTreeNode>(children)
                });
            }

            var files = Directory.GetFiles(currentPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxEntriesPerDirectory);

            foreach (var file in files)
            {
                if (totalCount >= MaxTotalNodes || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                totalCount++;
                var name = Path.GetFileName(file);
                var relative = Path.GetRelativePath(rootPath, file).Replace('\\', '/');
                result.Add(new FileTreeNode
                {
                    Name = name,
                    FullPath = file,
                    RelativePath = relative,
                    IsDirectory = false,
                    IsVirtual = false,
                    Extension = Path.GetExtension(file),
                    WorktreeId = worktreeId
                });
            }
        }
        catch
        {
            // Skip unreadable system directories gracefully.
        }

        return result;
    }

    private static List<FileTreeNode> ScanSingleDirectoryLazy(
        string rootPath,
        string directoryPath,
        string worktreeId,
        CancellationToken cancellationToken)
    {
        var result = new List<FileTreeNode>();
        if (cancellationToken.IsCancellationRequested)
        {
            return result;
        }

        try
        {
            var directories = Directory.GetDirectories(directoryPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxEntriesPerLazyDirectory);

            foreach (var dir in directories)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var name = Path.GetFileName(dir);
                var relative = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
                var hasEntries = HasAnyVisibleChildEntry(dir);
                var lazyChildren = new ObservableCollection<FileTreeNode>();
                if (hasEntries)
                {
                    lazyChildren.Add(FileTreeNode.CreatePlaceholder());
                }

                result.Add(new FileTreeNode
                {
                    Name = name,
                    FullPath = dir,
                    RelativePath = relative,
                    IsDirectory = true,
                    IsVirtual = false,
                    WorktreeId = worktreeId,
                    HasUnloadedChildren = hasEntries,
                    Children = lazyChildren
                });
            }

            var files = Directory.GetFiles(directoryPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxEntriesPerLazyDirectory);

            foreach (var file in files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var name = Path.GetFileName(file);
                var relative = Path.GetRelativePath(rootPath, file).Replace('\\', '/');
                result.Add(new FileTreeNode
                {
                    Name = name,
                    FullPath = file,
                    RelativePath = relative,
                    IsDirectory = false,
                    IsVirtual = false,
                    Extension = Path.GetExtension(file),
                    WorktreeId = worktreeId
                });
            }
        }
        catch
        {
            // Skip unreadable system directories gracefully.
        }

        return result;
    }

    private static bool HasAnyVisibleChildEntry(string directoryPath)
    {
        try
        {
            foreach (var _ in Directory.EnumerateFiles(directoryPath))
            {
                return true;
            }

            foreach (var subDir in Directory.EnumerateDirectories(directoryPath))
            {
                if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) == 0)
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
