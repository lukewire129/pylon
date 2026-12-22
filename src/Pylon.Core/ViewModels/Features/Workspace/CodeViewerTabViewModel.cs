using Pylon.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Workspace;

public sealed partial class CodeViewerTabViewModel : WorkspaceTabViewModel
{
    private readonly IFileSystemService? _fileSystem;
    private readonly string _baseFileName;
    private bool _isForcedReadOnly;

    public string FilePath { get; }
    public string Extension { get; }
    public bool IsVirtual { get; }
    public DiskFileStamp LastKnownDiskStamp { get; private set; }
    public bool CanOpenExternally => !IsVirtual && !string.IsNullOrWhiteSpace(FilePath);
    public bool IsReadOnly => IsVirtual || _isForcedReadOnly || _fileSystem is null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReadOnlyReason))]
    private string _readOnlyReason;

    public bool HasReadOnlyReason => IsReadOnly && !string.IsNullOrWhiteSpace(ReadOnlyReason);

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

    public bool IsDirty => !IsReadOnly && !string.Equals(Content, SavedContent, StringComparison.Ordinal);
    public bool CanSave => !IsReadOnly && IsDirty;

    public event EventHandler<string>? FileSaved;
    public event EventHandler<string>? OpenExternalRequested;

    public CodeViewerTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string extension,
        string content,
        bool isVirtual = true,
        IFileSystemService? fileSystem = null,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null)
        : base(tabKey, WorkspaceTabKind.CodeViewer, fileName, filePath)
    {
        _baseFileName = fileName;
        _fileSystem = fileSystem;
        _isForcedReadOnly = isForcedReadOnly;
        FilePath = filePath;
        Extension = extension;
        IsVirtual = isVirtual;
        LastKnownDiskStamp = isVirtual ? default : DiskFileStamp.Capture(filePath);
        _readOnlyReason = readOnlyReason ?? string.Empty;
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

    public void MarkDiskStampChecked(DiskFileStamp stamp)
    {
        LastKnownDiskStamp = stamp;
    }

    public void ReloadFromDiskContent(string content, bool isForcedReadOnly = false, string? readOnlyReason = null)
    {
        if (IsDirty)
        {
            return;
        }

        _isForcedReadOnly = isForcedReadOnly;
        ReadOnlyReason = readOnlyReason ?? string.Empty;
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(HasReadOnlyReason));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));

        LastKnownDiskStamp = IsVirtual ? default : DiskFileStamp.Capture(FilePath);
        SavedContent = content ?? string.Empty;
        Content = SavedContent;
    }

    [RelayCommand]
    public void OpenExternal()
    {
        if (!CanOpenExternally)
        {
            return;
        }

        OpenExternalRequested?.Invoke(this, FilePath);
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (IsReadOnly || _fileSystem is null)
        {
            SaveStatusMessage = string.IsNullOrWhiteSpace(ReadOnlyReason)
                ? "읽기 전용 파일은 저장할 수 없습니다."
                : ReadOnlyReason;
            return;
        }

        try
        {
            await _fileSystem.WriteFileContentAsync(FilePath, Content);
            LastKnownDiskStamp = DiskFileStamp.Capture(FilePath);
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
