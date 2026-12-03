using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class CodeViewerTabViewModel : WorkspaceTabViewModel
{
    private readonly IFileSystemService? _fileSystem;
    private readonly string _baseFileName;

    public string FilePath { get; }
    public string Extension { get; }
    public bool IsVirtual { get; }
    public bool IsReadOnly => IsVirtual || _fileSystem is null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineCount))]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _content;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _savedContent;

    [ObservableProperty]
    private string _saveStatusMessage = string.Empty;

    public int LineCount => string.IsNullOrEmpty(Content)
        ? 0
        : Content.Split('\n').Length;

    public bool IsDirty => !string.Equals(Content, SavedContent, StringComparison.Ordinal);
    public bool CanSave => !IsReadOnly && IsDirty;

    public event EventHandler<string>? FileSaved;

    public CodeViewerTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string extension,
        string content,
        bool isVirtual = true,
        IFileSystemService? fileSystem = null)
        : base(tabKey, WorkspaceTabKind.CodeViewer, fileName, filePath)
    {
        _baseFileName = fileName;
        _fileSystem = fileSystem;
        FilePath = filePath;
        Extension = extension;
        IsVirtual = isVirtual;
        _content = content ?? string.Empty;
        _savedContent = _content;
    }

    partial void OnContentChanged(string value)
    {
        RefreshDirtyTitle();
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

        SavedContent = content ?? string.Empty;
        Content = SavedContent;
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (IsReadOnly || _fileSystem is null)
        {
            return;
        }

        try
        {
            await _fileSystem.WriteFileContentAsync(FilePath, Content);
            SavedContent = Content;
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
}
