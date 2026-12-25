using System.Diagnostics;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Sidebar;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed partial class MainShellViewModel : IAutomationTerminal
{
    /// <summary>Opens the two-pane automation manager popup (optionally pre-selecting one automation). Set by the window.</summary>
    public Action<AutomationInfo?>? OpenAutomationEditor { get; set; }

    private void InitAutomations()
    {
        Sidebar.AutomationClicked += OnAutomationClicked;
        Sidebar.NewAutomationRequested += OnNewAutomationRequested;
        Workspace.TabClosed += OnAutomationAreaTabClosed;
        if (_automationService is not null)
        {
            _automationService.Changed += OnAutomationsChanged;
        }
    }

    private void DisposeAutomations()
    {
        Sidebar.AutomationClicked -= OnAutomationClicked;
        Sidebar.NewAutomationRequested -= OnNewAutomationRequested;
        Workspace.TabClosed -= OnAutomationAreaTabClosed;
        if (_automationService is not null)
        {
            _automationService.Changed -= OnAutomationsChanged;
        }
    }

    private void OnNewAutomationRequested(object? sender, EventArgs e)
    {
        OpenAutomationEditor?.Invoke(null);
    }

    private void OnAutomationAreaTabClosed(object? sender, WorkspaceTabViewModel tab)
    {
        if (!AutomationHistoryTabViewModel.IsAutomationAreaScope(tab.AreaWorktreeId) ||
            string.IsNullOrWhiteSpace(tab.ProjectId))
        {
            return;
        }

        if (string.Equals(Workspace.ActiveProjectId, tab.ProjectId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Workspace.ActiveWorktreeId, tab.AreaWorktreeId, StringComparison.OrdinalIgnoreCase) &&
            Workspace.PrimaryTabs.Count == 0 &&
            Workspace.SplitTabs.Count == 0)
        {
            Sidebar.SelectedAutomationKey = null;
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
                Inspector.RefreshDailyMemoryCleanupStatus();
            }
        });
    }

    private void OnAutomationClicked(object? sender, SidebarAutomationItem item)
    {
        if (_automationService is null)
        {
            return;
        }

        var automationArea = AutomationHistoryTabViewModel.AreaScopeFor(item.Name);

        ++_workspaceSelectRequest;
        Sidebar.SelectedBotId = null;
        Sidebar.SelectedProjectId = null;
        Sidebar.SelectedWorktreeId = null;
        Sidebar.SelectedAutomationKey = item.Key;
        Workspace.SwitchProjectScope(AutomationHistoryTabViewModel.ScopeProjectId, automationArea);

        Workspace.OpenOrFocusAutomationHistory(
            _automationService.AutomationsRoot,
            item.Name,
            AutomationHistoryTabViewModel.ScopeProjectId,
            "자동화",
            () => new AutomationHistoryTabViewModel(
                item.Name,
                _automationService,
                _dispatcher,
                openEditor: info => OpenAutomationEditor?.Invoke(info),
                openLogFile: path => _ = OpenAutomationRunLogAsync(path),
                openFolder: OpenAutomationRunsFolder),
            areaScope: automationArea);

        StatusMessage = $"자동화 실행 이력: {item.Name}";
    }

    private async Task OpenAutomationRunLogAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            StatusMessage = "실행 로그 파일을 찾을 수 없습니다.";
            return;
        }

        try
        {
            var baseRoot = _automationService?.AutomationsRoot ?? PylonPaths.DefaultAutomationsDirectory;
            var relative = Path.GetRelativePath(baseRoot, filePath).Replace('\\', '/');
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
                Workspace.OpenOrFocusDocument(node, readResult.Content, AutomationHistoryTabViewModel.ScopeProjectId, "자동화", isForcedReadOnly: true, readOnlyReason: "자동화 실행 기록");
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
    /// An automation with a workspace: opens a new terminal tab in that workspace and starts the agent there.
    /// An already open user terminal is left alone.
    /// </summary>
    async Task<string?> IAutomationTerminal.StartAsync(ProjectModel project, string automationName, string launchCommand, CancellationToken cancellationToken)
    {
        return OnUiThread<string?>(() =>
        {
            var current = _workspaceState.GetProject(project.Id);
            if (current is null || !current.IsRealPath || !Directory.Exists(current.RootPath))
            {
                return "작업공간을 찾을 수 없습니다.";
            }

            var title = string.IsNullOrWhiteSpace(automationName) ? current.Name : automationName;
            Workspace.SwitchProjectScope(current.Id);
            Workspace.OpenAutomationTerminal(current.RootPath, title, launchCommand, current.Id);
            StatusMessage = $"자동화 시작: {title}";
            return null;
        });
    }
}
