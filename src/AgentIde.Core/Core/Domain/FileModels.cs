namespace AgentIde.Core.Core.Domain;

public sealed class FileTreeNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required string RelativePath { get; init; }
    public required bool IsDirectory { get; init; }
    public required bool IsVirtual { get; init; }
    public string Extension { get; init; } = string.Empty;
    public string? WorktreeId { get; init; }
    public List<FileTreeNode> Children { get; init; } = [];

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
    string WorktreeId);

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
