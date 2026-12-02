using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class MarkdownViewerTabViewModel : WorkspaceTabViewModel
{
    public string FilePath { get; }

    [ObservableProperty]
    private string _renderedHtml;

    public MarkdownViewerTabViewModel(
        string tabKey,
        string fileName,
        string filePath,
        string renderedHtml)
        : base(tabKey, WorkspaceTabKind.MarkdownViewer, fileName, filePath)
    {
        FilePath = filePath;
        _renderedHtml = renderedHtml;
    }
}
