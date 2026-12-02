using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class CodeViewerTabViewModel : WorkspaceTabViewModel
{
    public string FilePath { get; }
    public string Extension { get; }
    public int LineCount { get; }

    [ObservableProperty]
    private string _content;

    public CodeViewerTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string extension,
        string content)
        : base(tabKey, WorkspaceTabKind.CodeViewer, fileName, filePath)
    {
        FilePath = filePath;
        Extension = extension;
        _content = content;
        LineCount = string.IsNullOrEmpty(content)
            ? 0
            : content.Split('\n').Length;
    }
}
