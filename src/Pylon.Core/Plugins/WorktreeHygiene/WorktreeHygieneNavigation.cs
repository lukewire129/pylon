namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>
/// The card window calls this. The page only sends an id. The shell, set at startup, does the asking and the delete,
/// and finds the folder an id stands for when a row is opened.
/// </summary>
public static class WorktreeHygieneNavigation
{
    public static Func<string?, Task<WorktreeHygieneRemovalResult>>? Remove { get; set; }

    /// <summary>Opens the worktree with this id. Returns null when it did, otherwise why not.</summary>
    public static Func<string, string?>? Open { get; set; }

    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

    public static bool TryOpen(string? worktreeId, out string? error)
    {
        if (!WorktreeHygieneRules.IsId(worktreeId))
        {
            error = "어떤 워크트리인지 알 수 없습니다.";
            return false;
        }

        error = Open is { } open ? open(worktreeId!) : "워크트리를 여는 기능은 Pylon 앱에서만 동작합니다.";
        return error is null;
    }

    public static async Task<WorktreeHygieneRemovalResult> RemoveAsync(string? worktreeId)
    {
        if (!WorktreeHygieneRules.IsId(worktreeId))
        {
            return new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Refused,
                "어떤 워크트리인지 알 수 없습니다.");
        }

        var remove = Remove;
        if (remove is null)
        {
            return new WorktreeHygieneRemovalResult(
                WorktreeHygieneRemovalKind.Refused,
                "워크트리 정리는 Pylon 앱에서만 동작합니다.");
        }

        return await remove(worktreeId);
    }
}
