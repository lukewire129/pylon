using System.IO.Compression;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

public sealed record ScratchExportResult(int ExportedCount, string ZipPath);

public sealed record ScratchImportResult(IReadOnlyList<string> ImportedFolders, IReadOnlyList<string> ExistingFolders)
{
    public int TotalCount => ImportedFolders.Count + ExistingFolders.Count;
}

/// <summary>
/// Exports scratch pads to ZIP archives and imports backed-up pads from ZIP files or folders
/// (single pad folder, scratch root folder, or nested backup folders) into the active scratch root.
/// </summary>
public static class ScratchArchive
{
    private const int MaxDiscoveryDepth = 4;

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ScratchFolder.MemoryDirectoryName,
        ".git",
        "node_modules"
    };

    public static string BuildBackupFileName(string? padDisplayName = null, DateTimeOffset? now = null)
    {
        var stamp = (now ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss");
        if (string.IsNullOrWhiteSpace(padDisplayName))
        {
            return $"pylon-scratch-backup-{stamp}.zip";
        }

        var safeName = SanitizeFileNameSegment(padDisplayName, fallback: "pad", maxLength: 48);
        return $"pylon-scratch-{safeName}-{stamp}.zip";
    }

    /// <summary>Packs all scratch pads directly under <paramref name="scratchRoot"/> into a ZIP file.</summary>
    public static ScratchExportResult ExportAll(string scratchRoot, string zipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);

        var pads = ScratchFolder.Scan(scratchRoot);
        var fullZipPath = Path.GetFullPath(zipPath);
        if (pads.Count == 0)
        {
            return new ScratchExportResult(0, fullZipPath);
        }

        ExportPads(pads, fullZipPath);
        return new ScratchExportResult(pads.Count, fullZipPath);
    }

    /// <summary>Packs a single scratch pad folder into a ZIP file.</summary>
    public static ScratchExportResult ExportPad(string padFolder, string zipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(padFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);

        if (!ScratchFolder.IsScratch(padFolder))
        {
            throw new InvalidOperationException("낙서 폴더(.memory/bot.json)를 찾을 수 없습니다.");
        }

        var fullZipPath = Path.GetFullPath(zipPath);
        ExportPads([Path.GetFullPath(padFolder)], fullZipPath);
        return new ScratchExportResult(1, fullZipPath);
    }

    /// <summary>Imports scratch pads from either a ZIP archive or a folder.</summary>
    public static ScratchImportResult Import(string sourcePath, string scratchRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);

        if (Directory.Exists(sourcePath))
        {
            return ImportFromDirectory(sourcePath, scratchRoot);
        }

        if (File.Exists(sourcePath))
        {
            if (!string.Equals(Path.GetExtension(sourcePath), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("ZIP 압축 파일(.zip) 또는 폴더만 불러올 수 있습니다.");
            }

            return ImportFromZip(sourcePath, scratchRoot);
        }

        throw new FileNotFoundException("불러올 파일이나 폴더를 찾을 수 없습니다.", sourcePath);
    }

    /// <summary>Extracts a ZIP archive safely and imports any scratch pads found inside into <paramref name="scratchRoot"/>.</summary>
    public static ScratchImportResult ImportFromZip(string zipPath, string scratchRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);

        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException("백업 압축 파일을 찾을 수 없습니다.", zipPath);
        }

        var stagingDir = Path.Combine(Path.GetTempPath(), $"pylon-scratch-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            ExtractZipSafely(zipPath, stagingDir);
            return ImportFromDirectoryInternal(stagingDir, scratchRoot, stagingRoot: stagingDir);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    /// <summary>
    /// Imports scratch pads from a folder into <paramref name="scratchRoot"/>.
    /// Accepts a single scratch pad folder, a scratch root folder, or a parent backup folder.
    /// </summary>
    public static ScratchImportResult ImportFromDirectory(string sourceDirectory, string scratchRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);

        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"불러올 폴더를 찾을 수 없습니다: {sourceDirectory}");
        }

        return ImportFromDirectoryInternal(sourceDirectory, scratchRoot, stagingRoot: null);
    }

    /// <summary>Finds scratch pad folders at or beneath <paramref name="sourceDirectory"/> without descending into a pad itself.</summary>
    public static IReadOnlyList<string> DiscoverScratchFolders(string sourceDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            return [];
        }

        var found = new List<string>();
        DiscoverRecursive(Path.GetFullPath(sourceDirectory), depth: 0, found);
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    private static void DiscoverRecursive(string directory, int depth, List<string> found)
    {
        if (ScratchFolder.IsScratch(directory))
        {
            found.Add(directory);
            return;
        }

        if (depth >= MaxDiscoveryDepth)
        {
            return;
        }

        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(directory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        foreach (var subdir in subdirs)
        {
            var name = Path.GetFileName(subdir);
            if (SkippedDirectoryNames.Contains(name))
            {
                continue;
            }

            if (IsSymbolicLinkDirectory(subdir))
            {
                continue;
            }

            DiscoverRecursive(subdir, depth + 1, found);
        }
    }

    private static ScratchImportResult ImportFromDirectoryInternal(string sourceDirectory, string scratchRoot, string? stagingRoot)
    {
        var normalizedRoot = WorkspacePath.Normalize(scratchRoot);
        Directory.CreateDirectory(normalizedRoot);

        var discovered = DiscoverScratchFolders(sourceDirectory);
        if (discovered.Count == 0)
        {
            return new ScratchImportResult([], []);
        }

        var imported = new List<string>();
        var existing = new List<string>();

        foreach (var padDir in discovered)
        {
            var normalizedPad = WorkspacePath.Normalize(padDir);
            if (ScratchFolder.IsDirectlyUnder(normalizedPad, normalizedRoot))
            {
                existing.Add(normalizedPad);
                continue;
            }

            if (IsSameOrAncestor(normalizedPad, normalizedRoot))
            {
                throw new InvalidOperationException("현재 낙서장 폴더를 자기 자신 안으로 불러올 수 없습니다.");
            }

            var baseName = ResolveImportedFolderName(normalizedPad, stagingRoot);
            var destination = AllocateDestinationFolder(normalizedRoot, baseName);

            try
            {
                CopyDirectory(normalizedPad, destination);
                DisableImportedDailyCleanup(destination);
                ScratchFolder.WriteHarness(destination);
                imported.Add(destination);
            }
            catch
            {
                TryDeleteDirectory(destination);
                throw;
            }
        }

        return new ScratchImportResult(imported, existing);
    }

    private static string ResolveImportedFolderName(string padFolder, string? stagingRoot)
    {
        if (stagingRoot is not null && WorkspacePath.IsSame(padFolder, stagingRoot))
        {
            // Archive had .memory/bot.json directly at the ZIP root without an enclosing folder.
            var info = ScratchFolder.ReadInfo(padFolder);
            return PylonPaths.GenerateTimestampFolderName(info?.CreatedAt);
        }

        var rawName = Path.GetFileName(Path.TrimEndingDirectorySeparator(padFolder));
        var sanitized = SanitizeFileNameSegment(rawName, fallback: string.Empty, maxLength: 96);
        return string.IsNullOrWhiteSpace(sanitized)
            ? PylonPaths.GenerateTimestampFolderName(ScratchFolder.ReadInfo(padFolder)?.CreatedAt)
            : sanitized;
    }

    private static string AllocateDestinationFolder(string scratchRoot, string baseName)
    {
        var candidate = Path.Combine(scratchRoot, baseName);
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
        {
            return candidate;
        }

        var importedBase = $"{baseName}-imported";
        candidate = Path.Combine(scratchRoot, importedBase);
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
        {
            return candidate;
        }

        for (var index = 2; ; index++)
        {
            candidate = Path.Combine(scratchRoot, $"{importedBase}-{index}");
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void ExportPads(IReadOnlyList<string> padFolders, string fullZipPath)
    {
        var parentDir = Path.GetDirectoryName(fullZipPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var tempDir = string.IsNullOrEmpty(parentDir) ? Path.GetTempPath() : parentDir;
        var tempZipPath = Path.Combine(tempDir, $".pylon-scratch-export-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var padFolder in padFolders)
                {
                    var fullPad = Path.GetFullPath(padFolder);
                    var rawRootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPad));
                    var rootName = DeduplicateEntryRoot(
                        string.IsNullOrWhiteSpace(rawRootName) ? PylonPaths.GenerateTimestampFolderName() : rawRootName,
                        usedRoots);
                    AddDirectoryToArchive(archive, fullPad, rootName, fullZipPath, tempZipPath);
                }
            }

            File.Move(tempZipPath, fullZipPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempZipPath);
            throw;
        }
    }

    private static string DeduplicateEntryRoot(string baseName, HashSet<string> usedRoots)
    {
        if (usedRoots.Add(baseName))
        {
            return baseName;
        }

        for (var index = 2; ; index++)
        {
            var candidate = $"{baseName}-{index}";
            if (usedRoots.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static void AddDirectoryToArchive(
        ZipArchive archive,
        string sourceRoot,
        string archiveRootName,
        string excludedZipPath,
        string excludedTempPath)
    {
        var queue = new Queue<string>();
        queue.Enqueue(sourceRoot);

        while (queue.Count > 0)
        {
            var currentDir = queue.Dequeue();
            var hasChildren = false;

            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                if (WorkspacePath.IsSame(file, excludedZipPath) || WorkspacePath.IsSame(file, excludedTempPath))
                {
                    continue;
                }

                if (IsSymbolicLinkFile(file))
                {
                    continue;
                }

                hasChildren = true;
                var relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
                archive.CreateEntryFromFile(file, $"{archiveRootName}/{relative}", CompressionLevel.Optimal);
            }

            foreach (var subdir in Directory.EnumerateDirectories(currentDir))
            {
                if (IsSymbolicLinkDirectory(subdir))
                {
                    continue;
                }

                hasChildren = true;
                queue.Enqueue(subdir);
            }

            if (!hasChildren)
            {
                var relDir = WorkspacePath.IsSame(currentDir, sourceRoot)
                    ? string.Empty
                    : Path.GetRelativePath(sourceRoot, currentDir).Replace('\\', '/') + "/";
                archive.CreateEntry($"{archiveRootName}/{relDir}");
            }
        }
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot)
    {
        var fullRoot = Path.GetFullPath(destinationRoot);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var normalizedEntry = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);

            if (string.IsNullOrWhiteSpace(normalizedEntry))
            {
                continue;
            }

            var isDirectoryEntry = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, normalizedEntry));
            if (isDirectoryEntry && WorkspacePath.IsSame(destinationPath, fullRoot))
            {
                continue;
            }

            if (!destinationPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"압축 파일에 허용되지 않는 경로가 포함되어 있습니다: {entry.FullName}");
            }

            if (isDirectoryEntry)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            var entryDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(entryDir))
            {
                Directory.CreateDirectory(entryDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    private static void DisableImportedDailyCleanup(string folder)
    {
        if (ScratchFolder.ReadInfo(folder) is { DailyMemoryCleanup: true } info)
        {
            ScratchFolder.WriteInfo(folder, info with { DailyMemoryCleanup = false });
        }

        DeleteAllCleanupNotesFiles(folder);
    }

    private static void DeleteAllCleanupNotesFiles(string directory)
    {
        if (!Directory.Exists(directory) || IsSymbolicLinkDirectory(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (IsSymbolicLinkFile(file))
            {
                continue;
            }

            if (string.Equals(Path.GetFileName(file), DailyMemoryCleanup.NotesFileName, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort removal of untrusted imported notes.
                }
            }
        }

        foreach (var subdir in Directory.EnumerateDirectories(directory))
        {
            DeleteAllCleanupNotesFiles(subdir);
        }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if (IsSymbolicLinkFile(file))
            {
                continue;
            }

            var targetFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, targetFile, overwrite: true);
        }

        foreach (var subdir in Directory.EnumerateDirectories(sourceDir))
        {
            if (IsSymbolicLinkDirectory(subdir))
            {
                continue;
            }

            var targetSubdir = Path.Combine(destinationDir, Path.GetFileName(subdir));
            CopyDirectory(subdir, targetSubdir);
        }
    }

    private static bool IsSameOrAncestor(string candidateAncestor, string path)
    {
        var normAncestor = WorkspacePath.Normalize(candidateAncestor);
        var normPath = WorkspacePath.Normalize(path);
        if (string.Equals(normAncestor, normPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normAncestor.EndsWith(Path.DirectorySeparatorChar)
            ? normAncestor
            : normAncestor + Path.DirectorySeparatorChar;
        return normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSymbolicLinkDirectory(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSymbolicLinkFile(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeFileNameSegment(string raw, string fallback, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = new List<char>(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (Array.IndexOf(invalid, ch) >= 0 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
            {
                chars.Add('_');
            }
            else
            {
                chars.Add(ch);
            }
        }

        var result = new string(chars.ToArray()).Trim(' ', '.');
        if (result.Length > maxLength)
        {
            result = result[..maxLength].Trim(' ', '.');
        }

        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }
}
