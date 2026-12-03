using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class MarkdownViewerTabViewModel : WorkspaceTabViewModel
{
    private readonly IMarkdownRenderService _markdownRenderer;
    private readonly IFileSystemService _fileSystem;
    private readonly string _baseFileName;
    private AppThemeMode _theme;

    public string FilePath { get; }
    public bool IsVirtual { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _markdownContent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _savedContent;

    [ObservableProperty]
    private string _renderedHtml;

    [ObservableProperty]
    private string _renderedBodyHtml;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditMode))]
    [NotifyPropertyChangedFor(nameof(IsSplitMode))]
    [NotifyPropertyChangedFor(nameof(IsPreviewMode))]
    [NotifyPropertyChangedFor(nameof(ShowEditor))]
    [NotifyPropertyChangedFor(nameof(ShowPreview))]
    private MarkdownViewMode _viewMode = MarkdownViewMode.Preview;

    [ObservableProperty]
    private string _saveStatusMessage = string.Empty;

    public bool IsDirty => !string.Equals(MarkdownContent, SavedContent, StringComparison.Ordinal);
    public bool CanSave => !IsVirtual && IsDirty;

    public bool IsEditMode => ViewMode == MarkdownViewMode.Edit;
    public bool IsSplitMode => ViewMode == MarkdownViewMode.Split;
    public bool IsPreviewMode => ViewMode == MarkdownViewMode.Preview;
    public bool ShowEditor => ViewMode is MarkdownViewMode.Edit or MarkdownViewMode.Split;
    public bool ShowPreview => ViewMode is MarkdownViewMode.Split or MarkdownViewMode.Preview;

    public event EventHandler? PreviewContentUpdated;
    public event EventHandler<string>? FileSaved;

    public MarkdownViewerTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string markdownContent,
        bool isVirtual,
        IMarkdownRenderService markdownRenderer,
        IFileSystemService fileSystem,
        AppThemeMode initialTheme = AppThemeMode.Dark)
        : base(tabKey, WorkspaceTabKind.MarkdownViewer, fileName, filePath)
    {
        _baseFileName = fileName;
        _markdownRenderer = markdownRenderer;
        _fileSystem = fileSystem;
        _theme = initialTheme;

        FilePath = filePath;
        IsVirtual = isVirtual;
        _markdownContent = markdownContent ?? string.Empty;
        _savedContent = _markdownContent;
        _renderedBodyHtml = _markdownRenderer.RenderBodyHtml(_markdownContent);
        _renderedHtml = _markdownRenderer.RenderToOfflineHtml(_markdownContent, fileName, initialTheme);
    }

    partial void OnMarkdownContentChanged(string value)
    {
        RefreshDirtyTitle();
        RefreshPreviewHtml();
    }

    partial void OnSavedContentChanged(string value)
    {
        RefreshDirtyTitle();
    }

    public void ReloadFromDiskContent(string content)
    {
        if (IsDirty)
        {
            return;
        }

        SavedContent = content;
        MarkdownContent = content;
    }

    public void ApplyTheme(AppThemeMode theme)
    {
        _theme = theme;
        RenderedHtml = _markdownRenderer.RenderToOfflineHtml(MarkdownContent, _baseFileName, _theme);
    }

    [RelayCommand]
    private void SetEditMode()
    {
        ViewMode = MarkdownViewMode.Edit;
    }

    [RelayCommand]
    private void SetSplitMode()
    {
        ViewMode = MarkdownViewMode.Split;
        RefreshPreviewHtml();
    }

    [RelayCommand]
    private void SetPreviewMode()
    {
        ViewMode = MarkdownViewMode.Preview;
        RefreshPreviewHtml();
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (IsVirtual)
        {
            SavedContent = MarkdownContent;
            SaveStatusMessage = "샘플 문서 (읽기 전용 메모리 반영)";
            return;
        }

        try
        {
            await _fileSystem.WriteFileContentAsync(FilePath, MarkdownContent);
            SavedContent = MarkdownContent;
            SaveStatusMessage = $"저장됨 · {DateTimeOffset.Now:HH:mm:ss}";
            FileSaved?.Invoke(this, FilePath);
        }
        catch (Exception ex)
        {
            SaveStatusMessage = $"저장 실패: {ex.Message}";
        }
    }

    private void RefreshDirtyTitle()
    {
        Title = IsDirty ? $"{_baseFileName} ●" : _baseFileName;
    }

    private void RefreshPreviewHtml()
    {
        RenderedBodyHtml = _markdownRenderer.RenderBodyHtml(MarkdownContent);
        RenderedHtml = _markdownRenderer.RenderToOfflineHtml(MarkdownContent, _baseFileName, _theme);
        PreviewContentUpdated?.Invoke(this, EventArgs.Empty);
    }
}
