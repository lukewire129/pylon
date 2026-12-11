using Grove.Core.Core.Domain;
using Grove.Core.Core.Scratch;
using Grove.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Grove.Core.ViewModels.Shell;

// 낙서장: 깨끗한 대화로 아이디어를 나누는 폴더. 형식과 파일 처리는 Core/Scratch에 있고 여기는 화면 흐름만 잇는다.
public sealed partial class MainShellViewModel
{
    private string? _scratchRootPath;

    public string ScratchRootDisplay => ScratchFolder.ResolveRoot(_scratchRootPath);

    private void InitScratch()
    {
        _scratchRootPath = _workspaceState.InitialUiState?.ScratchRootPath;
        Sidebar.ScratchCreateRequested += (_, _) => _ = StartNewScratchAsync();
        Sidebar.ScratchPinChangeRequested += (_, args) => ChangeScratchPin(args.Project, args.Name);
    }

    private async Task SyncScratchAsync()
    {
        try
        {
            await ScratchWorkspace.SyncAsync(_workspaceState, ScratchRootDisplay);
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서장을 불러오지 못했습니다: {ex.Message}";
        }
    }

    public void SetScratchRoot(string folderPath)
    {
        _scratchRootPath = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath.Trim();
        OnPropertyChanged(nameof(ScratchRootDisplay));
        PersistAppState(force: true);
        _ = SyncScratchAsync();
    }

    private async Task StartNewScratchAsync()
    {
        try
        {
            var folder = ScratchFolder.Create(ScratchRootDisplay);
            var project = await ScratchWorkspace.RegisterAsync(_workspaceState, folder);
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedProjectId = project.Id;
            Sidebar.SelectedWorktreeId = null;
            Workspace.SwitchProjectScope(project.Id);
            LastViewStore.Write(project.Id, null, "app");
            _ = Inspector.LoadProjectAsync(project);
            // A scratch pad is a conversation, so it opens as a chat card; the terminal stays available via the context menu.
            Workspace.OpenOrFocusAgentChat(project.RootPath, $"{project.Name} · Claude", project.Id, project.Name);
            StatusMessage = $"새 낙서: {project.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서를 만들지 못했습니다: {ex.Message}";
        }
    }

    private void ChangeScratchPin(ProjectModel project, string? name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                ScratchFolder.Unpin(project.RootPath);
            }
            else
            {
                ScratchFolder.Pin(project.RootPath, name);
            }

            _workspaceState.RenameProject(project.Id, ScratchFolder.DisplayName(project.RootPath));
            StatusMessage = string.IsNullOrWhiteSpace(name) ? $"낙서 고정 해제: {project.Name}" : $"낙서 고정: {name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서 고정을 바꾸지 못했습니다: {ex.Message}";
        }
    }

    /// <summary>Last card of a scratch project closed: a pinned one stays; a throwaway one is deleted after asking.</summary>
    private async Task OfferScratchCleanupAsync(ProjectModel project)
    {
        if (ScratchFolder.IsPinned(project.RootPath) || ConfirmWorkspaceCleanup is null ||
            !ScratchFolder.IsDirectlyUnder(project.RootPath, ScratchRootDisplay))
        {
            return;
        }

        var confirmed = false;
        _dispatcher.Invoke(() => confirmed = ConfirmWorkspaceCleanup("낙서 지우기",
            $"'{project.Name}' 낙서를 폴더째 지웁니다.\n{project.RootPath}\n\n남기려면 취소하고 고정하세요."));
        if (!confirmed)
        {
            return;
        }

        // The closed terminal's shell may still hold the folder for a moment.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(project.RootPath))
                {
                    Directory.Delete(project.RootPath, recursive: true);
                }

                break;
            }
            catch (Exception ex) when (attempt >= 4)
            {
                StatusMessage = $"낙서 폴더를 지우지 못했습니다: {ex.Message}";
                return;
            }
            catch
            {
                await Task.Delay(300);
            }
        }

        _workspaceState.DeleteProject(project.Id);
        StatusMessage = $"낙서를 지웠습니다: {project.Name}";
    }
}
