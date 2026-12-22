using ICSharpCode.AvalonEdit;

namespace Pylon.Adapters;

/// <summary>
/// Updates an AvalonEdit <see cref="TextEditor"/> in-place while preserving scroll offsets,
/// caret offset, and selection during live external file reloads.
/// </summary>
public static class AvalonEditTextSync
{
    public static void SetText(TextEditor editor, string? text, bool preserveViewport)
    {
        var nextText = text ?? string.Empty;
        if (string.Equals(editor.Text, nextText, StringComparison.Ordinal))
        {
            return;
        }

        if (!preserveViewport || editor.Document is null)
        {
            editor.Text = nextText;
            return;
        }

        var verticalOffset = editor.VerticalOffset;
        var horizontalOffset = editor.HorizontalOffset;
        var caretOffset = editor.CaretOffset;
        var selectionStart = editor.SelectionStart;
        var selectionLength = editor.SelectionLength;

        editor.Document.BeginUpdate();
        try
        {
            editor.Document.Replace(0, editor.Document.TextLength, nextText);
        }
        finally
        {
            editor.Document.EndUpdate();
        }

        var newLength = editor.Document.TextLength;
        editor.CaretOffset = Math.Clamp(caretOffset, 0, newLength);
        if (selectionLength > 0)
        {
            var clampedStart = Math.Clamp(selectionStart, 0, newLength);
            var clampedLength = Math.Clamp(selectionLength, 0, newLength - clampedStart);
            if (clampedLength > 0)
            {
                editor.Select(clampedStart, clampedLength);
            }
        }

        editor.ScrollToHorizontalOffset(horizontalOffset);
        editor.ScrollToVerticalOffset(verticalOffset);
    }
}
