using Pylon.Core.Domain;
using Pylon.Core.Plugins.SafetyScan;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Refreshes the summary the safety-scan card reads. Paths are captured on the caller thread.
    /// The read itself does not run on the UI thread. Safe to call before <see cref="SafetyScanStore.UseStateFile"/>.
    /// </summary>
    public Task PublishSafetyScanAsync()
    {
        if (!IsCardPluginOn(SafetyScanPaths.PluginId))
        {
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(SafetyScanStore.ConfiguredStateFile))
        {
            return Task.CompletedTask;
        }

        var project = ScanProject();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var input = new SafetyScanInput(
            profile,
            Path.Combine(profile, PylonPaths.RootFolderName, "hooks"),
            project?.RootPath,
            project?.Name);
        var stateFile = SafetyScanStore.ConfiguredStateFile;
        return Task.Run(() =>
        {
            try
            {
                SafetyScanStore.TryPublish(stateFile, input, DateTimeOffset.Now);
            }
            catch (Exception)
            {
                // The card keeps the previous summary when this pass cannot write one.
            }
        });
    }

    private ProjectModel? ScanProject()
    {
        ProjectModel? project = null;
        if (!string.IsNullOrWhiteSpace(Workspace.ActiveProjectId))
        {
            project = _workspaceState.GetProject(Workspace.ActiveProjectId);
        }

        if (project is not { IsRealPath: true } || string.IsNullOrWhiteSpace(project.RootPath))
        {
            if (!string.IsNullOrWhiteSpace(Sidebar.SelectedProjectId))
            {
                project = _workspaceState.GetProject(Sidebar.SelectedProjectId);
            }
        }

        if (project is not { IsRealPath: true } || string.IsNullOrWhiteSpace(project.RootPath))
        {
            return null;
        }

        return project;
    }
}
