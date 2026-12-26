using CommunityToolkit.Mvvm.ComponentModel;
using Pylon.Core.Domain;

namespace Pylon.Core.ViewModels.Features.Workspace;

public enum WorkspaceTabKind
{
    GroupChat,
    WorkGraph,
    AgentTerminal,
    PowerShellTerminal,
    AgentChat,
    DocumentWorkspace,
    CodeViewer,
    MarkdownViewer,
    WebBrowser,
    GitDiff,
    GitHistory,
    AutomationHistory,
    TeamOffice
}

public abstract partial class WorkspaceTabViewModel : ObservableObject
{
    public string TabKey { get; }
    public WorkspaceTabKind Kind { get; }
    public string? ProjectId { get; set; }

    /// <summary>
    /// The worktree area this tab lives in (null = the project root). A project root and each of its
    /// worktrees are separate areas: their tabs never show together.
    /// </summary>
    public string? AreaWorktreeId { get; private set; }

    /// <summary>True once the tab's area was decided (null <see cref="AreaWorktreeId"/> then means "project root").</summary>
    public bool HasArea { get; private set; }

    public void AssignArea(string? worktreeId)
    {
        AreaWorktreeId = string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();
        HasArea = true;
    }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _subtitle;

    [ObservableProperty]
    private bool _isPreview;

    public virtual AgentType? TabAgentType => null;
    public virtual bool HasTabAgentLogo => TabAgentType is AgentType.Claude or AgentType.Codex or AgentType.Agy or AgentType.Grok;
    public virtual bool ShowTabHeaderCloseButton => Kind is not (
        WorkspaceTabKind.PowerShellTerminal
        or WorkspaceTabKind.AgentTerminal
        or WorkspaceTabKind.DocumentWorkspace);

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
