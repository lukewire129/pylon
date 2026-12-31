using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Workspace;

public enum WebBrowserContentKind
{
    Web,
    Html,
    Svg,
    Pdf,
    Image
}

public sealed partial class WebBrowserTabViewModel : WorkspaceTabViewModel
{
    private static readonly Regex HeadTagRegex = new(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BaseTagRegex = new(@"<base\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlCharsetRegex = new(@"charset\s*=\s*[""']?\s*([a-zA-Z0-9_\-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IFileSystemService? _fileSystem;
    private readonly string _baseTitle;
    private bool _isForcedReadOnly;
    private string _readOnlyReason;
    private bool _suppressSourcePreviewEvent;
    private int _autoReloadPulseGeneration;

    private static readonly HashSet<string> WatchedWebAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".css", ".js", ".mjs", ".cjs", ".svg"
    };

    private static readonly HashSet<string> IgnoredAssetDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".next", ".nuxt", "dist", "build", "out", "target", "__pycache__", ".venv"
    };

    public WebBrowserContentKind ContentKind { get; }
    public string? FilePath { get; }
    public string FileExtension { get; }
    public string? MappingRootPath { get; }
    public bool IsLocalFile => !string.IsNullOrWhiteSpace(FilePath);
    public bool IsVirtual { get; }
    public DiskFileStamp LastKnownDiskStamp { get; private set; }
    public long LastKnownAssetFingerprint { get; private set; }
    public bool SupportsCodeEditing => ContentKind is WebBrowserContentKind.Html or WebBrowserContentKind.Svg;
    public bool SupportsAutoReload => IsLocalFile && !IsVirtual && ContentKind is WebBrowserContentKind.Html or WebBrowserContentKind.Svg or WebBrowserContentKind.Image;
    public bool ShowAddressBar => ContentKind == WebBrowserContentKind.Web;
    public bool IsReadOnly => IsVirtual || _isForcedReadOnly || _fileSystem is null || !SupportsCodeEditing;
    public string ReadOnlyReason => _readOnlyReason;
    public bool HasReadOnlyReason => SupportsCodeEditing && IsReadOnly && !string.IsNullOrWhiteSpace(_readOnlyReason);

    [ObservableProperty]
    private string _addressBarText = string.Empty;

    [ObservableProperty]
    private string _currentUrl = string.Empty;

    [ObservableProperty]
    private string _pageTitle = string.Empty;

    [ObservableProperty]
    private bool _canGoBack;

    [ObservableProperty]
    private bool _canGoForward;

    [ObservableProperty]
    private bool _isNavigating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _sourceContent = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _savedContent = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditMode))]
    [NotifyPropertyChangedFor(nameof(IsSplitMode))]
    [NotifyPropertyChangedFor(nameof(IsPreviewMode))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    [NotifyPropertyChangedFor(nameof(ShowPreview))]
    private MarkdownViewMode _viewMode = MarkdownViewMode.Preview;

    [ObservableProperty]
    private string _saveStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasExternalUpdate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoReloadButtonToolTip))]
    private bool _isAutoReloadEnabled;

    [ObservableProperty]
    private bool _isRecentlyAutoReloaded;

    public string AutoReloadButtonToolTip => IsAutoReloadEnabled
        ? "자동 새로고침 켜짐 · HTML/CSS/JS 변경 시 스크롤을 유지하며 자동 반영 (클릭하여 일시정지)"
        : "자동 새로고침 일시정지 · 파일 변경 시 수동 새로고침 배너만 표시 (클릭하여 켜기)";

    public bool IsDirty => SupportsCodeEditing && !IsReadOnly && !string.Equals(SourceContent, SavedContent, StringComparison.Ordinal);
    public bool CanSave => SupportsCodeEditing && !IsReadOnly && IsDirty;

    public bool IsEditMode => SupportsCodeEditing && ViewMode == MarkdownViewMode.Edit;
    public bool IsSplitMode => SupportsCodeEditing && ViewMode == MarkdownViewMode.Split;
    public bool IsPreviewMode => !SupportsCodeEditing || ViewMode == MarkdownViewMode.Preview;
    public bool ShowEditor => SupportsCodeEditing && ViewMode is MarkdownViewMode.Edit or MarkdownViewMode.Split;
    public bool ShowPreview => !SupportsCodeEditing || ViewMode is MarkdownViewMode.Split or MarkdownViewMode.Preview;

    public event EventHandler<string>? NavigateRequested;
    public event EventHandler? GoBackRequested;
    public event EventHandler? GoForwardRequested;
    public event EventHandler? ReloadRequested;
    public event EventHandler? OpenDevToolsRequested;
    public event EventHandler<string>? OpenExternalRequested;
    public event EventHandler? SourcePreviewUpdated;
    public event EventHandler<string>? FileSaved;
    public event EventHandler? Closed;

    public override void OnClosed()
    {
        Closed?.Invoke(this, EventArgs.Empty);
        base.OnClosed();
    }

    /// <summary>Creates a standalone built-in browser tab for web URLs (or start page when initialUrl is empty).</summary>
    public WebBrowserTabViewModel(
        string tabKey,
        string? initialUrl = null,
        string? title = null)
        : base(
            tabKey,
            WorkspaceTabKind.WebBrowser,
            string.IsNullOrWhiteSpace(title) ? BuildTitleForUrl(initialUrl) : title.Trim(),
            string.IsNullOrWhiteSpace(initialUrl) ? "내장 브라우저" : initialUrl.Trim())
    {
        ContentKind = WebBrowserContentKind.Web;
        FilePath = null;
        FileExtension = string.Empty;
        MappingRootPath = null;
        IsVirtual = false;
        _baseTitle = Title;
        _readOnlyReason = string.Empty;

        var normalized = NormalizeAddressInput(initialUrl);
        _currentUrl = normalized;
        _addressBarText = normalized;
    }

    /// <summary>Creates a local web-viewable file tab (HTML, SVG, PDF, or raster image).</summary>
    public WebBrowserTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string extension,
        WebBrowserContentKind contentKind,
        string? sourceContent,
        bool isVirtual,
        IFileSystemService? fileSystem = null,
        string? mappingRootPath = null,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null)
        : base(tabKey, WorkspaceTabKind.WebBrowser, fileName, filePath)
    {
        ContentKind = contentKind;
        FilePath = filePath;
        FileExtension = extension ?? string.Empty;
        MappingRootPath = string.IsNullOrWhiteSpace(mappingRootPath)
            ? Path.GetDirectoryName(filePath)
            : mappingRootPath;
        IsVirtual = isVirtual;
        LastKnownDiskStamp = isVirtual ? default : DiskFileStamp.Capture(filePath);
        LastKnownAssetFingerprint = isVirtual ? 0L : CaptureAssetFingerprint(filePath, contentKind);
        _isAutoReloadEnabled = SupportsAutoReload;
        _fileSystem = fileSystem;
        _baseTitle = fileName;
        _isForcedReadOnly = isForcedReadOnly;
        _readOnlyReason = readOnlyReason ?? string.Empty;

        if (SupportsCodeEditing)
        {
            _sourceContent = sourceContent ?? string.Empty;
            _savedContent = _sourceContent;
        }

        _currentUrl = filePath;
        _addressBarText = filePath;
    }

    public static WebBrowserContentKind? ClassifyExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return null;
        }

        return extension.Trim().ToLowerInvariant() switch
        {
            ".html" or ".htm" => WebBrowserContentKind.Html,
            ".svg" or ".svgz" => WebBrowserContentKind.Svg,
            ".pdf" => WebBrowserContentKind.Pdf,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico" => WebBrowserContentKind.Image,
            _ => null
        };
    }

    public static bool IsWebViewableExtension(string? extension) => ClassifyExtension(extension).HasValue;

    public static bool IsEditableWebExtension(string? extension) =>
        ClassifyExtension(extension) == WebBrowserContentKind.Html ||
        string.Equals(extension?.Trim(), ".svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Computes a lightweight fingerprint of sibling/local web assets (<c>.css</c>, <c>.js</c>, <c>.svg</c>)
    /// near an HTML file so edits to linked stylesheets or scripts also trigger smart auto-reload without
    /// reacting to unrelated files in the workspace.
    /// </summary>
    public static long CaptureAssetFingerprint(string? filePath, WebBrowserContentKind contentKind)
    {
        if (contentKind != WebBrowserContentKind.Html || string.IsNullOrWhiteSpace(filePath))
        {
            return 0L;
        }

        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var baseDir = Path.GetDirectoryName(fullFile);
            if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
            {
                return 0L;
            }

            var entries = new List<(string Rel, long Ticks, long Length)>();
            CollectAssetEntries(baseDir, baseDir, depth: 0, maxDepth: 2, maxEntries: 250, entries);
            if (entries.Count == 0)
            {
                return 0L;
            }

            entries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Rel, b.Rel));
            unchecked
            {
                const ulong offsetBasis = 14695981039346656037UL;
                const ulong prime = 1099511628211UL;
                var hash = offsetBasis;
                foreach (var entry in entries)
                {
                    foreach (var ch in entry.Rel)
                    {
                        hash ^= char.ToLowerInvariant(ch);
                        hash *= prime;
                    }

                    hash ^= (ulong)entry.Ticks;
                    hash *= prime;
                    hash ^= (ulong)entry.Length;
                    hash *= prime;
                }

                return (long)hash;
            }
        }
        catch
        {
            return 0L;
        }
    }

    private static void CollectAssetEntries(
        string rootDir,
        string currentDir,
        int depth,
        int maxDepth,
        int maxEntries,
        List<(string Rel, long Ticks, long Length)> destination)
    {
        if (depth > maxDepth || destination.Count >= maxEntries)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                if (destination.Count >= maxEntries)
                {
                    return;
                }

                var ext = Path.GetExtension(file);
                if (!WatchedWebAssetExtensions.Contains(ext))
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (!info.Exists)
                {
                    continue;
                }

                var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                destination.Add((rel, info.LastWriteTimeUtc.Ticks, info.Length));
            }

            if (depth >= maxDepth)
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(currentDir))
            {
                if (destination.Count >= maxEntries)
                {
                    return;
                }

                var name = Path.GetFileName(dir);
                if (IgnoredAssetDirectoryNames.Contains(name))
                {
                    continue;
                }

                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                CollectAssetEntries(rootDir, dir, depth + 1, maxDepth, maxEntries, destination);
            }
        }
        catch
        {
            // Skip unreadable directories gracefully.
        }
    }

    public static bool TryParseHttpUrl(string? raw, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalizedUrl = uri.AbsoluteUri;
            return true;
        }

        return false;
    }

    public static string NormalizeAddressInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is "http" or "https")
            {
                return uri.AbsoluteUri;
            }

            if (uri.IsFile)
            {
                return uri.LocalPath;
            }
        }

        // Local Windows path (e.g. C:\foo\bar.html or \\server\share\file.pdf)
        if ((trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/')) ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return trimmed;
        }

        // Loopback / localhost without scheme defaults to http://
        if (trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("127.0.0.1", StringComparison.Ordinal) ||
            trimmed.StartsWith("[::1]", StringComparison.Ordinal))
        {
            return $"http://{trimmed}";
        }

        // Bare domain or host:port
        if (!trimmed.Contains(' ', StringComparison.Ordinal) &&
            (trimmed.Contains('.', StringComparison.Ordinal) || trimmed.Contains(':', StringComparison.Ordinal)))
        {
            return $"https://{trimmed}";
        }

        return trimmed;
    }

    /// <summary>
    /// Maps the containing folder to a deterministic virtual HTTPS host (`*.localhost`) so local HTML/SVG/PDF/images
    /// load with proper MIME types and without file:// CORS restrictions on relative JS/CSS/ESM resources.
    /// </summary>
    public static string BuildVirtualHostUrl(
        string filePath,
        string? preferredRootFolder,
        out string hostName,
        out string mappedFolder)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fileDir = Path.GetDirectoryName(fullFile) ?? fullFile;
        mappedFolder = fileDir;

        if (!string.IsNullOrWhiteSpace(preferredRootFolder))
        {
            try
            {
                var normalizedRoot = Path.GetFullPath(preferredRootFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Directory.Exists(normalizedRoot) &&
                    (string.Equals(fileDir, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                     fileDir.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                {
                    mappedFolder = normalizedRoot;
                }
            }
            catch
            {
                mappedFolder = fileDir;
            }
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(mappedFolder.ToLowerInvariant()));
        var hash = Convert.ToHexString(hashBytes)[..12].ToLowerInvariant();
        hostName = $"pylon-local-{hash}.localhost";

        var relative = Path.GetRelativePath(mappedFolder, fullFile);
        var encodedSegments = relative
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        return $"https://{hostName}/{string.Join("/", encodedSegments)}";
    }

    /// <summary>
    /// Ensures unsaved HTML edits previewed via NavigateToString still resolve relative CSS/JS/images
    /// against the mapped virtual host directory.
    /// </summary>
    public static string InjectBaseHref(string html, string baseHref)
    {
        if (string.IsNullOrEmpty(html) || string.IsNullOrWhiteSpace(baseHref) || BaseTagRegex.IsMatch(html))
        {
            return html;
        }

        var escapedHref = baseHref.Replace("\"", "&quot;", StringComparison.Ordinal);
        var baseTag = $"<base href=\"{escapedHref}\">";

        var headMatch = HeadTagRegex.Match(html);
        if (headMatch.Success)
        {
            return html.Insert(headMatch.Index + headMatch.Length, baseTag);
        }

        return baseTag + html;
    }

    public static string GetMimeType(string filePathOrExtension)
    {
        var ext = filePathOrExtension.StartsWith('.')
            ? filePathOrExtension.Trim().ToLowerInvariant()
            : Path.GetExtension(filePathOrExtension).ToLowerInvariant();

        return ext switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" or ".cjs" => "text/javascript; charset=utf-8",
            ".svg" => "image/svg+xml; charset=utf-8",
            ".svgz" => "image/svg+xml",
            ".json" or ".map" => "application/json; charset=utf-8",
            ".xml" => "application/xml; charset=utf-8",
            ".txt" or ".md" or ".csv" or ".log" => "text/plain; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            ".avif" => "image/avif",
            ".pdf" => "application/pdf",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".wasm" => "application/wasm",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            _ => "application/octet-stream"
        };
    }

    public static bool IsTextMimeType(string contentType) =>
        contentType.Contains("charset=utf-8", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a virtual-host request path against <paramref name="mappedRoot"/> first, then falls back to
    /// <paramref name="primaryFileDir"/> so root-relative assets (e.g. <c>/assets/app.js</c>) inside subfolders
    /// like <c>dist/index.html</c> or <c>docs/report.html</c> still load cleanly.
    /// </summary>
    public static string? ResolveVirtualHostFilePath(string mappedRoot, string? primaryFileDir, string urlPath)
    {
        if (string.IsNullOrWhiteSpace(mappedRoot))
        {
            return null;
        }

        var rawSegments = (urlPath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var decodedSegments = new List<string>(rawSegments.Length);
        foreach (var raw in rawSegments)
        {
            string segment;
            try
            {
                segment = Uri.UnescapeDataString(raw);
            }
            catch
            {
                return null;
            }

            if (segment.Length == 0 || segment == "." || segment == ".." ||
                segment.Contains('\\', StringComparison.Ordinal) ||
                segment.Contains('/', StringComparison.Ordinal))
            {
                return null;
            }

            decodedSegments.Add(segment);
        }

        if (TryResolveUnderRoot(mappedRoot, decodedSegments) is { } primaryMatch)
        {
            return primaryMatch;
        }

        if (!string.IsNullOrWhiteSpace(primaryFileDir) &&
            !WorkspacePath.IsSame(mappedRoot, primaryFileDir) &&
            TryResolveUnderRoot(primaryFileDir, decodedSegments) is { } fallbackMatch)
        {
            return fallbackMatch;
        }

        return null;
    }

    private static string? TryResolveUnderRoot(string rootFolder, IReadOnlyList<string> segments)
    {
        try
        {
            var normalizedRoot = Path.GetFullPath(rootFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var combined = segments.Count == 0
                ? normalizedRoot
                : Path.GetFullPath(Path.Combine([normalizedRoot, .. segments]));

            if (!string.Equals(combined, normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                !combined.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (File.Exists(combined))
            {
                return combined;
            }

            if (Directory.Exists(combined))
            {
                var indexHtml = Path.Combine(combined, "index.html");
                if (File.Exists(indexHtml))
                {
                    return indexHtml;
                }

                var indexHtm = Path.Combine(combined, "index.htm");
                if (File.Exists(indexHtm))
                {
                    return indexHtm;
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public static bool HasUtf16OrUtf32Bom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4)
        {
            // UTF-32 LE (FF FE 00 00) or UTF-32 BE (00 00 FE FF)
            if ((bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00) ||
                (bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF))
            {
                return true;
            }
        }

        if (bytes.Length >= 2)
        {
            // UTF-16 LE (FF FE) or UTF-16 BE (FE FF)
            if ((bytes[0] == 0xFF && bytes[1] == 0xFE) ||
                (bytes[0] == 0xFE && bytes[1] == 0xFF))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Decodes raw text file bytes (UTF-8, UTF-8 BOM, UTF-16/UTF-32 BOM, or legacy ANSI/CP949/EUC-KR)
    /// into a .NET string without mojibake.
    /// </summary>
    public static string DecodeTextBytesToString(byte[] bytes, bool isHtmlHint = false)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Utf8NoBom.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Non-UTF-8 file (e.g., CP949/EUC-KR on Korean Windows).
        }

        if (OperatingSystem.IsWindows())
        {
            var codePage = isHtmlHint ? DetectHtmlCodePage(bytes) : 0u;
            if (TryDecodeWindowsCodePage(bytes, codePage, out var decoded))
            {
                return decoded;
            }

            if (codePage != 0 && TryDecodeWindowsCodePage(bytes, 0u, out var acpDecoded))
            {
                return acpDecoded;
            }
        }

        return Encoding.Latin1.GetString(bytes);
    }

    /// <summary>
    /// Converts a local text web asset (.html/.css/.js/.svg) to UTF-8 bytes so WebView2 always renders it
    /// cleanly with <c>charset=utf-8</c>, even when the file lacks a meta charset tag or uses CP949/UTF-16.
    /// </summary>
    public static byte[] NormalizeTextBytesToUtf8(byte[] bytes, bool isHtmlHint = false)
    {
        if (bytes.Length == 0)
        {
            return bytes;
        }

        // Fast path: already valid UTF-8 without BOM.
        if (!(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) &&
            !HasUtf16OrUtf32Bom(bytes))
        {
            try
            {
                _ = StrictUtf8.GetCharCount(bytes);
                return bytes;
            }
            catch (DecoderFallbackException)
            {
                // Fall through to decode and re-encode as UTF-8.
            }
        }

        var text = DecodeTextBytesToString(bytes, isHtmlHint);
        return Utf8NoBom.GetBytes(text);
    }

    private static uint DetectHtmlCodePage(byte[] bytes)
    {
        var headLen = Math.Min(bytes.Length, 4096);
        var asciiHead = Encoding.Latin1.GetString(bytes, 0, headLen);
        var match = HtmlCharsetRegex.Match(asciiHead);
        if (!match.Success)
        {
            return 0u;
        }

        return match.Groups[1].Value.Trim().ToLowerInvariant() switch
        {
            "euc-kr" or "ks_c_5601-1987" or "ks_c_5601" or "cp949" or "ms949" or "x-windows-949" or "korean" => 949u,
            "shift_jis" or "shift-jis" or "sjis" or "cp932" or "windows-31j" => 932u,
            "gbk" or "gb2312" or "gb18030" or "cp936" => 936u,
            "big5" or "cp950" => 950u,
            "windows-1252" or "iso-8859-1" or "latin1" => 1252u,
            _ => 0u
        };
    }

    private static bool TryDecodeWindowsCodePage(byte[] bytes, uint codePage, out string text)
    {
        text = string.Empty;
        if (bytes.Length == 0)
        {
            return true;
        }

        try
        {
            var charCount = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, null, 0);
            if (charCount <= 0)
            {
                return false;
            }

            var chars = new char[charCount];
            var written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, chars, chars.Length);
            if (written <= 0)
            {
                return false;
            }

            text = new string(chars, 0, written);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        byte[] lpMultiByteStr,
        int cbMultiByte,
        [Out] char[]? lpWideCharStr,
        int cchWideChar);

    private static string BuildTitleForUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "브라우저";
        }

        var normalized = NormalizeAddressInput(url);
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        }

        return "브라우저";
    }

    partial void OnSourceContentChanged(string value)
    {
        if (!SupportsCodeEditing)
        {
            return;
        }

        RefreshDirtyTitle();
        if (!_suppressSourcePreviewEvent)
        {
            SourcePreviewUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnSavedContentChanged(string value)
    {
        if (!SupportsCodeEditing)
        {
            return;
        }

        RefreshDirtyTitle();
    }

    public void NavigateTo(string target)
    {
        var normalized = NormalizeAddressInput(target);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        AddressBarText = normalized;
        CurrentUrl = normalized;
        if (!IsLocalFile)
        {
            Subtitle = normalized;
            Title = BuildTitleForUrl(normalized);
        }

        NavigateRequested?.Invoke(this, normalized);
    }

    public void OnNavigationStateChanged(string? url, string? pageTitle, bool canGoBack, bool canGoForward, bool isNavigating)
    {
        CanGoBack = canGoBack;
        CanGoForward = canGoForward;
        IsNavigating = isNavigating;

        if (!IsLocalFile && !string.IsNullOrWhiteSpace(url) && !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            CurrentUrl = url;
            AddressBarText = url;
            Subtitle = url;
            if (!string.IsNullOrWhiteSpace(pageTitle))
            {
                PageTitle = pageTitle;
                Title = pageTitle;
            }
            else
            {
                Title = BuildTitleForUrl(url);
            }
        }
    }

    public void ReloadFromDiskContent(string content, bool isForcedReadOnly = false, string? readOnlyReason = null)
    {
        if (!SupportsCodeEditing || IsDirty)
        {
            return;
        }

        ApplyDiskContent(content, isForcedReadOnly, readOnlyReason, isAutoReload: false);
    }

    public void ApplyAutoReloadedDiskContent(
        string content,
        bool isForcedReadOnly,
        string? readOnlyReason,
        DiskFileStamp stamp,
        long assetFingerprint)
    {
        if (!SupportsCodeEditing || IsDirty)
        {
            return;
        }

        ApplyDiskContent(content, isForcedReadOnly, readOnlyReason, isAutoReload: true, explicitStamp: stamp, explicitAssetFingerprint: assetFingerprint);
    }

    public void ApplyAutoReloadedNonText(DiskFileStamp stamp, long assetFingerprint)
    {
        if (!IsLocalFile || IsVirtual)
        {
            return;
        }

        LastKnownDiskStamp = stamp;
        LastKnownAssetFingerprint = assetFingerprint;
        HasExternalUpdate = false;
        SaveStatusMessage = $"자동 갱신 · {DateTimeOffset.Now:HH:mm:ss}";
        PulseAutoReloadIndicator();
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyDiskContent(
        string content,
        bool isForcedReadOnly,
        string? readOnlyReason,
        bool isAutoReload,
        DiskFileStamp? explicitStamp = null,
        long? explicitAssetFingerprint = null)
    {
        _isForcedReadOnly = isForcedReadOnly;
        _readOnlyReason = readOnlyReason ?? string.Empty;
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(ReadOnlyReason));
        OnPropertyChanged(nameof(HasReadOnlyReason));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));

        LastKnownDiskStamp = explicitStamp ?? (IsVirtual ? default : DiskFileStamp.Capture(FilePath));
        LastKnownAssetFingerprint = explicitAssetFingerprint ?? (IsVirtual ? 0L : CaptureAssetFingerprint(FilePath, ContentKind));
        HasExternalUpdate = false;

        // Suppress the edit-debounce preview event so ReloadRequested triggers a single clean navigation.
        _suppressSourcePreviewEvent = true;
        try
        {
            SavedContent = content ?? string.Empty;
            SourceContent = SavedContent;
        }
        finally
        {
            _suppressSourcePreviewEvent = false;
        }

        if (isAutoReload)
        {
            SaveStatusMessage = $"자동 갱신 · {DateTimeOffset.Now:HH:mm:ss}";
            PulseAutoReloadIndicator();
        }

        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PulseAutoReloadIndicator()
    {
        var generation = Interlocked.Increment(ref _autoReloadPulseGeneration);
        IsRecentlyAutoReloaded = true;
        _ = ResetAutoReloadPulseLaterAsync(generation);
    }

    private async Task ResetAutoReloadPulseLaterAsync(int generation)
    {
        try
        {
            await Task.Delay(1800);
            if (Volatile.Read(ref _autoReloadPulseGeneration) == generation)
            {
                IsRecentlyAutoReloaded = false;
            }
        }
        catch
        {
            // Ignore shutdown races.
        }
    }

    public void MarkExternallyModified(DiskFileStamp diskStamp, long? assetFingerprint = null)
    {
        if (!IsLocalFile || IsVirtual)
        {
            return;
        }

        LastKnownDiskStamp = diskStamp;
        if (assetFingerprint.HasValue)
        {
            LastKnownAssetFingerprint = assetFingerprint.Value;
        }

        HasExternalUpdate = true;
    }

    public void NotifyExternalFileChanged()
    {
        if (!IsLocalFile || IsDirty)
        {
            return;
        }

        LastKnownDiskStamp = IsVirtual ? default : DiskFileStamp.Capture(FilePath);
        LastKnownAssetFingerprint = IsVirtual ? 0L : CaptureAssetFingerprint(FilePath, ContentKind);
        HasExternalUpdate = false;
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ToggleAutoReload()
    {
        if (!SupportsAutoReload)
        {
            return;
        }

        IsAutoReloadEnabled = !IsAutoReloadEnabled;
        if (IsAutoReloadEnabled && HasExternalUpdate && !IsDirty)
        {
            _ = ApplyExternalReloadCoreAsync(isAutoReload: true);
        }
    }

    [RelayCommand]
    public Task ApplyExternalReloadAsync() => ApplyExternalReloadCoreAsync(isAutoReload: false);

    public Task ApplyExternalAutoReloadAsync() => ApplyExternalReloadCoreAsync(isAutoReload: true);

    private async Task ApplyExternalReloadCoreAsync(bool isAutoReload)
    {
        if (!IsLocalFile || string.IsNullOrWhiteSpace(FilePath))
        {
            return;
        }

        if (SupportsCodeEditing && !IsVirtual && _fileSystem is not null)
        {
            try
            {
                var node = new FileTreeNode
                {
                    Name = Path.GetFileName(FilePath),
                    FullPath = FilePath,
                    RelativePath = Path.GetFileName(FilePath),
                    IsDirectory = false,
                    IsVirtual = false,
                    Extension = FileExtension
                };
                var result = await Task.Run(() => _fileSystem.ReadFileAsync(node));
                if (isAutoReload && IsDirty)
                {
                    MarkExternallyModified(DiskFileStamp.Capture(FilePath), CaptureAssetFingerprint(FilePath, ContentKind));
                    return;
                }

                ApplyDiskContent(result.Content, result.IsReadOnly, result.ReadOnlyReason, isAutoReload);
                return;
            }
            catch
            {
                // Fall back to refreshing the WebView directly if the file read fails transiently.
            }
        }

        LastKnownDiskStamp = IsVirtual ? default : DiskFileStamp.Capture(FilePath);
        LastKnownAssetFingerprint = IsVirtual ? 0L : CaptureAssetFingerprint(FilePath, ContentKind);
        HasExternalUpdate = false;
        if (isAutoReload)
        {
            SaveStatusMessage = $"자동 갱신 · {DateTimeOffset.Now:HH:mm:ss}";
            PulseAutoReloadIndicator();
        }

        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void DismissExternalUpdate()
    {
        HasExternalUpdate = false;
    }

    [RelayCommand]
    public void NavigateAddressBar()
    {
        NavigateTo(AddressBarText);
    }

    [RelayCommand]
    public void GoBack()
    {
        GoBackRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void GoForward()
    {
        GoForwardRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Reload()
    {
        if (IsLocalFile && HasExternalUpdate)
        {
            _ = ApplyExternalReloadAsync();
            return;
        }

        if (IsLocalFile && !IsVirtual)
        {
            LastKnownDiskStamp = DiskFileStamp.Capture(FilePath);
            LastKnownAssetFingerprint = CaptureAssetFingerprint(FilePath, ContentKind);
        }

        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenDevTools()
    {
        OpenDevToolsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenExternal()
    {
        var target = IsLocalFile ? FilePath : CurrentUrl;
        if (!string.IsNullOrWhiteSpace(target))
        {
            OpenExternalRequested?.Invoke(this, target);
        }
    }

    [RelayCommand]
    private void SetEditMode()
    {
        if (SupportsCodeEditing)
        {
            ViewMode = MarkdownViewMode.Edit;
        }
    }

    [RelayCommand]
    private void SetSplitMode()
    {
        if (SupportsCodeEditing)
        {
            ViewMode = MarkdownViewMode.Split;
            SourcePreviewUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private void SetPreviewMode()
    {
        if (SupportsCodeEditing)
        {
            ViewMode = MarkdownViewMode.Preview;
            SourcePreviewUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (!SupportsCodeEditing)
        {
            return;
        }

        if (_isForcedReadOnly || _fileSystem is null || string.IsNullOrWhiteSpace(FilePath))
        {
            SaveStatusMessage = string.IsNullOrWhiteSpace(_readOnlyReason)
                ? "읽기 전용 문서는 저장할 수 없습니다."
                : _readOnlyReason;
            return;
        }

        if (IsVirtual)
        {
            SavedContent = SourceContent;
            SaveStatusMessage = "샘플 문서 (읽기 전용 메모리 반영)";
            return;
        }

        try
        {
            await _fileSystem.WriteFileContentAsync(FilePath, SourceContent);
            LastKnownDiskStamp = DiskFileStamp.Capture(FilePath);
            LastKnownAssetFingerprint = CaptureAssetFingerprint(FilePath, ContentKind);
            HasExternalUpdate = false;
            SavedContent = SourceContent;
            SaveStatusMessage = $"저장됨 · {DateTimeOffset.Now:HH:mm:ss}";
            FileSaved?.Invoke(this, FilePath);
            ReloadRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SaveStatusMessage = $"저장 실패: {ex.Message}";
        }
    }

    private void RefreshDirtyTitle()
    {
        Title = IsDirty ? $"{_baseTitle} ●" : _baseTitle;
    }
}
