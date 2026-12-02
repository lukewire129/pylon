using AgentIde.Core.Core.Domain;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace AgentIde.Core.Core.Services;

public interface IDiffService
{
    DiffDocument BuildDiff(
        string filePath,
        string statusLabel,
        string oldText,
        string newText);
}

public sealed class DiffService : IDiffService
{
    public DiffDocument BuildDiff(
        string filePath,
        string statusLabel,
        string oldText,
        string newText)
    {
        var safeOld = oldText ?? string.Empty;
        var safeNew = newText ?? string.Empty;

        var inlineModel = InlineDiffBuilder.Diff(safeOld, safeNew, ignoreWhiteSpace: false);
        var sideBySideModel = SideBySideDiffBuilder.Diff(safeOld, safeNew, ignoreWhiteSpace: false);

        var unifiedLines = new List<DiffLineItem>(inlineModel.Lines.Count);
        var oldLineNum = 0;
        var newLineNum = 0;
        var additions = 0;
        var deletions = 0;

        foreach (var line in inlineModel.Lines)
        {
            switch (line.Type)
            {
                case ChangeType.Inserted:
                    newLineNum++;
                    additions++;
                    unifiedLines.Add(new DiffLineItem(
                        null,
                        newLineNum,
                        "+",
                        line.Text ?? string.Empty,
                        DiffLineKind.Inserted));
                    break;

                case ChangeType.Deleted:
                    oldLineNum++;
                    deletions++;
                    unifiedLines.Add(new DiffLineItem(
                        oldLineNum,
                        null,
                        "-",
                        line.Text ?? string.Empty,
                        DiffLineKind.Deleted));
                    break;

                default:
                    oldLineNum++;
                    newLineNum++;
                    unifiedLines.Add(new DiffLineItem(
                        oldLineNum,
                        newLineNum,
                        " ",
                        line.Text ?? string.Empty,
                        DiffLineKind.Unchanged));
                    break;
            }
        }

        var rowCount = Math.Max(
            sideBySideModel.OldText.Lines.Count,
            sideBySideModel.NewText.Lines.Count);
        var sideBySideRows = new List<SideBySideDiffRow>(rowCount);

        for (var i = 0; i < rowCount; i++)
        {
            var oldPiece = i < sideBySideModel.OldText.Lines.Count
                ? sideBySideModel.OldText.Lines[i]
                : null;
            var newPiece = i < sideBySideModel.NewText.Lines.Count
                ? sideBySideModel.NewText.Lines[i]
                : null;

            sideBySideRows.Add(new SideBySideDiffRow(
                oldPiece?.Position,
                oldPiece?.Text ?? string.Empty,
                MapChangeType(oldPiece?.Type),
                newPiece?.Position,
                newPiece?.Text ?? string.Empty,
                MapChangeType(newPiece?.Type)));
        }

        return new DiffDocument(
            filePath,
            statusLabel,
            additions,
            deletions,
            unifiedLines,
            sideBySideRows);
    }

    private static DiffLineKind MapChangeType(ChangeType? changeType)
    {
        return changeType switch
        {
            ChangeType.Inserted => DiffLineKind.Inserted,
            ChangeType.Deleted => DiffLineKind.Deleted,
            ChangeType.Modified => DiffLineKind.Modified,
            ChangeType.Imaginary => DiffLineKind.Imaginary,
            _ => DiffLineKind.Unchanged
        };
    }
}
