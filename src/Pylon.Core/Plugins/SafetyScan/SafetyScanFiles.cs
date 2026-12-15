using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Reads scan targets without executing them and without following a link that leaves the root.
/// A file over the size cap is not opened. A file whose name is a credential is not opened either.
/// A file that is not text is opened but not inspected, and the caller is told so.
/// </summary>
public static class SafetyScanFiles
{
    public const int MaxFileBytes = 256 * 1024;

    /// <summary>
    /// Cap for <c>~/.claude.json</c>, the one file that is read by section. Claude keeps its user-scope
    /// MCP servers there next to a lot of unrelated state, so the file is larger than any other target.
    /// </summary>
    public const int MaxClaudeStateBytes = 8 * 1024 * 1024;
    public const int MaxFiles = 400;
    public const int MaxDepth = 6;
    public const int MaxLinkHops = 8;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".txt", ".json", ".jsonc", ".yml", ".yaml", ".toml",
        ".js", ".mjs", ".cjs", ".py", ".sh", ".bash", ".ps1", ".psm1", ".zsh", ".html"
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", "dist", "__pycache__", ".venv", "venv"
    };

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Same rule as <see cref="PathComparison"/>, for the sets that remember what was already read.</summary>
    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsContained(string root, string path)
    {
        var rootFull = Normalize(root);
        var full = Normalize(path);
        if (full.Equals(rootFull, PathComparison))
        {
            return true;
        }

        var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, PathComparison);
    }

    public static bool IsScanTextName(string fileName)
    {
        if (fileName.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("SKILL.md.disabled", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Extensions.Contains(Path.GetExtension(fileName));
    }

    public static bool IsSkippedDirectory(string name) => SkippedDirectories.Contains(name);

    public static bool IsLink(string path)
    {
        try
        {
            // LinkTarget uses lstat. GetAttributes follows the link on Linux, so it is only a fallback.
            if (LinkTarget(path) is not null)
            {
                return true;
            }

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return false;
            }

            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Final target of a link, or null when it cannot be resolved or does not stay inside
    /// <paramref name="boundary"/>. Every folder on the way is checked, not only the last name:
    /// "b -> a/docs" reads as a path inside the boundary, but leaves it when "a" is a link to the outside.
    /// </summary>
    public static string? LinkDestination(string boundary, string linkPath)
    {
        try
        {
            var hops = 0;
            return ResolveInside(Path.GetFullPath(boundary), Path.GetFullPath(linkPath), ref hops);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolveInside(string root, string path, ref int hops)
    {
        if (!IsContained(root, path))
        {
            return null;
        }

        var current = root;
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".")
        {
            return current;
        }

        foreach (var segment in relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, segment);
            var raw = LinkTarget(next);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (IsLink(next))
                {
                    // A reparse point with no readable target. Where it leads is unknown.
                    return null;
                }

                current = next;
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                return null;
            }

            var target = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(current, raw));
            var resolved = ResolveInside(root, target, ref hops);
            if (resolved is null)
            {
                return null;
            }

            current = resolved;
        }

        return current;
    }

    /// <summary>
    /// Opens a regular file that stays inside <paramref name="boundary"/>.
    /// Links that resolve outside are reported and not read. Nothing is executed.
    /// No more than <paramref name="maxBytes"/> and one byte are ever read.
    /// </summary>
    public static SafetyScanOpen OpenInside(string boundary, string lexicalPath, int maxBytes = MaxFileBytes)
    {
        string realPath;
        if (IsLink(lexicalPath))
        {
            var destination = LinkDestination(boundary, lexicalPath);
            if (destination is null || !IsContained(boundary, destination))
            {
                return SafetyScanOpen.Escape();
            }

            realPath = destination;
        }
        else if (!IsContained(boundary, lexicalPath))
        {
            return SafetyScanOpen.Outside();
        }
        else
        {
            realPath = Path.GetFullPath(lexicalPath);
        }

        // The link name and the file it lands on can differ. Either one being a credential name
        // is enough to skip the read.
        if (SafetyScanRules.IsSecretFileName(Path.GetFileName(lexicalPath))
            || SafetyScanRules.IsSecretFileName(Path.GetFileName(realPath)))
        {
            return SafetyScanOpen.SecretName(realPath);
        }

        try
        {
            var info = new FileInfo(realPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.Directory))
            {
                return SafetyScanOpen.Missing();
            }

            if (info.Length > maxBytes)
            {
                return SafetyScanOpen.TooLarge();
            }

            byte[] buffer;
            int read;
            using (var stream = new FileStream(
                info.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.SequentialScan))
            {
                buffer = ReadUpTo(stream, info.Length, maxBytes, out read);
            }

            if (read > maxBytes)
            {
                return SafetyScanOpen.TooLarge();
            }

            var stamp = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant();
            var text = Decode(buffer, read);
            if (text is null)
            {
                // One zero byte added to a skill would otherwise take the whole file out of the report.
                return SafetyScanOpen.NotText(realPath, stamp);
            }

            return SafetyScanOpen.Read(realPath, text, stamp, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SafetyScanOpen.Missing();
        }
    }

    /// <summary>
    /// Reads to the end of the file or to one byte past <paramref name="maxBytes"/>, whichever comes
    /// first. The buffer starts at the size the file had when it was measured and grows only if the
    /// file did, so the larger cap does not cost its full size for a small file.
    /// </summary>
    private static byte[] ReadUpTo(FileStream stream, long expected, int maxBytes, out int count)
    {
        var buffer = new byte[(int)Math.Clamp(expected, 0, maxBytes) + 1];
        count = 0;
        while (true)
        {
            if (count == buffer.Length)
            {
                if (count > maxBytes)
                {
                    return buffer;
                }

                Array.Resize(ref buffer, (int)Math.Min((long)buffer.Length * 2, maxBytes + 1L));
            }

            var got = stream.Read(buffer, count, buffer.Length - count);
            if (got <= 0)
            {
                return buffer;
            }

            count += got;
        }
    }

    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string? LinkTarget(string path)
    {
        var file = new FileInfo(path);
        if (!string.IsNullOrWhiteSpace(file.LinkTarget))
        {
            return file.LinkTarget;
        }

        var directory = new DirectoryInfo(path);
        return string.IsNullOrWhiteSpace(directory.LinkTarget) ? null : directory.LinkTarget;
    }

    /// <summary>
    /// Text of a scan target, or null when it holds a zero character and so cannot be read as text.
    /// The caller reports that file. Windows PowerShell writes UTF-16 with a byte order mark by
    /// default, and half the bytes of such a script are zero, so the mark is read before a zero byte
    /// is taken to mean "not text".
    /// </summary>
    private static string? Decode(byte[] buffer, int count)
    {
        Encoding? wide = null;
        if (count >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            wide = Encoding.Unicode;
        }
        else if (count >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            wide = Encoding.BigEndianUnicode;
        }

        if (wide is not null)
        {
            var decoded = wide.GetString(buffer, 2, count - 2);
            return decoded.Contains('\0') ? null : decoded;
        }

        return ContainsNul(buffer, count) ? null : Encoding.UTF8.GetString(buffer, 0, count);
    }

    private static bool ContainsNul(byte[] buffer, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (buffer[i] == 0)
            {
                return true;
            }
        }

        return false;
    }
}

public enum SafetyScanOpenKind
{
    Read,
    Missing,
    TooLarge,
    Escape,
    Outside,
    SecretName,
    NotText
}

public sealed record SafetyScanOpen(SafetyScanOpenKind Kind, string? RealPath, string? Text, string ContentStamp)
{
    /// <summary>Size of the file as it was read. Zero when it was not read.</summary>
    public int ByteCount { get; init; }

    public static SafetyScanOpen Read(string realPath, string text, string stamp, int byteCount) =>
        new(SafetyScanOpenKind.Read, realPath, text, stamp) { ByteCount = byteCount };

    public static SafetyScanOpen Missing() => new(SafetyScanOpenKind.Missing, null, null, "missing");
    public static SafetyScanOpen TooLarge() => new(SafetyScanOpenKind.TooLarge, null, null, "large");
    public static SafetyScanOpen Escape() => new(SafetyScanOpenKind.Escape, null, null, "escape");
    public static SafetyScanOpen Outside() => new(SafetyScanOpenKind.Outside, null, null, "outside");
    public static SafetyScanOpen SecretName(string realPath) => new(SafetyScanOpenKind.SecretName, realPath, null, "name");
    public static SafetyScanOpen NotText(string realPath, string stamp) => new(SafetyScanOpenKind.NotText, realPath, null, stamp);
}
