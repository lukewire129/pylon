using System.Diagnostics;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : IAutomationTerminal
{
    /// <summary>Opens the two-pane automation manager popup for a bot (optionally pre-selecting one automation). Set by the window.</summary>
    public Action<ProjectModel, AutomationInfo?>? OpenAutomationEditor { get; set; }

    private void InitAutomations()
    {
        Sidebar.AutomationClicked += OnAutomationClicked;
        if (_automationService is not null)
        {
            _automationService.Changed += OnAutomationsChanged;
        }
    }

    private void DisposeAutomations()
    {
        Sidebar.AutomationClicked -= OnAutomationClicked;
        if (_automationService is not null)
        {
            _automationService.Changed -= OnAutomationsChanged;
        }
    }

    private void OnAutomationsChanged()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            if (!_isShuttingDown)
            {
                Sidebar.RefreshScratchAutomations();
            }
        });
    }

    private void OnAutomationClicked(object? sender, SidebarAutomationItem item)
    {
        if (_automationService is null)
        {
            return;
        }

        ++_workspaceSelectRequest;
        Sidebar.SelectedBotId = null;
        Sidebar.SelectedProjectId = item.Bot.Id;
        Sidebar.SelectedWorktreeId = null;
        Sidebar.SelectedAutomationKey = item.Key;
        Workspace.SwitchProjectScope(item.Bot.Id);
        LastViewStore.Write(item.Bot.Id, null, "app");
        _ = Inspector.LoadProjectAsync(item.Bot);

        var oldCardKey = $"automation-history-card:{AutomationHistoryTabViewModel.KeyFor(item.Bot.RootPath, item.Name)}";
        Workspace.OpenOrFocusAutomationHistory(
            item.Bot.RootPath,
            item.Name,
            item.Bot.Id,
            item.Bot.Name,
            () => new AutomationHistoryTabViewModel(
                item.Bot,
                item.Name,
                _automationService,
                _dispatcher,
                openEditor: (bot, info) => OpenAutomationEditor?.Invoke(bot, info),
                openLogFile: path => _ = OpenAutomationRunLogAsync(item.Bot, path),
                openFolder: OpenAutomationRunsFolder,
                onMigrated: (targetBot, movedName) => OnAutomationMigrated(oldCardKey, targetBot, movedName)));

        StatusMessage = $"자동화 실행 이력: {item.Bot.Name} · {item.Name}";
    }

    private void OnAutomationMigrated(string oldCardKey, ProjectModel targetBot, string automationName)
    {
        _dispatcher.Invoke(() =>
        {
            if (Workspace.Tabs.FirstOrDefault(t => string.Equals(t.TabKey, oldCardKey, StringComparison.OrdinalIgnoreCase)) is { } oldTab)
            {
                Workspace.CloseTab(oldTab);
            }

            Sidebar.RefreshScratchAutomations();
            if (_automationService?.Get(targetBot.RootPath, automationName) is { } movedInfo)
            {
                OnAutomationClicked(this, new SidebarAutomationItem(targetBot, movedInfo));
                StatusMessage = $"자동화 '{automationName}'을(를) '{targetBot.Name}' 낙서장으로 이관했습니다.";
            }
        });
    }

    private async Task OpenAutomationRunLogAsync(ProjectModel bot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            StatusMessage = "실행 로그 파일을 찾을 수 없습니다.";
            return;
        }

        try
        {
            var relative = Path.GetRelativePath(bot.RootPath, filePath).Replace('\\', '/');
            var node = new FileTreeNode
            {
                Name = Path.GetFileName(filePath),
                FullPath = filePath,
                RelativePath = relative,
                IsDirectory = false,
                IsVirtual = false,
                Extension = Path.GetExtension(filePath),
                WorktreeId = null
            };
            var readResult = await _fileSystem.ReadFileAsync(node);
            _dispatcher.Invoke(() =>
            {
                Workspace.OpenOrFocusDocument(node, readResult.Content, bot.Id, bot.Name, isForcedReadOnly: true, readOnlyReason: "자동화 실행 기록");
                StatusMessage = $"자동화 실행 로그 열기: {node.Name}";
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"자동화 실행 로그를 열지 못했습니다: {ex.Message}";
        }
    }

    private void OpenAutomationRunsFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var startInfo = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(folder);
            using var _ = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            StatusMessage = $"자동화 기록 폴더를 열지 못했습니다: {ex.Message}";
        }
    }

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
