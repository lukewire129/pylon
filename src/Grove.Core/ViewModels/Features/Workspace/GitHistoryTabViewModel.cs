using System.Collections.ObjectModel;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Grove.Core.ViewModels.Features.Workspace;

/// <summary>Commit history card of one workspace folder: a table of commits; the selected one lists its files, a file opens its diff.</summary>
public sealed partial class GitHistoryTabViewModel : WorkspaceTabViewModel
{
    private const int MaxCount = 300;
    private readonly IGitService _git;
    private readonly IDiffService _diff;
    private readonly Action<GitFileChange, DiffDocument> _openDiff;
    private int _filesRequest;

    public string RepoPath { get; }
    public ObservableCollection<CommitHistoryItem> Commits { get; } = [];
    public ObservableCollection<CommitFileItem> SelectedFiles { get; } = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private CommitHistoryItem? _selectedCommit;

    public bool HasSelection => SelectedCommit is not null;

    /// <summary>
    /// The card pane showing this history. A file's diff opens beside it in the same card, so it lands
    /// where the history is — also when the card was popped out into its own window.
    /// </summary>
    public DocumentWorkspaceTabViewModel? HostPane { get; internal set; }

    private string DiffPaneKey => $"history-diff:{TabKey}";

    public static string KeyFor(string repoPath) => $"git-history:{WorkspacePath.Normalize(repoPath).ToLowerInvariant()}";

    public GitHistoryTabViewModel(string repoPath, string label, IGitService git, IDiffService diff, Action<GitFileChange, DiffDocument> openDiff)
        : base(KeyFor(repoPath), WorkspaceTabKind.GitHistory, $"커밋 기록 · {label}", repoPath)
    {
        RepoPath = repoPath;
        _git = git;
        _diff = diff;
        _openDiff = openDiff;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true;
        Message = null;
        try
        {
            var selectedHash = SelectedCommit?.Commit.Hash;
            var commits = await _git.GetCommitHistoryAsync(RepoPath, MaxCount);
            Commits.Clear();
            foreach (var commit in commits)
            {
                Commits.Add(new CommitHistoryItem(commit));
            }

            SelectedCommit = Commits.FirstOrDefault(c => c.Commit.Hash == selectedHash) ?? Commits.FirstOrDefault();
            if (Commits.Count == 0)
            {
                Message = "커밋 기록이 없습니다.";
            }
        }
        catch (Exception ex)
        {
            Message = $"커밋 기록을 불러오지 못했습니다: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSelectedCommitChanged(CommitHistoryItem? value)
    {
        _ = LoadFilesAsync(value);
    }

    private async Task LoadFilesAsync(CommitHistoryItem? item)
    {
        var request = ++_filesRequest;
        SelectedFiles.Clear();
        if (item is null)
        {
            return;
        }

        try
        {
            var files = await _git.GetCommitFilesAsync(RepoPath, item.Commit.Hash);
            if (request != _filesRequest)
            {
                return; // another commit was selected meanwhile
            }

            foreach (var file in files)
            {
                SelectedFiles.Add(new CommitFileItem(item, file));
            }
        }
        catch (Exception ex)
        {
            Message = $"커밋 파일 목록을 불러오지 못했습니다: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenFileAsync(CommitFileItem? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            var commit = item.Owner.Commit;
            var pair = await _git.GetCommitFileDiffAsync(RepoPath, commit.Hash, item.File);
            var label = $"{commit.ShortHash} · {commit.Subject}";
            var document = _diff.BuildDiff(item.File.Path, label, pair.OldContent, pair.NewContent);
            if (HostPane is { } host)
            {
                ShowDiffBeside(host, item.File.Path, document);
                return;
            }

            var change = new GitFileChange(
                item.File.Path,
                Path.Combine(RepoPath, item.File.Path.Replace('/', Path.DirectorySeparatorChar)),
                item.File.StatusCode,
                label,
                0,
                0,
                IsVirtual: false,
                WorktreeId: string.Empty);
            _openDiff(change, document);
        }
        catch (Exception ex)
        {
            Message = $"Diff를 불러오지 못했습니다: {ex.Message}";
        }
    }

    /// <summary>One diff pane next to the history: the first file opens it on the right, later ones replace its content.</summary>
    private void ShowDiffBeside(DocumentWorkspaceTabViewModel host, string path, DiffDocument document)
    {
        var diffTab = new GitDiffTabViewModel(DiffPaneKey, Path.GetFileName(path), document) { ProjectId = ProjectId };
        if (host.FindPaneByDocumentKey(DiffPaneKey) is { } pane)
        {
            if (pane.Document is GitDiffTabViewModel previous)
            {
                diffTab.IsSideBySide = previous.IsSideBySide;
            }

            pane.ReplaceDocument(diffTab);
            host.RootTab.SetFocusedPane(pane);
            return;
        }

        host.OpenInSplitPane(diffTab, WorkspaceSplitOrientation.Horizontal);
    }
}

public sealed class CommitHistoryItem
{
    public CommitHistoryItem(GitCommitInfo commit)
    {
        Commit = commit;
    }

    public GitCommitInfo Commit { get; }
    public bool HasRefs => Commit.Refs.Count > 0;
    public string RefsText => string.Join("  ", Commit.Refs);
    public string DateText => FormatAge(DateTimeOffset.Now - Commit.Date);
    public string FullDateText => Commit.Date.LocalDateTime.ToString("yyyy-MM-dd HH:mm");

    public static string FormatAge(TimeSpan age) => age.TotalMinutes switch
    {
        < 1 => "방금",
        < 60 => $"{(int)age.TotalMinutes}분 전",
        < 60 * 24 => $"{(int)age.TotalHours}시간 전",
        < 60 * 24 * 30 => $"{(int)age.TotalDays}일 전",
        < 60 * 24 * 365 => $"{(int)(age.TotalDays / 30)}개월 전",
        _ => $"{(int)(age.TotalDays / 365)}년 전"
    };
}

public sealed record CommitFileItem(CommitHistoryItem Owner, GitCommitFile File)
{
    public string DisplayPath => File.OldPath is null ? File.Path : $"{File.OldPath} → {File.Path}";
}
