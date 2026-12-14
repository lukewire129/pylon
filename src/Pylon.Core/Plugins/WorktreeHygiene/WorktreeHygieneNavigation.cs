namespace Pylon.Core.Plugins.WorktreeHygiene;

/// <summary>
/// The card window calls this. The page only sends an id. The shell, set at startup, does the asking and the delete.
/// </summary>
public static class WorktreeHygieneNavigation
{
    public static Func<string?, Task<WorktreeHygieneRemovalResult>>? Remove { get; set; }

    public static Action? Refresh { get; set; }

    public static void RequestRefresh() => Refresh?.Invoke();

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
