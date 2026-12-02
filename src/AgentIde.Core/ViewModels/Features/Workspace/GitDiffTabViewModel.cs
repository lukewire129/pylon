using AgentIde.Core.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class GitDiffTabViewModel : WorkspaceTabViewModel
{
    public DiffDocument Document { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnified))]
    private bool _isSideBySide;

    public bool IsUnified => !IsSideBySide;

    public string DiffSummary => $"+{Document.Additions}  -{Document.Deletions} · {Document.StatusLabel}";

    public GitDiffTabViewModel(
        string tabKey,
        string fileName,
        DiffDocument document)
        : base(tabKey, WorkspaceTabKind.GitDiff, $"Diff · {fileName}", document.FilePath)
    {
        Document = document;
    }

    [RelayCommand]
    private void SetUnifiedMode()
    {
        IsSideBySide = false;
    }

    [RelayCommand]
    private void SetSideBySideMode()
    {
        IsSideBySide = true;
    }
}
