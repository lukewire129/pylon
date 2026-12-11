using Grove.Core.Core.Domain;
using Grove.Core.Core.Services;

namespace Grove.Core.Core.Scratch;

/// <summary>Keeps Grove's project list in step with the scratch folders on disk.</summary>
public static class ScratchWorkspace
{
    public const string GroupName = "낙서장";

    public static async Task<ProjectModel> RegisterAsync(IWorkspaceStateService state, string folder, CancellationToken cancellationToken = default)
    {
        state.EnsureProjectGroup(DefaultProjectGroupIds.Scratch, GroupName);
        var project = await state.RegisterLocalProjectAsync(folder, activeWorkId: null, DefaultProjectGroupIds.Scratch, cancellationToken);
        return state.RenameProject(project.Id, ScratchFolder.DisplayName(folder)) ?? project;
    }

    /// <summary>Registers every scratch folder under the root and drops scratch projects whose folder is gone.</summary>
    public static async Task SyncAsync(IWorkspaceStateService state, string root, CancellationToken cancellationToken = default)
    {
        // An unplugged or offline root must not empty the list: the pads come back with the folder.
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in ScratchFolder.Scan(root))
        {
            await RegisterAsync(state, folder, cancellationToken);
        }

        foreach (var project in state.GetAllProjects()
                     .Where(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(p.RootPath))
                     .ToList())
        {
            state.DeleteProject(project.Id);
        }
    }
}
