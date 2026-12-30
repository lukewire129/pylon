using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Domain;

namespace Pylon.Core.ViewModels.Features.Workspace;

/// <summary>
/// Container workspace tab (`{ProjectName} - Document`) that hosts one or more document panes
/// (code viewer, markdown viewer, or git diff) with recursive horizontal/vertical splits.
/// Mirrors the pane-cluster lifecycle of <see cref="TerminalTabViewModel"/>: closing a pane
/// promotes remaining split panes, and closing the last pane automatically closes the tab header.
/// </summary>
public sealed partial class DocumentWorkspaceTabViewModel : WorkspaceTabViewModel
{
    public string ProjectName { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DocumentTitle))]
    [NotifyPropertyChangedFor(nameof(DocumentSubtitle))]
    [NotifyPropertyChangedFor(nameof(IsDocumentDirty))]
    [NotifyPropertyChangedFor(nameof(IsBrowserDocument))]
    [NotifyPropertyChangedFor(nameof(IsTeamOfficeDocument))]
    private WorkspaceTabViewModel _document;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSplitPane))]
    [NotifyPropertyChangedFor(nameof(ShowFocusedBorder))]
    private DocumentWorkspaceTabViewModel? _splitPaneDocument;

    [ObservableProperty]
    private WorkspaceSplitOrientation _splitPaneOrientation = WorkspaceSplitOrientation.Horizontal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFocusedBorder))]
    private bool _isPaneFocused = true;

    public DocumentWorkspaceTabViewModel? ParentPane { get; private set; }
    public DocumentWorkspaceTabViewModel RootTab { get; private set; }
    public DocumentWorkspaceTabViewModel? FocusedPane { get; private set; }

    public bool IsSplitChild { get; private set; }
    public bool HasSplitPane => SplitPaneDocument is not null;
    public bool ShowFocusedBorder => IsPaneFocused && RootTab.HasSplitPane;

    public string DocumentTitle => Document.Title;
    public string DocumentSubtitle => Document.Subtitle;
    public bool IsChatDocument => Document is AgentChatTabViewModel;
    public bool IsBrowserDocument => Document is WebBrowserTabViewModel;
    public bool IsTeamOfficeDocument => Document is TeamOfficeTabViewModel;
    public override AgentType? TabAgentType => Document.TabAgentType;
    public override bool HasTabAgentLogo => Document.HasTabAgentLogo;
    public bool IsDocumentDirty => Document switch
    {
        CodeViewerTabViewModel c => c.IsDirty,
        MarkdownViewerTabViewModel m => m.IsDirty,
        WebBrowserTabViewModel w => w.IsDirty,
        _ => false
    };

    public event EventHandler? SplitPaneChanged;
    public event EventHandler? CloseTabRequested;
    public event EventHandler<DocumentWorkspaceTabViewModel>? PromoteChildToRootRequested;
    public event EventHandler<(DocumentWorkspaceTabViewModel TargetPane, FileTreeNode FileNode, WorkspaceSplitOrientation Orientation)>? FileDroppedRequested;

    public DocumentWorkspaceTabViewModel(
        string tabKey,
        string projectName,
        string? projectId,
        WorkspaceTabViewModel initialDocument,
        bool isSplitChild = false,
        DocumentWorkspaceTabViewModel? parentPane = null,
        DocumentWorkspaceTabViewModel? rootTab = null)
        : base(
            tabKey,
            WorkspaceTabKind.DocumentWorkspace,
            "Document",
            initialDocument.Subtitle)
    {
        ProjectName = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        ProjectId = projectId;
        _document = initialDocument;
        IsSplitChild = isSplitChild;
        ParentPane = parentPane;
        RootTab = rootTab ?? this;
        if (!isSplitChild)
        {
            FocusedPane = this;
        }

        WireDocumentEvents(initialDocument);
    }

    public void UpdateProjectName(string projectName)
    {
        var normalized = string.IsNullOrWhiteSpace(projectName) ? "Workspace" : projectName.Trim();
        foreach (var pane in RootTab.EnumeratePanes())
        {
            pane.ProjectName = normalized;
            pane.OnPropertyChanged(nameof(ProjectName));
        }
    }

    public void NotifyPaneFocused()
    {
        RootTab.SetFocusedPane(this);
    }

    public void SetFocusedPane(DocumentWorkspaceTabViewModel target)
    {
        if (!ReferenceEquals(RootTab, this))
        {
            RootTab.SetFocusedPane(target);
            return;
        }

        FocusedPane = target;
        if (target.Document is AgentChatTabViewModel focusedChat)
        {
            focusedChat.MarkActive();
        }

        foreach (var pane in EnumeratePanes())
        {
            pane.IsPaneFocused = ReferenceEquals(pane, target);
            pane.OnPropertyChanged(nameof(ShowFocusedBorder));
        }
    }

    public DocumentWorkspaceTabViewModel? FindPaneByDocumentKey(string docKey)
    {
        return RootTab.EnumeratePanes().FirstOrDefault(p =>
            string.Equals(p.Document.TabKey, docKey, StringComparison.OrdinalIgnoreCase));
    }

    public void ReplaceDocument(WorkspaceTabViewModel newDocument)
    {
        if (ReferenceEquals(Document, newDocument))
        {
            return;
        }

        UnwireDocumentEvents(Document);
        Document.OnClosed();
        Document = newDocument;
        Subtitle = newDocument.Subtitle;
        WireDocumentEvents(newDocument);
        OnPropertyChanged(nameof(IsChatDocument));
        OnPropertyChanged(nameof(IsBrowserDocument));
        OnPropertyChanged(nameof(IsTeamOfficeDocument));
        OnPropertyChanged(nameof(TabAgentType));
        OnPropertyChanged(nameof(HasTabAgentLogo));
    }

    public void OpenOrReplaceInFocusedPane(WorkspaceTabViewModel newDocument)
    {
        if (FindPaneByDocumentKey(newDocument.TabKey) is { } existingPane)
        {
            RootTab.SetFocusedPane(existingPane);
            return;
        }

        var target = RootTab.FocusedPane ?? RootTab;
        if (target.IsDocumentDirty)
        {
            target.OpenInSplitPane(newDocument, WorkspaceSplitOrientation.Horizontal);
            return;
        }

        target.ReplaceDocument(newDocument);
        RootTab.SetFocusedPane(target);
    }

    public DocumentWorkspaceTabViewModel OpenInSplitPane(
        WorkspaceTabViewModel newDocument,
        WorkspaceSplitOrientation orientation = WorkspaceSplitOrientation.Horizontal)
    {
        if (FindPaneByDocumentKey(newDocument.TabKey) is { } existingPane)
        {
            RootTab.SetFocusedPane(existingPane);
            return existingPane;
        }

        if (SplitPaneDocument is not null)
        {
            return SplitPaneDocument.OpenInSplitPane(newDocument, orientation);
        }

        SplitPaneOrientation = orientation;
        var child = new DocumentWorkspaceTabViewModel(
            $"{TabKey}:split",
            ProjectName,
            ProjectId,
            newDocument,
            isSplitChild: true,
            parentPane: this,
            rootTab: RootTab);

        SplitPaneDocument = child;
        RootTab.SetFocusedPane(child);
        RefreshAllPaneStates();
        RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
        return child;
    }

    public DocumentWorkspaceTabViewModel? FindNeighborPane(string direction)
    {
        var horizontal = SplitPaneOrientation == WorkspaceSplitOrientation.Horizontal;
        if (direction is "right" && horizontal && SplitPaneDocument is not null)
        {
            return SplitPaneDocument;
        }

        if (direction is "down" && !horizontal && SplitPaneDocument is not null)
        {
            return SplitPaneDocument;
        }

        if (IsSplitChild && ParentPane is { } parent)
        {
            var parentHorizontal = parent.SplitPaneOrientation == WorkspaceSplitOrientation.Horizontal;
            if (direction is "left" && parentHorizontal)
            {
                return parent;
            }

            if (direction is "up" && !parentHorizontal)
            {
                return parent;
            }
        }

        return null;
    }

    public void FocusRelativePane(int delta)
    {
        var panes = RootTab.EnumeratePanes().ToList();
        if (panes.Count == 0)
        {
            return;
        }

        var current = RootTab.FocusedPane ?? RootTab;
        var index = panes.FindIndex(p => ReferenceEquals(p, current));
        if (index < 0)
        {
            index = 0;
        }

        var next = panes[(index + delta % panes.Count + panes.Count) % panes.Count];
        RootTab.SetFocusedPane(next);
    }

    public void RequestDropFile(FileTreeNode fileNode, WorkspaceSplitOrientation orientation)
    {
        if (fileNode.IsDirectory)
        {
            return;
        }

        RootTab.FileDroppedRequested?.Invoke(RootTab, (this, fileNode, orientation));
    }

    [RelayCommand]
    public void CloseCurrentPane()
    {
        if (IsSplitChild && ParentPane is not null)
        {
            ParentPane.CloseDirectChildPane();
            return;
        }

        if (SplitPaneDocument is not null)
        {
            var nextRoot = SplitPaneDocument;
            SplitPaneDocument = null;
            nextRoot.PromoteToRoot();
            PromoteChildToRootRequested?.Invoke(this, nextRoot);
            CloseSelfOnly();
            return;
        }

        RootTab.CloseTabRequested?.Invoke(RootTab, EventArgs.Empty);
    }

    public (DocumentWorkspaceTabViewModel? Parent, DocumentWorkspaceTabViewModel? NextChild, WorkspaceSplitOrientation Orientation, bool WasRootWithChild) DetachSelfForPopout()
    {
        var orientation = SplitPaneOrientation;
        if (IsSplitChild && ParentPane is not null)
        {
            var parent = ParentPane;
            var grandChild = SplitPaneDocument;
            var parentOrientation = parent.SplitPaneOrientation;
            SplitPaneDocument = null;
            ParentPane = null;

            if (grandChild is not null)
            {
                grandChild.ParentPane = parent;
                parent.SplitPaneDocument = grandChild;
            }
            else
            {
                parent.SplitPaneDocument = null;
            }

            IsSplitChild = false;
            RootTab = this;
            SetFocusedPane(this);
            parent.RootTab.SetFocusedPane(grandChild ?? parent);
            parent.RootTab.RefreshAllPaneStates();
            parent.RootTab.SplitPaneChanged?.Invoke(parent.RootTab, EventArgs.Empty);
            RefreshAllPaneStates();
            return (parent, grandChild, parentOrientation, false);
        }

        if (SplitPaneDocument is not null)
        {
            var nextRoot = SplitPaneDocument;
            SplitPaneDocument = null;
            nextRoot.PromoteToRoot();
            PromoteChildToRootRequested?.Invoke(this, nextRoot);
            IsSplitChild = false;
            ParentPane = null;
            RootTab = this;
            SetFocusedPane(this);
            RefreshAllPaneStates();
            return (nextRoot, null, orientation, true);
        }

        return (null, null, orientation, false);
    }

    public void ReattachToParentPane(DocumentWorkspaceTabViewModel parent, WorkspaceSplitOrientation orientation)
    {
        var currentTail = parent;
        while (currentTail.SplitPaneDocument is not null)
        {
            currentTail = currentTail.SplitPaneDocument;
        }

        currentTail.SplitPaneOrientation = orientation;
        IsSplitChild = true;
        ParentPane = currentTail;
        foreach (var pane in EnumeratePanes())
        {
            pane.RootTab = parent.RootTab;
        }
        currentTail.SplitPaneDocument = this;

        parent.RootTab.SetFocusedPane(this);
        parent.RootTab.RefreshAllPaneStates();
        parent.RootTab.SplitPaneChanged?.Invoke(parent.RootTab, EventArgs.Empty);
    }

    internal void PromoteToRoot()
    {
        IsSplitChild = false;
        ParentPane = null;
        foreach (var pane in EnumeratePanes())
        {
            pane.RootTab = this;
        }

        SetFocusedPane(this);
        RefreshAllPaneStates();
    }

    public void ApplyTheme(AppThemeMode theme)
    {
        foreach (var pane in EnumeratePanes())
        {
            if (pane.Document is MarkdownViewerTabViewModel md)
            {
                md.ApplyTheme(theme);
            }
            else if (pane.Document is TeamOfficeTabViewModel office)
            {
                office.UpdateTheme(theme);
            }
        }
    }

    public override void OnClosed()
    {
        if (SplitPaneDocument is not null)
        {
            var child = SplitPaneDocument;
            SplitPaneDocument = null;
            child.ParentPane = null;
            child.OnClosed();
        }

        CloseSelfOnly();
    }

    private void CloseDirectChildPane()
    {
        if (SplitPaneDocument is null)
        {
            return;
        }

        var child = SplitPaneDocument;
        child.ParentPane = null;

        if (child.SplitPaneDocument is not null)
        {
            var grandChild = child.SplitPaneDocument;
            child.SplitPaneDocument = null;
            grandChild.ParentPane = this;
            SplitPaneDocument = grandChild;
            child.CloseSelfOnly();

            RootTab.SetFocusedPane(grandChild);
            RefreshAllPaneStates();
            RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
            return;
        }

        SplitPaneDocument = null;
        child.CloseSelfOnly();
        RootTab.SetFocusedPane(this);
        RefreshAllPaneStates();
        RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
    }

    private void CloseSelfOnly()
    {
        UnwireDocumentEvents(Document);
        Document.OnClosed();
    }

    public IEnumerable<WorkspaceTabViewModel> EnumerateDocuments()
    {
        foreach (var pane in EnumeratePanes())
        {
            yield return pane.Document;
        }
    }

    public IEnumerable<DocumentWorkspaceTabViewModel> EnumeratePanes()
    {
        var current = this;
        while (current is not null)
        {
            yield return current;
            current = current.SplitPaneDocument;
        }
    }

    private void RefreshAllPaneStates()
    {
        foreach (var pane in RootTab.EnumeratePanes())
        {
            pane.OnPropertyChanged(nameof(ShowFocusedBorder));
        }
    }

    private void WireDocumentEvents(WorkspaceTabViewModel doc)
    {
        doc.PropertyChanged += OnInnerDocumentPropertyChanged;
        if (doc is GitHistoryTabViewModel history)
        {
            history.HostPane = this;
        }
    }

    private void UnwireDocumentEvents(WorkspaceTabViewModel doc)
    {
        doc.PropertyChanged -= OnInnerDocumentPropertyChanged;
        if (doc is GitHistoryTabViewModel history && ReferenceEquals(history.HostPane, this))
        {
            history.HostPane = null;
        }
    }

    private void OnInnerDocumentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Title) or nameof(Subtitle)
            or nameof(CodeViewerTabViewModel.IsDirty)
            or nameof(MarkdownViewerTabViewModel.IsDirty)
            or nameof(WebBrowserTabViewModel.IsDirty)
            or nameof(TabAgentType)
            or nameof(HasTabAgentLogo))
        {
            OnPropertyChanged(nameof(DocumentTitle));
            OnPropertyChanged(nameof(DocumentSubtitle));
            OnPropertyChanged(nameof(IsDocumentDirty));
            OnPropertyChanged(nameof(TabAgentType));
            OnPropertyChanged(nameof(HasTabAgentLogo));
        }
    }
}
