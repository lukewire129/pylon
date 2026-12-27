using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.Scratch;

/// <summary>Contents of .memory/bot.json. The folder is the source of truth: a restored folder is a bot again.</summary>
public sealed record ScratchBotInfo(
    string? Name,
    bool Pinned,
    string Agent,
    DateTimeOffset CreatedAt,
    bool DailyMemoryCleanup = false,
    string? DailyMemoryCleanupAt = null);

/// <summary>The scratch-pad folder format: creating, recognizing and scanning folders, and the files Pylon writes into them.</summary>
public static class ScratchFolder
{
    public const string MemoryDirectoryName = ".memory";
    public const string BotFileName = "bot.json";
    public const string SoulFileName = "SOUL.md";
    public const string MemoryFileName = "MEMORY.md";
    public const string AgentsInstructionsFileName = "AGENTS.md";
    internal const string LegacyClaudeInstructionsFileName = "CLAUDE.md";
    internal const string LegacyGeminiInstructionsFileName = "GEMINI.md";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, object> InfoLocks = new(StringComparer.OrdinalIgnoreCase);

    private static object GetInfoLock(string path) =>
        InfoLocks.GetOrAdd(WorkspacePath.Normalize(path), static _ => new object());

    public static string ResolveRoot(string? configuredRoot)
        => string.IsNullOrWhiteSpace(configuredRoot) ? PylonPaths.DefaultScratchDirectory : configuredRoot.Trim();

    public static string MemoryPath(string folder, string fileName) => Path.Combine(folder, MemoryDirectoryName, fileName);

    public static bool IsScratch(string? folder)
        => !string.IsNullOrWhiteSpace(folder) && File.Exists(MemoryPath(folder, BotFileName));

    /// <summary>Only a folder directly under the scratch root may be deleted as a scratch pad.</summary>
    public static bool IsDirectlyUnder(string folder, string root)
        => WorkspacePath.IsSame(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))), root);

    public static string Create(string root, DateTimeOffset? now = null, string? agent = null)
    {
        var stamp = now ?? DateTimeOffset.Now;
        var folder = Path.Combine(root, PylonPaths.GenerateTimestampFolderName(stamp));
        // Two clicks inside the same millisecond would share a name.
        while (Directory.Exists(folder))
        {
            stamp = stamp.AddMilliseconds(1);
            folder = Path.Combine(root, PylonPaths.GenerateTimestampFolderName(stamp));
        }

        var normalizedAgent = string.IsNullOrWhiteSpace(agent) ? "claude" : agent.Trim().ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(folder, MemoryDirectoryName));
        WriteInfo(folder, new ScratchBotInfo(null, false, normalizedAgent, stamp));
        WriteHarness(folder);
        return folder;
    }

    /// <summary>Rewrites AGENTS.md (Pylon-owned), removes legacy CLAUDE.md/GEMINI.md duplicates, and creates SOUL.md/MEMORY.md only when missing (user/agent-owned).</summary>
    public static void WriteHarness(
        string folder,
        IReadOnlyList<ScratchWorkspaceEntry>? workspaces = null,
        IReadOnlyList<ScratchWorkspaceEntry>? otherScratchPads = null)
    {
        Directory.CreateDirectory(Path.Combine(folder, MemoryDirectoryName));
        var instructions = ScratchTemplates.BuildAgentInstructions(workspaces, otherScratchPads, currentBotFolder: folder);
        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(Path.Combine(folder, AgentsInstructionsFileName), instructions, utf8);
        DeleteIfExists(Path.Combine(folder, LegacyClaudeInstructionsFileName));
        DeleteIfExists(Path.Combine(folder, LegacyGeminiInstructionsFileName));

        var soul = MemoryPath(folder, SoulFileName);
        if (!File.Exists(soul))
        {
            File.WriteAllText(soul, ScratchTemplates.DefaultSoul, utf8);
        }

        var memory = MemoryPath(folder, MemoryFileName);
        if (!File.Exists(memory))
        {
            File.WriteAllText(memory, ScratchTemplates.EmptyMemory, utf8);
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Reads <c>.memory/bot.json</c>. Returns <see langword="true"/> when the file is genuinely absent
    /// (<paramref name="info"/> is <see langword="null"/>) or parsed cleanly, and <see langword="false"/>
    /// when reading or parsing fails (for example, due to a transient file lock or corrupt JSON).
    /// </summary>
    public static bool TryReadInfo(string folder, out ScratchBotInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return true;
        }

        var path = MemoryPath(folder, BotFileName);
        lock (GetInfoLock(path))
        {
            if (!File.Exists(path))
            {
                return true;
            }

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                info = JsonSerializer.Deserialize<ScratchBotInfo>(reader.ReadToEnd(), JsonOptions);
                return info is not null;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    public static ScratchBotInfo? ReadInfo(string folder) =>
        TryReadInfo(folder, out var info) ? info : null;

    public static void WriteInfo(string folder, ScratchBotInfo info)
    {
        var path = MemoryPath(folder, BotFileName);
        lock (GetInfoLock(path))
        {
            AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(info, JsonOptions));
        }
    }

    public static void Pin(string folder, string name, bool dailyMemoryCleanup = false, string? dailyMemoryCleanupAt = null)
    {
        var info = ReadInfo(folder) ?? new ScratchBotInfo(null, false, "claude", DateTimeOffset.Now);
        WriteInfo(folder, info with
        {
            Name = name.Trim(),
            Pinned = true,
            DailyMemoryCleanup = dailyMemoryCleanup,
            DailyMemoryCleanupAt = dailyMemoryCleanup
                ? DailyMemoryCleanup.NormalizeTime(dailyMemoryCleanupAt)
                : info.DailyMemoryCleanupAt
        });
    }

    /// <summary>Updates the display name of an already-pinned scratch pad in .memory/bot.json.</summary>
    public static bool Rename(string folder, string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (ReadInfo(folder) is not { Pinned: true } info)
        {
            return false;
        }

        if (string.Equals(info.Name, trimmed, StringComparison.Ordinal))
        {
            return false;
        }

        WriteInfo(folder, info with { Name = trimmed });
        return true;
    }

    public static void Unpin(string folder)
    {
        if (ReadInfo(folder) is { } info)
        {
            WriteInfo(folder, info with
            {
                Name = null,
                Pinned = false,
                DailyMemoryCleanup = false,
                DailyMemoryCleanupAt = null
            });
        }
    }

    /// <summary>Updates the preferred agent key recorded in .memory/bot.json.</summary>
    public static bool SetAgent(string folder, string agent)
    {
        var trimmed = agent?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (ReadInfo(folder) is not { } info)
        {
            return false;
        }

        if (string.Equals(info.Agent, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        WriteInfo(folder, info with { Agent = trimmed });
        return true;
    }

    /// <summary>Turns daily memory cleanup on or off for an already-pinned bot. Unpinned pads are ignored.</summary>
    public static bool SetDailyMemoryCleanup(string folder, bool enabled, string? at = null)
    {
        if (ReadInfo(folder) is not { Pinned: true } info)
        {
            return false;
        }

        var time = enabled ? DailyMemoryCleanup.NormalizeTime(at ?? info.DailyMemoryCleanupAt) : info.DailyMemoryCleanupAt;
        if (info.DailyMemoryCleanup == enabled
            && string.Equals(info.DailyMemoryCleanupAt, time, StringComparison.Ordinal))
        {
            return false;
        }

        WriteInfo(folder, info with { DailyMemoryCleanup = enabled, DailyMemoryCleanupAt = time });
        return true;
    }

    public static bool IsDailyMemoryCleanupEnabled(string folder) =>
        ReadInfo(folder) is { Pinned: true, DailyMemoryCleanup: true };

    public static bool IsPinned(string folder) => ReadInfo(folder)?.Pinned == true;

    public static string DisplayName(string folder)
    {
        var info = ReadInfo(folder);
        return info is { Pinned: true, Name: { Length: > 0 } name }
            ? name
            : Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    /// <summary>Folders directly under the root that carry .memory/bot.json.</summary>
    public static IReadOnlyList<string> Scan(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.EnumerateDirectories(root).Where(IsScratch).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
