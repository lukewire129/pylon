using System.Text;
using System.Text.Json;

namespace Pylon.Core.Plugins.SafetyScan;

/// <summary>
/// Picks out the parts of <c>~/.claude.json</c> that configure something to run. Most of that file is
/// Claude's own state (caches, per-project counters, account details), and reading all of it as text
/// would report that state instead of the configuration.
/// A section is a property named <c>mcpServers</c> or <c>hooks</c>, at any depth, with its whole value:
/// the user-scope servers at the top, the per-project servers under <c>projects</c>, and hooks stored
/// in either place. Nothing else in the file is inspected.
/// Each section carries the line it starts on, so a finding points at the real file.
/// </summary>
public static class SafetyScanSections
{
    /// <summary>
    /// False when the text is not one JSON object. No section can be told apart then, and the caller
    /// treats the file like any other.
    /// </summary>
    public static bool TryFind(string text, out IReadOnlyList<SafetyScanSection> sections)
    {
        var found = new List<SafetyScanSection>();
        sections = found;

        // Offsets below are in these bytes. A byte order mark is not part of the document.
        var skip = text.Length > 0 && text[0] == '﻿' ? 1 : 0;
        var bytes = Encoding.UTF8.GetBytes(text, skip, text.Length - skip);
        var reader = new Utf8JsonReader(
            bytes,
            new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 256
            });

        var line = 1;
        var counted = 0;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName
                    || !(reader.ValueTextEquals("mcpServers"u8) || reader.ValueTextEquals("hooks"u8)))
                {
                    continue;
                }

                // From the opening quote of the name to the end of its value. Skipping the value also
                // keeps a section from being reported again from inside itself.
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                var end = (int)reader.BytesConsumed;

                line += CountLineBreaks(bytes, counted, start);
                counted = start;
                found.Add(new SafetyScanSection(line, Encoding.UTF8.GetString(bytes, start, end - start)));
            }
        }
        catch (JsonException)
        {
            found.Clear();
            return false;
        }

        return true;
    }

    /// <summary>Counts the way the rules do: CRLF, a lone CR, and LF are each one line break.</summary>
    private static int CountLineBreaks(byte[] bytes, int from, int to)
    {
        var count = 0;
        for (var i = from; i < to; i++)
        {
            if (bytes[i] == (byte)'\n' || (bytes[i] == (byte)'\r' && (i + 1 >= bytes.Length || bytes[i + 1] != (byte)'\n')))
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>One section of the file: the line its name is on, and the text from that name to the end of its value.</summary>
public sealed record SafetyScanSection(int Line, string Text);
