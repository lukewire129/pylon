using System.Text;
using System.Text.Json;

namespace Grove.Core.Core.Services;

/// <summary>The workspace (project, optionally a worktree) the user was last looking at, in any client.</summary>
public sealed record LastView(string ProjectId, string? WorktreeId, DateTimeOffset UpdatedAt, string Client);

/// <summary>
/// Shared "last viewed workspace" for the WPF app and the `grove` TUI, so whichever starts next reopens
/// it. Kept in its own small file: the app rewrites state.json wholesale from memory, which would
/// silently drop a value written there by the TUI.
/// </summary>
public static class LastViewStore
{
    private static readonly object Sync = new();

    /// <summary>Test hook.</summary>
    public static string? FilePathOverride { get; set; }

    public static string FilePath => FilePathOverride ?? Path.Combine(GrovePaths.UserRootDirectory, "last-view.json");

    public static LastView? Read()
    {
        try
        {
            lock (Sync)
            {
                if (!File.Exists(FilePath))
                {
                    return null;
                }

                var view = JsonSerializer.Deserialize<LastView>(File.ReadAllText(FilePath, Encoding.UTF8));
                return view is null || string.IsNullOrWhiteSpace(view.ProjectId) ? null : view;
            }
        }
        catch
        {
            return null;
        }
    }

    public static void Write(string? projectId, string? worktreeId, string client)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        try
        {
            lock (Sync)
            {
                var current = Read();
                if (current is not null &&
                    string.Equals(current.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(current.WorktreeId, worktreeId, StringComparison.OrdinalIgnoreCase) &&
                    DateTimeOffset.Now - current.UpdatedAt < TimeSpan.FromSeconds(5))
                {
                    return; // avoid rewriting on every focus flicker
                }

                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var json = JsonSerializer.Serialize(new LastView(projectId.Trim(), string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim(), DateTimeOffset.Now, client));
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, FilePath, overwrite: true);
            }
        }
        catch
        {
            // Best effort: losing the hint only means starting on the default view.
        }
    }
}
