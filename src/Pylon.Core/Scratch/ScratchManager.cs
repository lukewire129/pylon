using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

public sealed record ScratchPadSummary(
    string Name,
    string FolderName,
    string Path,
    bool Pinned,
    string Agent,
    DateTimeOffset CreatedAt);

public sealed record ScratchResolveResult(
    ScratchPadSummary? Match,
    IReadOnlyList<ScratchPadSummary> AmbiguousMatches,
    string? Error)
{
    public bool Succeeded => Match is not null && Error is null;
}

/// <summary>
/// Shared operations for managing scratch pads (and pinned assistant bots) from the CLI without duplicating
/// folder-format or harness rules.
/// </summary>
public static class ScratchManager
{
    public static readonly IReadOnlyList<string> SupportedAgents = ["claude", "agy", "grok"];

    public static string? NormalizeAgent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "claude" or "claude-code" => "claude",
            "agy" or "antigravity" or "antigravity-cli" => "agy",
            "grok" => "grok",
            _ => null
        };
    }

    public static IReadOnlyList<ScratchPadSummary> List(string scratchRoot, bool pinnedOnly = false)
    {
        var items = new List<ScratchPadSummary>();
        foreach (var folder in ScratchFolder.Scan(scratchRoot))
        {
            var info = ScratchFolder.ReadInfo(folder);
            var pinned = info?.Pinned == true;
            if (pinnedOnly && !pinned)
            {
                continue;
            }

            var folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var displayName = ScratchFolder.DisplayName(folder);
            var agent = string.IsNullOrWhiteSpace(info?.Agent) ? "claude" : info.Agent;
            var createdAt = info?.CreatedAt ?? DateTimeOffset.MinValue;
            items.Add(new ScratchPadSummary(displayName, folderName, WorkspacePath.Normalize(folder), pinned, agent, createdAt));
        }

        return items
            .OrderByDescending(i => i.Pinned)
            .ThenByDescending(i => i.FolderName, StringComparer.Ordinal)
            .ToList();
    }

    public static ScratchResolveResult Resolve(string scratchRoot, string query)
    {
        var trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new ScratchResolveResult(null, [], "대상 낙서 이름, 폴더명, 또는 경로를 지정해 주세요.");
        }

        var all = List(scratchRoot);
        if (all.Count == 0)
        {
            return new ScratchResolveResult(null, [], $"낙서 '{trimmed}'을(를) 찾을 수 없습니다.");
        }

        // 1. Exact full path match
        if (Path.IsPathFullyQualified(trimmed))
        {
            var normQuery = WorkspacePath.Normalize(trimmed);
            var pathMatch = all.FirstOrDefault(i => WorkspacePath.IsSame(i.Path, normQuery));
            if (pathMatch is not null)
            {
                return new ScratchResolveResult(pathMatch, [], null);
            }
        }

        // 2. Exact folder name match (timestamp folder names are unique)
        var folderMatch = all.FirstOrDefault(i => string.Equals(i.FolderName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (folderMatch is not null)
        {
            return new ScratchResolveResult(folderMatch, [], null);
        }

        // 3. Exact display name match (pinned bot name)
        var nameMatches = all.Where(i => string.Equals(i.Name, trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (nameMatches.Count == 1)
        {
            return new ScratchResolveResult(nameMatches[0], [], null);
        }

        if (nameMatches.Count > 1)
        {
            return new ScratchResolveResult(null, nameMatches, $"'{trimmed}' 이름의 낙서가 여러 개입니다. 폴더명이나 전체 경로로 지정해 주세요.");
        }

        return new ScratchResolveResult(null, [], $"낙서 '{trimmed}'을(를) 찾을 수 없습니다.");
    }

    public static ScratchPadSummary Create(
        string scratchRoot,
        string? pinName = null,
        string? agent = null,
        string? soulContent = null,
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null,
        DateTimeOffset? now = null)
    {
        var normalizedAgent = NormalizeAgent(agent) ?? "claude";
        var folder = ScratchFolder.Create(scratchRoot, now, normalizedAgent);
        if (!string.IsNullOrWhiteSpace(pinName))
        {
            ScratchFolder.Pin(folder, pinName.Trim());
        }

        if (soulContent is not null)
        {
            File.WriteAllText(
                ScratchFolder.MemoryPath(folder, ScratchFolder.SoulFileName),
                soulContent,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        RefreshHarnesses(scratchRoot, workspaces);
        return Describe(folder);
    }

    public static ScratchPadSummary Pin(
        string scratchRoot,
        string folder,
        string name,
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null)
    {
        ScratchFolder.Pin(folder, name.Trim());
        RefreshHarnesses(scratchRoot, workspaces);
        return Describe(folder);
    }

    public static ScratchPadSummary Unpin(
        string scratchRoot,
        string folder,
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null,
        string? dailyCleanupStorePath = null)
    {
        ScratchFolder.Unpin(folder);
        try
        {
            new DailyMemoryCleanupStore(dailyCleanupStorePath ?? DailyMemoryCleanup.StoreFilePath).Remove(folder);
        }
        catch
        {
            // Sidecar cleanup is best-effort; the scheduler also drops unpinned folders.
        }

        RefreshHarnesses(scratchRoot, workspaces);
        return Describe(folder);
    }

    /// <summary>
    /// Deletes a scratch pad folder under <paramref name="scratchRoot"/>.
    /// Refuses pinned pads unless <paramref name="force"/> is true, and refuses folders outside <paramref name="scratchRoot"/>.
    /// </summary>
    public static (bool Removed, string? Error) Remove(
        string scratchRoot,
        string folder,
        bool force = false,
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null,
        string? dailyCleanupStorePath = null)
    {
        if (!ScratchFolder.IsScratch(folder))
        {
            return (false, $"유효한 낙서 폴더가 아닙니다: {folder}");
        }

        if (!ScratchFolder.IsDirectlyUnder(folder, scratchRoot))
        {
            return (false, $"낙서장 루트({scratchRoot}) 아래에 있는 폴더만 삭제할 수 있습니다: {folder}");
        }

        if (ScratchFolder.IsPinned(folder) && !force)
        {
            var displayName = ScratchFolder.DisplayName(folder);
            return (false, $"고정된 비서봇 '{displayName}'은(는) 먼저 'pylon scratch unpin'하거나 --force 옵션을 지정해야 삭제할 수 있습니다.");
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                break;
            }
            catch (Exception ex) when (attempt >= 4)
            {
                return (false, $"낙서 폴더를 삭제하지 못했습니다: {ex.Message}");
            }
            catch
            {
                Thread.Sleep(250);
            }
        }

        try
        {
            new DailyMemoryCleanupStore(dailyCleanupStorePath ?? DailyMemoryCleanup.StoreFilePath).Remove(folder);
        }
        catch
        {
            // Sidecar cleanup is best-effort after the folder is gone.
        }

        RefreshHarnesses(scratchRoot, workspaces);
        return (true, null);
    }

    public static void RefreshHarnesses(string scratchRoot, IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null)
    {
        var folders = ScratchFolder.Scan(scratchRoot);
        var pinnedEntries = folders
            .Where(ScratchFolder.IsPinned)
            .Select(f => new ScratchWorkspaceEntry(ScratchFolder.DisplayName(f), WorkspacePath.Normalize(f)))
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        foreach (var folder in folders)
        {
            try
            {
                var others = pinnedEntries.Where(e => !WorkspacePath.IsSame(e.RootPath, folder)).ToList();
                ScratchFolder.WriteHarness(folder, workspaces, others);
            }
            catch
            {
                // Best-effort refresh across scratch pads.
            }
        }
    }

    private static ScratchPadSummary Describe(string folder)
    {
        var info = ScratchFolder.ReadInfo(folder);
        var folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new ScratchPadSummary(
            ScratchFolder.DisplayName(folder),
            folderName,
            WorkspacePath.Normalize(folder),
            info?.Pinned == true,
            string.IsNullOrWhiteSpace(info?.Agent) ? "claude" : info.Agent,
            info?.CreatedAt ?? DateTimeOffset.MinValue);
    }
}
