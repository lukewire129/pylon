using System.Security.Cryptography;
using System.Text;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Reads scan targets without executing them and without following a link that leaves the root.
/// A file over the size cap is not opened. A file whose name is a credential is not opened either.
/// </summary>
public static class SafetyScanFiles
{
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxFiles = 400;
    public const int MaxDepth = 6;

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
    /// Final target of a link, or null when it cannot be resolved.
    /// The caller decides whether that target is still inside the scan root.
    /// </summary>
    public static string? LinkDestination(string linkPath)
    {
        try
        {
            var current = Path.GetFullPath(linkPath);
            for (var hop = 0; hop < 8; hop++)
            {
                var raw = LinkTarget(current);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return hop == 0 ? null : current;
                }

                current = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current) ?? current, raw));
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a regular file that stays inside <paramref name="boundary"/>.
    /// Links that resolve outside are reported and not read. Nothing is executed.
    /// </summary>
    public static SafetyScanOpen OpenInside(string boundary, string lexicalPath)
    {
        string realPath;
        if (IsLink(lexicalPath))
        {
            var destination = LinkDestination(lexicalPath);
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

            if (info.Length > MaxFileBytes)
            {
                return SafetyScanOpen.TooLarge();
            }

            var buffer = new byte[MaxFileBytes + 1];
            int read;
            using (var stream = new FileStream(
                info.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.SequentialScan))
            {
                read = stream.Read(buffer, 0, buffer.Length);
            }

            if (read > MaxFileBytes)
            {
                return SafetyScanOpen.TooLarge();
            }

            if (ContainsNul(buffer, read))
            {
                return SafetyScanOpen.Missing();
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var stamp = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant();
            return SafetyScanOpen.Read(realPath, text, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SafetyScanOpen.Missing();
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
    SecretName
}

public sealed record SafetyScanOpen(SafetyScanOpenKind Kind, string? RealPath, string? Text, string ContentStamp)
{
    public static SafetyScanOpen Read(string realPath, string text, string stamp) =>
        new(SafetyScanOpenKind.Read, realPath, text, stamp);

    public static SafetyScanOpen Missing() => new(SafetyScanOpenKind.Missing, null, null, "missing");
    public static SafetyScanOpen TooLarge() => new(SafetyScanOpenKind.TooLarge, null, null, "large");
    public static SafetyScanOpen Escape() => new(SafetyScanOpenKind.Escape, null, null, "escape");
    public static SafetyScanOpen Outside() => new(SafetyScanOpenKind.Outside, null, null, "outside");
    public static SafetyScanOpen SecretName(string realPath) => new(SafetyScanOpenKind.SecretName, realPath, null, "name");
}
