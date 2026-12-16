using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Pylon.Adapters;

/// <summary>Opens a link clicked in a terminal or chat: web URLs in the browser, file paths with their default app.</summary>
public static class LinkLauncher
{
    // "src/a.cs:12" or "a.cs:12:5" -> "src/a.cs"
    private static readonly Regex LineSuffix = new(@":\d+(?::\d+)?$", RegexOptions.Compiled);

    /// <summary>Resolves a clicked "path[:line[:col]]" or file:// URI to an existing file (not a folder); null for URLs and anything else.</summary>
    public static string? ResolveExistingFile(string? target, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var path = TryResolveLocalPath(target.Trim(), baseDirectory);
        return path is not null && File.Exists(path) ? path : null;
    }

    public static void Open(string? target, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        var trimmed = target.Trim();
        string? toOpen = null;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            toOpen = uri.AbsoluteUri;
        }
        else if (TryResolveLocalPath(trimmed, baseDirectory) is { } path && (File.Exists(path) || Directory.Exists(path)))
        {
            toOpen = path;
        }

        if (toOpen is null)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(toOpen) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinkLauncher] Failed to open '{toOpen}': {ex.Message}");
        }
    }

    private static string? TryResolveLocalPath(string trimmed, string? baseDirectory)
    {
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            var rawPath = trimmed;
            if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) &&
                fileUri.IsFile)
            {
                rawPath = fileUri.LocalPath;
            }

            var path = LineSuffix.Replace(rawPath, string.Empty).Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(baseDirectory))
            {
                path = Path.GetFullPath(Path.Combine(baseDirectory, path));
            }

            return Path.IsPathRooted(path) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
