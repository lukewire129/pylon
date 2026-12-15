using Pylon.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Workspace;

public sealed partial class GitDiffTabViewModel : WorkspaceTabViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiffSummary))]
    private DiffDocument _document;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnified))]
    private bool _isSideBySide;

    public bool IsUnified => !IsSideBySide;

    public string DiffSummary => $"+{Document.Additions}  -{Document.Deletions} · {Document.StatusLabel}";

    /// <summary>
    /// Source change metadata for live working-tree diffs (null for historical commit diffs).
    /// </summary>
    public GitFileChange? SourceChange { get; private set; }

    /// <summary>
    /// Normalized repository/worktree root path for live working-tree diffs.
    /// </summary>
    public string? RootPath { get; }

    public bool IsLiveWorktreeDiff => SourceChange is not null && !string.IsNullOrWhiteSpace(RootPath);

    public GitDiffTabViewModel(
        string tabKey,
        string fileName,
        DiffDocument document,
        GitFileChange? sourceChange = null,
        string? rootPath = null)
        : base(tabKey, WorkspaceTabKind.GitDiff, $"Diff · {fileName}", document.FilePath)
    {
        _document = document;
        SourceChange = sourceChange;
        RootPath = string.IsNullOrWhiteSpace(rootPath) ? null : rootPath.Trim();
    }

    public void UpdateDocument(DiffDocument document, GitFileChange? updatedChange = null)
    {
        Document = document;
        if (updatedChange is not null)
        {
            SourceChange = updatedChange;
        }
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
