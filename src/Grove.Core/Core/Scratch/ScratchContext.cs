using System.Text;

namespace Grove.Core.Core.Scratch;

/// <summary>The additionalContext a new (non-resumed) agent session in a scratch folder starts with.</summary>
public static class ScratchContext
{
    // Same budget as the worktree handoff injected on session start.
    public const int MaxChars = 1800;
    private const int SoulMemoryChars = 1100;

    public static string? BuildSessionStartContext(string folder, bool isResume)
    {
        if (isResume)
        {
            return null;
        }

        var soul = Read(folder, ScratchFolder.SoulFileName);
        var memory = Read(folder, ScratchFolder.MemoryFileName);
        var conversation = Read(folder, ScratchFolder.ConversationFileName);

        var sb = new StringBuilder("[Grove 낙서장]\n");
        var perPart = SoulMemoryChars / 2;
        AppendSection(sb, "SOUL", soul, perPart);
        AppendSection(sb, "MEMORY", memory, perPart);

        var remaining = MaxChars - sb.Length - "\n## 최근 대화\n".Length;
        var recent = LastTurns(conversation, remaining);
        if (recent.Length > 0)
        {
            sb.Append("\n## 최근 대화\n").Append(recent);
        }

        var result = sb.ToString().Trim();
        return result.Length <= MaxChars ? result : result[..MaxChars].TrimEnd();
    }

    private static void AppendSection(StringBuilder sb, string title, string text, int limit)
    {
        if (text.Length == 0)
        {
            return;
        }

        sb.Append("\n## ").Append(title).Append('\n');
        sb.Append(text.Length <= limit ? text : text[..limit].TrimEnd() + "\n...").Append('\n');
    }

    /// <summary>Whole turns from the end that fit in the budget; the newest turn is cut from its start when it alone is too long.</summary>
    private static string LastTurns(string conversation, int budget)
    {
        if (conversation.Length == 0 || budget <= 0)
        {
            return string.Empty;
        }

        var turns = conversation.Replace("\r\n", "\n").Split("\n## ", StringSplitOptions.RemoveEmptyEntries)
            .Select(t => "## " + t.TrimStart('#', ' ').TrimEnd())
            .ToList();
        var picked = new List<string>();
        var used = 0;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var cost = turns[i].Length + 2;
            if (used + cost > budget)
            {
                break;
            }

            picked.Insert(0, turns[i]);
            used += cost;
        }

        if (picked.Count == 0)
        {
            var last = turns[^1];
            return last[^Math.Min(last.Length, budget)..];
        }

        return string.Join("\n\n", picked);
    }

    private static string Read(string folder, string fileName)
    {
        try
        {
            var path = ScratchFolder.MemoryPath(folder, fileName);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
