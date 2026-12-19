namespace Pylon.Core.Terminal;

/// <summary>
/// Clipboard / burst paste encoding for a ConPTY pane. Multi-line text is normalised to CR
/// (the way a real terminal paste arrives) and, when the program asked for bracketed paste,
/// wrapped in CSI 200~/201~ so the inner TUI treats it as one block instead of submitting
/// every line.
/// </summary>
public static class TerminalPaste
{
    public const string BeginMarker = "\x1b[200~";
    public const string EndMarker = "\x1b[201~";

    /// <summary>
    /// Strip nested paste markers and turn CR/LF into CR. Empty input stays empty.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var stripped = text.Replace(BeginMarker, string.Empty, StringComparison.Ordinal)
            .Replace(EndMarker, string.Empty, StringComparison.Ordinal);
        return stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\n', '\r');
    }

    /// <summary>
    /// Encode a paste for the focused pane. Bracketed mode wraps the block; otherwise the
    /// normalised text is sent as one write so a paste cannot interleave with keystrokes.
    /// A lone Enter is never encoded here — callers keep using <see cref="TerminalKeys"/>.
    /// </summary>
    public static string Encode(string? text, bool bracketedPaste)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        return bracketedPaste ? BeginMarker + normalized + EndMarker : normalized;
    }

    public static bool IsMultiline(string? text) =>
        !string.IsNullOrEmpty(text) && (text.Contains('\n') || text.Contains('\r'));
}
