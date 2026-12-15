using System.Text;
using System.Text.Json;
using Pylon.Core.Scratch;

namespace Pylon.Core.Plugins.InstructionHealth;

/// <summary>
/// Reads instruction files inside a registered worktree. Symbolic links are not followed, and the walk
/// does not leave the root. Nothing read here is copied into the plugin summary except derived findings.
/// </summary>
public static class InstructionHealthFiles
{
    public static bool IsLink(FileSystemInfo info)
    {
        // Every link (symbolic link, junction) carries the reparse-point attribute, and a directory listing
        // already holds it. LinkTarget opens a handle for each entry, which made the walk about ten times slower
        // and never changed the answer: an entry with a link target always has the attribute.
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// True only when every segment is a real file or directory inside <paramref name="root"/>.
    /// A symlink anywhere on the way is <see cref="InstructionPathState.Linked"/>, not found.
    /// </summary>
    public static InstructionPathState Lookup(string root, string relativePath)
    {
        if (!IsSafeRelative(relativePath))
        {
            return InstructionPathState.Missing;
        }

        DirectoryInfo current;
        try
        {
            current = new DirectoryInfo(root);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return InstructionPathState.Missing;
        }

        if (!current.Exists || IsLink(current))
        {
            return InstructionPathState.Missing;
        }

        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        for (var i = 0; i < segments.Length; i++)
        {
            FileSystemInfo? next = null;
            try
            {
                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    if (string.Equals(entry.Name, segments[i], comparison))
                    {
                        next = entry;
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return InstructionPathState.Missing;
            }

            if (next is null)
            {
                return InstructionPathState.Missing;
            }

            if (IsLink(next))
            {
                return InstructionPathState.Linked;
            }

            if (i == segments.Length - 1)
            {
                return InstructionPathState.Found;
            }

            if (next is not DirectoryInfo directory)
            {
                return InstructionPathState.Missing;
            }

            current = directory;
        }

        return InstructionPathState.Missing;
    }

    private static bool IsSafeRelative(string relativePath) =>
        relativePath.Length > 0 &&
        !relativePath.Contains('\\') &&
        !relativePath.Contains(':') &&
        !relativePath.StartsWith('/') &&
        !relativePath.Contains("..", StringComparison.Ordinal);
}

public static class InstructionHealthScanner
{
    public const int MaxDepth = 10;
    public const int MaxDirectories = 4_000;
    private const int MaxPackageBytes = 512 * 1024;
    private const int MaxSolutionMatches = 40;

    private static readonly EnumerationOptions EnumOptions = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false
    };

    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", "build", ".vs", "packages", ".pylon",
        "plugin-data", ".next", "coverage", "TestResults", "artifacts", ".idea", ".venv",
        "venv", "__pycache__", ".wt", ".svn", ".hg", "target", "out", ".gradle", ".cache"
    };

    /// <summary>
    /// Always runs on the thread pool. The directory walk is synchronous, so without the hop it would run on
    /// the caller's thread (the UI thread at startup and when the card opens) until the first git call.
    /// </summary>
    public static Task<IReadOnlyList<InstructionHealthTree>> ScanAsync(
        IReadOnlyList<InstructionHealthRoot> roots,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanRootsAsync(roots, cancellationToken), cancellationToken);

    private static async Task<IReadOnlyList<InstructionHealthTree>> ScanRootsAsync(
        IReadOnlyList<InstructionHealthRoot> roots,
        CancellationToken cancellationToken)
    {
        var trees = new List<InstructionHealthTree>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root.RootPath) || string.IsNullOrWhiteSpace(root.ProjectId))
            {
                continue;
            }

            try
            {
                var tree = await ScanRootAsync(root, cancellationToken).ConfigureAwait(false);
                if (tree is not null)
                {
                    trees.Add(tree);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // This root is skipped. The card keeps whatever was published last time if every root fails.
            }
        }

        return trees;
    }

    private static async Task<InstructionHealthTree?> ScanRootAsync(InstructionHealthRoot root, CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(root.RootPath);
        if (!directory.Exists || InstructionHealthFiles.IsLink(directory))
        {
            return null;
        }

        // A scratch pad's CLAUDE.md and AGENTS.md belong to Pylon: both are rewritten from one template every
        // time the pad is opened. Reporting them (two identical files) or offering to fix them would be undone.
        if (ScratchFolder.IsScratch(directory.FullName))
        {
            return null;
        }

        var truncated = false;
        var visited = 0;
        var found = new List<(string FullPath, string RelativePath, string Name)>();
        Walk(directory, "", 0, found, ref visited, ref truncated, cancellationToken);
        found.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.Ordinal));
        if (found.Count > InstructionHealthRules.MaxFilesPerTree)
        {
            truncated = true;
            found = found.Take(InstructionHealthRules.MaxFilesPerTree).ToList();
        }

        var hasSolution = HasSolution(directory);
        var headAt = await InstructionHealthGit.HeadAtAsync(directory.FullName, cancellationToken).ConfigureAwait(false);
        var sources = new List<InstructionHealthSource>();
        foreach (var file in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = await ReadSourceAsync(directory.FullName, file.FullPath, file.RelativePath, file.Name, headAt, cancellationToken)
                .ConfigureAwait(false);
            if (source is not null)
            {
                sources.Add(source);
            }
        }

        var analysis = InstructionHealthRules.Analyze(sources, hasSolution, (instruction, mention) => LookupMention(directory.FullName, instruction, mention));
        return new InstructionHealthTree(
            root.ProjectId,
            InstructionHealthRules.DisplayName(root.ProjectName),
            directory.FullName,
            root.WorktreeId,
            truncated || analysis.Truncated,
            analysis.Files,
            analysis.Findings);
    }

    private static InstructionPathState LookupMention(string root, string instructionRelative, string mention)
    {
        var atRoot = InstructionHealthFiles.Lookup(root, mention);
        if (atRoot == InstructionPathState.Found)
        {
            return InstructionPathState.Found;
        }

        var parent = ParentRelative(instructionRelative);
        var beside = string.IsNullOrEmpty(parent) ? mention : parent + "/" + mention;
        if (beside.Contains("..", StringComparison.Ordinal) || beside.Length > InstructionHealthRules.MaxRelativeChars)
        {
            return atRoot;
        }

        var atFile = InstructionHealthFiles.Lookup(root, beside);
        if (atFile == InstructionPathState.Found)
        {
            return InstructionPathState.Found;
        }

        if (atRoot == InstructionPathState.Linked || atFile == InstructionPathState.Linked)
        {
            return InstructionPathState.Linked;
        }

        return InstructionPathState.Missing;
    }

    private static string ParentRelative(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash <= 0 ? "" : relativePath[..slash];
    }

    private static void Walk(
        DirectoryInfo directory,
        string relativeDir,
        int depth,
        List<(string FullPath, string RelativePath, string Name)> found,
        ref int visited,
        ref bool truncated,
        CancellationToken cancellationToken)
    {
        visited++;
        if (visited > MaxDirectories)
        {
            truncated = true;
            return;
        }

        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = directory.EnumerateFileSystemInfos("*", EnumOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (InstructionHealthFiles.IsLink(entry))
            {
                continue;
            }

            if (entry is FileInfo file)
            {
                var canonical = InstructionHealthRules.CanonicalFileName(file.Name);
                if (canonical is null)
                {
                    continue;
                }

                var relative = relativeDir.Length == 0 ? file.Name : relativeDir + "/" + file.Name;
                if (relative.Length > InstructionHealthRules.MaxRelativeChars)
                {
                    truncated = true;
                    continue;
                }

                found.Add((file.FullName, relative, canonical));
            }
            else if (entry is DirectoryInfo sub && depth < MaxDepth && !SkipDirectories.Contains(sub.Name))
            {
                var relative = relativeDir.Length == 0 ? sub.Name : relativeDir + "/" + sub.Name;
                Walk(sub, relative, depth + 1, found, ref visited, ref truncated, cancellationToken);
            }
        }
    }

    private static async Task<InstructionHealthSource?> ReadSourceAsync(
        string root,
        string fullPath,
        string relativePath,
        string name,
        DateTimeOffset? headAt,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists || InstructionHealthFiles.IsLink(info))
        {
            return null;
        }

        var length = info.Length;
        var truncatedRead = length > InstructionHealthRules.MaxReadBytes;
        var toRead = (int)Math.Min(length, InstructionHealthRules.MaxReadBytes);
        byte[] buffer;
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            buffer = new byte[toRead];
            var offset = 0;
            while (offset < toRead)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, toRead - offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            if (offset < buffer.Length)
            {
                buffer = buffer[..offset];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var binary = buffer.AsSpan().IndexOf((byte)0) >= 0;
        var text = binary ? "" : Encoding.UTF8.GetString(buffer);
        var fileAt = await InstructionHealthGit.FileAtAsync(root, relativePath, cancellationToken).ConfigureAwait(false);
        if (fileAt is null && headAt is not null)
        {
            fileAt = Mtime(info);
        }

        return new InstructionHealthSource(
            relativePath,
            name,
            text,
            length,
            truncatedRead,
            binary,
            fileAt,
            headAt,
            ScriptsFor(root, relativePath));
    }

    private static DateTimeOffset? Mtime(FileInfo info)
    {
        try
        {
            var mtime = info.LastWriteTimeUtc;
            if (mtime.Year < 2000 || mtime > DateTime.UtcNow.AddDays(1))
            {
                return null;
            }

            return new DateTimeOffset(DateTime.SpecifyKind(mtime, DateTimeKind.Utc));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static InstructionScriptInfo ScriptsFor(string root, string relativePath)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var found = false;
        var unreadable = false;
        var relativeDir = Path.GetDirectoryName(relativePath.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        var dir = string.IsNullOrEmpty(relativeDir) ? root : Path.Combine(root, relativeDir);
        while (!string.IsNullOrEmpty(dir))
        {
            var packagePath = Path.Combine(dir, "package.json");
            if (File.Exists(packagePath))
            {
                var read = ReadScriptNames(packagePath);
                if (read is null)
                {
                    unreadable = true;
                }
                else
                {
                    found = true;
                    foreach (var name in read)
                    {
                        names.Add(name);
                    }
                }
            }

            if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                break;
            }

            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.Ordinal))
            {
                break;
            }

            dir = parent;
        }

        return new InstructionScriptInfo(found, unreadable, names);
    }

    /// <summary>Script names only. Values can hold secrets and are never kept.</summary>
    private static IReadOnlySet<string>? ReadScriptNames(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || InstructionHealthFiles.IsLink(info) || info.Length > MaxPackageBytes)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object)
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in scripts.EnumerateObject())
            {
                if (property.Name.Length is > 0 and <= 80)
                {
                    names.Add(property.Name);
                }
            }

            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool HasSolution(DirectoryInfo root)
    {
        if (ContainsProject(root))
        {
            return true;
        }

        var examined = 0;
        try
        {
            foreach (var sub in root.EnumerateDirectories("*", EnumOptions))
            {
                if (InstructionHealthFiles.IsLink(sub) || SkipDirectories.Contains(sub.Name))
                {
                    continue;
                }

                if (ContainsProject(sub))
                {
                    return true;
                }

                examined++;
                if (examined >= MaxSolutionMatches)
                {
                    // Stopped before the whole tree was seen, so don't warn that no project exists.
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private static bool ContainsProject(DirectoryInfo directory)
    {
        try
        {
            foreach (var file in directory.EnumerateFiles("*", EnumOptions))
            {
                if (InstructionHealthFiles.IsLink(file))
                {
                    continue;
                }

                var ext = file.Extension;
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }
}
