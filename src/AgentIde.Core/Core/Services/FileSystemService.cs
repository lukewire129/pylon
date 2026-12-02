using AgentIde.Core.Core.Domain;

namespace AgentIde.Core.Core.Services;

public interface IFileSystemService
{
    Task<IReadOnlyList<FileTreeNode>> LoadFileTreeAsync(
        string worktreeId,
        string rootPath,
        bool isRealPath,
        CancellationToken cancellationToken = default);

    Task<string> ReadFileContentAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default);

    Task WriteFileContentAsync(
        string fullPath,
        string content,
        CancellationToken cancellationToken = default);
}

public sealed class FileSystemService : IFileSystemService
{
    private const int MaxDepth = 4;
    private const int MaxEntriesPerDirectory = 120;
    private const long MaxReadableFileBytes = 512 * 1024;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".idea",
        "bin",
        "obj",
        "node_modules",
        "TestResults"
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
            var nodes = ScanDirectory(rootPath, rootPath, worktreeId, 0, cancellationToken);
            return nodes;
        }, cancellationToken);
    }

    public async Task<string> ReadFileContentAsync(
        FileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        if (node.IsVirtual)
        {
            var entry = DemoFileRepository.FindFile(node.WorktreeId ?? string.Empty, node.RelativePath);
            return entry?.CurrentContent ?? "// 가상 파일을 찾을 수 없습니다.";
        }

        if (!File.Exists(node.FullPath))
        {
            return "// 파일을 찾을 수 없습니다.";
        }

        var fileInfo = new FileInfo(node.FullPath);
        if (fileInfo.Length > MaxReadableFileBytes)
        {
            return $"// 파일 크기가 커서 미리보기를 생략했습니다 ({fileInfo.Length:N0} bytes).";
        }

        return await File.ReadAllTextAsync(node.FullPath, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var result = new List<FileTreeNode>();
        if (depth > MaxDepth || cancellationToken.IsCancellationRequested)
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
                var name = Path.GetFileName(dir);
                if (IgnoredDirectories.Contains(name))
                {
                    continue;
                }

                var relative = Path.GetRelativePath(rootPath, dir).Replace('\\', '/');
                var children = ScanDirectory(rootPath, dir, worktreeId, depth + 1, cancellationToken);
                result.Add(new FileTreeNode
                {
                    Name = name,
                    FullPath = dir,
                    RelativePath = relative,
                    IsDirectory = true,
                    IsVirtual = false,
                    WorktreeId = worktreeId,
                    Children = children
                });
            }

            var files = Directory.GetFiles(currentPath)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxEntriesPerDirectory);

            foreach (var file in files)
            {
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
}
