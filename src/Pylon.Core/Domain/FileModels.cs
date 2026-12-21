using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Pylon.Core.Domain;

public sealed partial class FileTreeNode : ObservableObject
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required bool IsDirectory { get; init; }
    public required bool IsVirtual { get; init; }
    public bool IsPlaceholder { get; init; }
    public string Extension { get; init; } = string.Empty;
    public string? WorktreeId { get; init; }
    public ObservableCollection<FileTreeNode> Children { get; init; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    public bool HasUnloadedChildren { get; set; }
    public bool IsLoadingChildren { get; set; }

    public static FileTreeNode CreatePlaceholder() => new()
    {
        Name = "불러오는 중...",
        FullPath = string.Empty,
        RelativePath = string.Empty,
        IsDirectory = false,
        IsVirtual = true,
        IsPlaceholder = true
    };

    public override string ToString() => Name;
}

public sealed record GitFileChange(
    string RelativePath,
    string FullPath,
    string StatusCode,
    string StatusLabel,
    int Additions,
    int Deletions,
    bool IsVirtual,
    string WorktreeId,
    bool IsStaged = false);

public enum DiffLineKind
{
    Unchanged,
    Inserted,
    Deleted,
    Modified,
    Imaginary
}

public sealed record DiffLineItem(
    int? OldLineNumber,
    int? NewLineNumber,
    string Prefix,
    string Text,
    DiffLineKind Kind);

public sealed record SideBySideDiffRow(
    int? OldLineNumber,
    string OldText,
    DiffLineKind OldKind,
    int? NewLineNumber,
    string NewText,
    DiffLineKind NewKind);

public sealed record DiffDocument(
    string FilePath,
    string StatusLabel,
    int Additions,
    int Deletions,
    IReadOnlyList<DiffLineItem> UnifiedLines,
    IReadOnlyList<SideBySideDiffRow> SideBySideRows);

public sealed record FileReadResult(
    string Content,
    bool IsReadOnly = false,
    string? ReadOnlyReason = null);

public enum HarnessTreeLoadState
{
    Loaded,
    NotConfigured,
    FolderNotFound,
    Empty,
    Error
}

public sealed class HarnessTreeNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required bool IsDirectory { get; init; }
    public string Extension { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public bool IsSystemFile { get; init; }
    public bool IsCoreDocument { get; init; }
    public List<HarnessTreeNode> Children { get; init; } = [];

    public bool IsMarkdown => !IsDirectory && string.Equals(Extension, ".md", StringComparison.OrdinalIgnoreCase);

    public string SizeDisplayText
    {
        get
        {
            if (IsDirectory)
            {
                return Children.Count == 0 ? "비어 있음" : $"{Children.Count}개 항목";
            }

            if (SizeBytes < 1024)
            {
                return $"{SizeBytes} B";
            }

            if (SizeBytes < 1024 * 1024)
            {
                return $"{SizeBytes / 1024.0:0.#} KB";
            }

            return $"{SizeBytes / (1024.0 * 1024.0):0.#} MB";
        }
    }

    public string BadgeText
    {
        get
        {
            if (IsSystemFile)
            {
                return "시스템";
            }

            if (IsCoreDocument)
            {
                return "핵심";
            }

            return string.Empty;
        }
    }

    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);

    public override string ToString() => Name;
}

public sealed record HarnessTreeLoadResult(
    string RootPath,
    HarnessTreeLoadState State,
    IReadOnlyList<HarnessTreeNode> Nodes,
    int TotalFileCount,
    int TotalDirectoryCount,
    string? ErrorMessage = null);

public sealed record HarnessEntryCreateResult(
    bool Succeeded,
    string Message,
    HarnessTreeNode? CreatedNode = null);
