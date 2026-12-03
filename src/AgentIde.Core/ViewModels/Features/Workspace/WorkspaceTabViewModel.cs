using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public enum WorkspaceTabKind
{
    TicketGraph,
    WorkflowProcess,
    AgentTerminal,
    PowerShellTerminal,
    CodeViewer,
    MarkdownViewer,
    GitDiff
}

public abstract partial class WorkspaceTabViewModel : ObservableObject
{
    public string TabKey { get; }
    public WorkspaceTabKind Kind { get; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _subtitle;

    protected WorkspaceTabViewModel(
        string tabKey,
        WorkspaceTabKind kind,
        string title,
        string subtitle)
    {
        TabKey = tabKey;
        Kind = kind;
        _title = title;
        _subtitle = subtitle;
    }

    public virtual void OnClosed()
    {
    }

    public override string ToString() => Title;
}
