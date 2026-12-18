using Pylon.Core.Automation;
using Pylon.Core.Domain;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : IAutomationTerminal
{
    /// <summary>
    /// A bot automation with a workspace: opens that workspace's terminal and types the agent command into it.
    /// A workspace folder has one live terminal, and opening it again would only bring that one forward without running
    /// anything, so a folder with a terminal already open is left alone and the run says why.
    /// </summary>
    async Task<string?> IAutomationTerminal.StartAsync(ProjectModel project, string launchCommand, CancellationToken cancellationToken)
    {
        if (await DirectoryBusyAsync(project.RootPath, cancellationToken).ConfigureAwait(false))
        {
            return $"작업공간 '{project.Name}'에 터미널이 이미 열려 있어 시작하지 않았습니다. 그 터미널을 닫아 두면 다음 일정에 시작합니다.";
        }

        return OnUiThread<string?>(() =>
        {
            var current = _workspaceState.GetProject(project.Id);
            if (current is null || !current.IsRealPath || !Directory.Exists(current.RootPath))
            {
                return "작업공간을 찾을 수 없습니다.";
            }

            OpenPowerShellForPath(current.RootPath, current.Name, launchCommand, null, current.Id);
            StatusMessage = $"자동화 시작: {current.Name}";
            return null;
        });
    }
}
