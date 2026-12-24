using System.Text;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

/// <summary>The additionalContext a new (non-resumed) agent session in a scratch folder starts with: SOUL, MEMORY, and automations.</summary>
public static class ScratchContext
{
    // Same budget as the worktree handoff injected on session start.
    public const int MaxChars = 1800;
    private const int SoulMemoryChars = 1100;
    private const int AutomationSummaryChars = 420;

    public static string? BuildSessionStartContext(string folder, bool isResume, string? automationsRoot = null)
    {
        if (isResume)
        {
            return null;
        }

        var soul = Read(folder, ScratchFolder.SoulFileName);
        var memory = Read(folder, ScratchFolder.MemoryFileName);

        var sb = new StringBuilder("[Pylon 낙서장]\n");
        var perPart = SoulMemoryChars / 2;
        AppendSection(sb, "SOUL", soul, perPart);
        AppendSection(sb, "MEMORY", memory, perPart);
        AppendSection(sb, "자동화", BuildAutomationSummary(folder, automationsRoot), AutomationSummaryChars);

        var result = sb.ToString().Trim();
        return result.Length <= MaxChars ? result : result[..MaxChars].TrimEnd();
    }

    private static string BuildAutomationSummary(string folder, string? automationsRoot)
    {
        if (!ScratchFolder.IsPinned(folder))
        {
            return string.Empty;
        }

        var root = string.IsNullOrWhiteSpace(automationsRoot)
            ? PylonPaths.DefaultAutomationsDirectory
            : automationsRoot;
        var standalone = AutomationFiles.ScanStandalone(root)
            .Where(a => !string.IsNullOrWhiteSpace(a.BotFolder) && WorkspacePath.IsSame(a.BotFolder, folder))
            .ToList();
        var legacy = AutomationFiles.Scan(folder);
        var automations = standalone.Concat(legacy).ToList();
        if (automations.Count == 0)
        {
            return $"연결된 자동화 없음 (요청 시 `{root}`에 `<이름>.md` 작성)";
        }

        var lines = automations.Select(a => a.IsValid
            ? $"- {a.Name} ({a.Schedule.Describe()}{(a.RunsInWorkspace ? $", workspace={a.Workspace}" : string.Empty)})"
            : $"- {a.Name} (오류: {a.Error})");
        return string.Join("\n", lines);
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
