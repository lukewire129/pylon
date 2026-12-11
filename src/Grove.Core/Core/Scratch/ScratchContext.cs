using System.Text;

namespace Grove.Core.Core.Scratch;

/// <summary>The additionalContext a new (non-resumed) agent session in a scratch folder starts with: SOUL and MEMORY.</summary>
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

        var sb = new StringBuilder("[Grove 낙서장]\n");
        var perPart = SoulMemoryChars / 2;
        AppendSection(sb, "SOUL", soul, perPart);
        AppendSection(sb, "MEMORY", memory, perPart);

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
