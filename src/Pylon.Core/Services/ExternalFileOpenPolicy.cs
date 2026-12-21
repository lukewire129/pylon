namespace Pylon.Core.Services;

public enum FileOpenAction
{
    OpenInPylon,
    OpenWithDefaultApp,
    ConfirmExecutableLaunch
}

/// <summary>
/// Decides whether a local file should open inside Pylon, launch directly in the PC's default app
/// (for non-viewable office/document/media formats), or ask the user before executing (.exe, .msi, etc.).
/// Script/text files such as .bat, .cmd, .ps1 stay in <see cref="FileOpenAction.OpenInPylon"/> so they
/// open safely in the code editor on normal open.
/// </summary>
public static class ExternalFileOpenPolicy
{
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe",
        ".msi",
        ".com",
        ".scr",
        ".msp",
        ".cpl",
        ".lnk",
        ".appx",
        ".msix"
    };

    private static readonly HashSet<string> ShellExecutableScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat",
        ".cmd",
        ".ps1",
        ".vbs",
        ".vbe",
        ".wsf",
        ".wsh",
        ".jse",
        ".reg"
    };

    private static readonly HashSet<string> ExternalDefaultAppExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Presentations
        ".ppt",
        ".pptx",
        ".pptm",
        ".pps",
        ".ppsx",
        ".pot",
        ".potx",
        ".key",
        ".odp",

        // Word processing & Hangul
        ".doc",
        ".docx",
        ".docm",
        ".dot",
        ".dotx",
        ".hwp",
        ".hwpx",
        ".hwt",
        ".odt",
        ".rtf",
        ".pages",

        // Spreadsheets
        ".xls",
        ".xlsx",
        ".xlsm",
        ".xlsb",
        ".xlt",
        ".xltx",
        ".ods",
        ".numbers",

        // Other documents & diagrams
        ".epub",
        ".xps",
        ".one",
        ".vsd",
        ".vsdx",

        // Audio / Video / Design / Archives not rendered natively by WebView2
        ".mp4",
        ".mkv",
        ".avi",
        ".mov",
        ".wmv",
        ".webm",
        ".m4v",
        ".mp3",
        ".wav",
        ".flac",
        ".m4a",
        ".ogg",
        ".aac",
        ".wma",
        ".tif",
        ".tiff",
        ".heic",
        ".heif",
        ".psd",
        ".ai",
        ".zip",
        ".7z",
        ".rar"
    };

    public static FileOpenAction Classify(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return FileOpenAction.OpenInPylon;
        }

        var normalized = NormalizeExtension(extension);
        if (ExecutableExtensions.Contains(normalized))
        {
            return FileOpenAction.ConfirmExecutableLaunch;
        }

        if (ExternalDefaultAppExtensions.Contains(normalized))
        {
            return FileOpenAction.OpenWithDefaultApp;
        }

        return FileOpenAction.OpenInPylon;
    }

    /// <summary>
    /// True when explicitly launching the file through the OS shell could execute code
    /// (both binary executables like .exe and shell-executed scripts like .bat/.cmd/.vbs).
    /// </summary>
    public static bool RequiresConfirmationForExplicitExternalOpen(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var normalized = NormalizeExtension(extension);
        return ExecutableExtensions.Contains(normalized) ||
               ShellExecutableScriptExtensions.Contains(normalized);
    }

    private static string NormalizeExtension(string extension)
    {
        var trimmed = extension.Trim();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }
}
