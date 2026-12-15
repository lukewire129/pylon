using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Sidebar;

namespace Pylon.Core.ViewModels.Shell;

/// <summary>Ctrl+B w / Ctrl+B a: arrow keys mark a workspace or agent; Enter switches to it, Esc cancels.</summary>
public enum KeyboardNavMode
{
    None,
    Workspaces,
    Agents
}

public static class KeyboardNavOrder
{
    /// <summary>Workspaces as the sidebar lists them: each project, then its worktrees (collapsed groups skipped).</summary>
    public static IReadOnlyList<(ProjectModel Project, WorktreeModel? Worktree)> Workspaces(IEnumerable<ProjectGroupNodeViewModel> groups) =>
        groups
            .Where(g => g.IsExpanded)
            .SelectMany(g => g.Projects)
            .SelectMany(p => new (ProjectModel, WorktreeModel?)[] { (p.Project, null) }
                .Concat(p.ShowWorktrees ? p.Worktrees.Select(w => (p.Project, (WorktreeModel?)w)) : []))
            .ToList();

    /// <summary>The whole walk: the scratch pads (the sidebar shows them first), then the workspaces. The TUI walks both too.</summary>
    public static IReadOnlyList<(ProjectModel Project, WorktreeModel? Worktree)> Workspaces(
        IEnumerable<ScratchPadItem> scratchPads,
        IEnumerable<ProjectGroupNodeViewModel> groups) =>
        scratchPads.Select(pad => (pad.Project, (WorktreeModel?)null)).Concat(Workspaces(groups)).ToList();

    /// <summary>The index <paramref name="delta"/> steps from <paramref name="current"/>, wrapping around; -1 for an empty list.</summary>
    public static int Step(int count, int current, int delta)
    {
        if (count == 0)
        {
            return -1;
        }

        if (current < 0 || current >= count)
        {
            return delta > 0 ? 0 : count - 1;
        }

        return ((current + delta) % count + count) % count;
    }
}
