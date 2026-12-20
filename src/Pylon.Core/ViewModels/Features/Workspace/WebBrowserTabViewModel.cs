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

    private readonly IFileSystemService? _fileSystem;
    private readonly string _baseTitle;
    private bool _isForcedReadOnly;
    private string _readOnlyReason;

    public WebBrowserContentKind ContentKind { get; }
    public string? FilePath { get; }
    public string FileExtension { get; }
    public string? MappingRootPath { get; }
    public bool IsLocalFile => !string.IsNullOrWhiteSpace(FilePath);
    public bool IsVirtual { get; }
    public bool SupportsCodeEditing => ContentKind is WebBrowserContentKind.Html or WebBrowserContentKind.Svg;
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
            ".svg" => WebBrowserContentKind.Svg,
            ".pdf" => WebBrowserContentKind.Pdf,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico" => WebBrowserContentKind.Image,
            _ => null
        };
    }

    public static bool IsWebViewableExtension(string? extension) => ClassifyExtension(extension).HasValue;

    public static bool IsEditableWebExtension(string? extension) =>
        ClassifyExtension(extension) is WebBrowserContentKind.Html or WebBrowserContentKind.Svg;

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
        SourcePreviewUpdated?.Invoke(this, EventArgs.Empty);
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

        _isForcedReadOnly = isForcedReadOnly;
        _readOnlyReason = readOnlyReason ?? string.Empty;
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(ReadOnlyReason));
        OnPropertyChanged(nameof(HasReadOnlyReason));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));

        SavedContent = content ?? string.Empty;
        SourceContent = SavedContent;
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyExternalFileChanged()
    {
        if (!IsLocalFile || IsDirty)
        {
            return;
        }

        ReloadRequested?.Invoke(this, EventArgs.Empty);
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
