using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Pylon.Adapters;

/// <summary>Opens a link clicked in a terminal or chat: web URLs in the browser, file paths with their default app.</summary>
public static class LinkLauncher
{
    // "src/a.cs:12" or "a.cs:12:5" -> "src/a.cs"
    private static readonly Regex LineSuffix = new(@":\d+(?::\d+)?$", RegexOptions.Compiled);

    /// <summary>Resolves a clicked "path[:line[:col]]" to an existing file (not a folder); null for URLs and anything else.</summary>
    public static string? ResolveExistingFile(string? target, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            var path = LineSuffix.Replace(trimmed, string.Empty).Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(baseDirectory))
            {
                path = Path.GetFullPath(Path.Combine(baseDirectory, path));
            }

            return Path.IsPathRooted(path) && File.Exists(path) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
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
        else
        {
            var path = LineSuffix.Replace(trimmed, string.Empty).Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(baseDirectory))
            {
                path = Path.GetFullPath(Path.Combine(baseDirectory, path));
            }

            if (Path.IsPathRooted(path) && (File.Exists(path) || Directory.Exists(path)))
            {
                toOpen = path;
            }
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
}
