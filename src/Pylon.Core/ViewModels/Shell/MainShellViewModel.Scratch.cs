using System.Diagnostics;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Core.Services;
using Pylon.Core.ViewModels.Features.Workspace;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Pylon.Core.ViewModels.Shell;

public sealed record DefaultAgentOption(string Key, string Label, string Description)
{
    public override string ToString() => Label;
}

// 낙서장: 깨끗한 대화로 아이디어를 나누는 폴더. 형식과 파일 처리는 Core/Scratch에 있고 여기는 화면 흐름만 잇는다.
public sealed partial class MainShellViewModel
{
    private string? _scratchRootPath;
    private string? _defaultAgent;

    /// <summary>
    /// Shown when launching a scratch pad while no default agent is configured.
    /// Returns (agentKey, rememberAsDefault), or null if the user cancelled.
    /// </summary>
    public Func<(string Agent, bool RememberAsDefault)?>? PickAgentForScratch { get; set; }

    public static IReadOnlyList<DefaultAgentOption> DefaultAgentOptions { get; } =
    [
        new(string.Empty, "매번 선택", "낙서장을 열 때마다 사용할 Chat 에이전트를 고릅니다."),
        new("claude", "Claude Code", "claude CLI Chat으로 시작합니다."),
        new("agy", "Antigravity", "agy CLI Chat으로 시작합니다."),
        new("grok", "Grok", "grok CLI Chat으로 시작합니다.")
    ];

    public string? DefaultAgent => _defaultAgent;

    public IReadOnlyList<DefaultAgentOption> VisibleDefaultAgentOptions =>
        DefaultAgentOptions.Where(IsVisibleScratchAgentOption).ToList();

    public IReadOnlyList<DefaultAgentOption> ListScratchAgentChoices() =>
        DefaultAgentOptions.Where(o => !string.IsNullOrEmpty(o.Key) && IsVisibleScratchAgentOption(o)).ToList();

    public DefaultAgentOption SelectedDefaultAgentOption
    {
        get => VisibleDefaultAgentOptions.FirstOrDefault(o => string.Equals(o.Key, _defaultAgent ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            ?? VisibleDefaultAgentOptions[0];
        set
        {
            if (value is null)
            {
                return;
            }

            SetDefaultAgent(value.Key);
        }
    }

    public string ScratchRootDisplay => ScratchFolder.ResolveRoot(_scratchRootPath);

    public bool HasScratchPads => Sidebar.ScratchPads.Count > 0 || ScratchFolder.Scan(ScratchRootDisplay).Count > 0;

    private void InitScratch()
    {
        _scratchRootPath = _workspaceState.InitialUiState?.ScratchRootPath;
        _defaultAgent = NormalizeDefaultAgent(_workspaceState.InitialUiState?.DefaultAgent);
        Sidebar.ScratchCreateRequested += (_, _) => _ = StartNewScratchAsync();
        Sidebar.ScratchPinChangeRequested += (_, args) => ChangeScratchPin(args.Project, args.Name, args.DailyMemoryCleanup, args.DailyMemoryCleanupAt);
        Sidebar.ScratchDailyMemoryCleanupRequested += (_, args) => ChangeScratchDailyMemoryCleanup(args.Project, args.Enabled, args.At);
        Sidebar.ScratchRenameRequested += (_, args) => RenameScratchPad(args.Project, args.Name);
        Sidebar.ScratchDeleteRequested += (_, project) => _ = DeleteScratchPadAsync(project);
        Sidebar.ScratchImportZipRequested += (_, zipPath) => _ = ImportScratchFromZipAsync(zipPath);
        Sidebar.ScratchImportFolderRequested += (_, folderPath) => _ = ImportScratchFromDirectoryAsync(folderPath);
        Sidebar.ScratchExportAllRequested += (_, zipPath) => _ = ExportAllScratchAsync(zipPath);
        Sidebar.ScratchExportPadRequested += (_, args) => _ = ExportScratchPadAsync(args.Project, args.ZipPath);
        Sidebar.ScratchRefreshRequested += (_, _) => _ = RefreshScratchAsync();
        Sidebar.ScratchOpenRootFolderRequested += (_, _) => OpenScratchRootFolder();
        Inspector.CleanupNoteReplyRequested += (_, args) => _ = OpenCleanupNoteReplyAsync(args.FolderPath, args.Notes);
        Inspector.CleanupNotesChanged += (_, folderPath) =>
        {
            Sidebar.RefreshScratchAutomations();
            SyncOpenChatCleanupReply(folderPath);
        };
    }

    private void SyncOpenChatCleanupReply(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        if (!ScratchFolder.IsScratch(folderPath) || !ScratchFolder.IsPinned(folderPath))
        {
            ClearOrSyncChatCleanupReply(folderPath, []);
            return;
        }

        if (!DailyMemoryCleanupNotes.TryRead(folderPath, out var remaining))
        {
            return;
        }

        ClearOrSyncChatCleanupReply(folderPath, remaining);
    }

    private void ClearOrSyncChatCleanupReply(string folderPath, IReadOnlyList<CleanupNoteItem> remaining)
    {
        foreach (var docContainer in Workspace.Tabs.OfType<DocumentWorkspaceTabViewModel>())
        {
            foreach (var pane in docContainer.EnumeratePanes())
            {
                if (pane.Document is AgentChatTabViewModel chat &&
                    WorkspacePath.IsSame(chat.WorkingDirectory, folderPath))
                {
                    chat.SyncPendingCleanupReply(remaining);
                }
            }
        }
    }

    public void SetDefaultAgent(string? agentKey)
    {
        var normalized = NormalizeDefaultAgent(agentKey);
        if (string.Equals(_defaultAgent, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _defaultAgent = normalized;
        OnPropertyChanged(nameof(DefaultAgent));
        OnPropertyChanged(nameof(SelectedDefaultAgentOption));
        PersistAppState(force: true);
    }

    private bool IsVisibleScratchAgentOption(DefaultAgentOption option) =>
        string.IsNullOrEmpty(option.Key)
        || IsCliInstalled(option.Key);

    private static string? NormalizeDefaultAgent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "claude" or "agy" or "grok" => trimmed,
            _ => null
        };
    }

    private IReadOnlyList<ScratchWorkspaceEntry> GetRegisteredScratchWorkspaces() =>
        _workspaceState.GetAllProjects()
            .Where(p => p.IsRealPath && !string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new ScratchWorkspaceEntry(p.Name, p.RootPath))
            .ToList();

    private IReadOnlyList<ScratchWorkspaceEntry> GetRegisteredOtherScratchPads(string currentFolder) =>
        _workspaceState.GetAllProjects()
            .Where(p => p.IsRealPath
                        && string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                        && !WorkspacePath.IsSame(p.RootPath, currentFolder)
                        && ScratchFolder.IsPinned(p.RootPath))
            .Select(p => new ScratchWorkspaceEntry(ScratchFolder.DisplayName(p.RootPath), p.RootPath))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private void RefreshScratchHarness(string folder)
    {
        ScratchFolder.WriteHarness(folder, GetRegisteredScratchWorkspaces(), GetRegisteredOtherScratchPads(folder));
    }

    private void RefreshAllScratchHarnesses()
    {
        var workspaces = GetRegisteredScratchWorkspaces();
        var pads = _workspaceState.GetAllProjects()
            .Where(p => p.IsRealPath
                        && string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase)
                        && Directory.Exists(p.RootPath))
            .ToList();
        var pinnedEntries = pads
            .Where(p => ScratchFolder.IsPinned(p.RootPath))
            .Select(p => new ScratchWorkspaceEntry(ScratchFolder.DisplayName(p.RootPath), p.RootPath))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        foreach (var pad in pads)
        {
            try
            {
                var others = pinnedEntries
                    .Where(e => !WorkspacePath.IsSame(e.RootPath, pad.RootPath))
                    .ToList();
                ScratchFolder.WriteHarness(pad.RootPath, workspaces, others);
            }
            catch
            {
                // Best-effort refresh across scratch pads.
            }
        }
    }

    private async Task SyncScratchAsync()
    {
        try
        {
            await ScratchWorkspace.SyncAsync(_workspaceState, ScratchRootDisplay);
            RefreshAllScratchHarnesses();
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

    public async Task<string> RefreshScratchAsync()
    {
        try
        {
            await ScratchWorkspace.SyncAsync(_workspaceState, ScratchRootDisplay);
            RefreshAllScratchHarnesses();
            PersistAppState(force: true);
            var count = _workspaceState.GetAllProjects()
                .Count(p => string.Equals(p.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase));
            var message = count == 0
                ? "낙서장 목록을 새로고침했습니다. (낙서 없음)"
                : $"낙서장 목록을 새로고침했습니다. ({count}개)";
            StatusMessage = message;
            return message;
        }
        catch (Exception ex)
        {
            var error = $"낙서장을 불러오지 못했습니다: {ex.Message}";
            StatusMessage = error;
            return error;
        }
    }

    /// <summary>Called via the hook pipe when the CLI mutates scratch pads on disk while the desktop app is open.</summary>
    public AgentHookEventResponse RefreshScratchFromExternal()
    {
        try
        {
            var message = RefreshScratchAsync().GetAwaiter().GetResult();
            _dispatcher.Invoke(() => Sidebar.RefreshScratchAutomations());
            return new AgentHookEventResponse(true, null, WorktreeRunStatus.Idle, Message: message);
        }
        catch (Exception ex)
        {
            return new AgentHookEventResponse(false, null, WorktreeRunStatus.Idle, Message: ex.Message);
        }
    }

    public Task<string> ImportScratchFromZipAsync(string zipPath)
        => ImportScratchCoreAsync(() => ScratchArchive.ImportFromZip(zipPath, ScratchRootDisplay));

    public Task<string> ImportScratchFromDirectoryAsync(string folderPath)
        => ImportScratchCoreAsync(() => ScratchArchive.ImportFromDirectory(folderPath, ScratchRootDisplay));

    private async Task<string> ImportScratchCoreAsync(Func<ScratchImportResult> importAction)
    {
        try
        {
            var result = await Task.Run(importAction);
            if (result.TotalCount == 0)
            {
                const string emptyMessage = "선택한 위치에서 낙서(.memory/bot.json)를 찾지 못했습니다.";
                StatusMessage = emptyMessage;
                return emptyMessage;
            }

            await ScratchWorkspace.SyncAsync(_workspaceState, ScratchRootDisplay);
            RefreshAllScratchHarnesses();
            _dispatcher.Invoke(() => Sidebar.IsScratchExpanded = true);
            PersistAppState(force: true);

            string message;
            if (result.ImportedFolders.Count == 1 && result.ExistingFolders.Count == 0)
            {
                var displayName = ScratchFolder.DisplayName(result.ImportedFolders[0]);
                message = $"낙서를 불러왔습니다: {displayName}";
            }
            else if (result.ImportedFolders.Count > 0 && result.ExistingFolders.Count == 0)
            {
                message = $"낙서 {result.ImportedFolders.Count}개를 불러왔습니다.";
            }
            else if (result.ImportedFolders.Count > 0 && result.ExistingFolders.Count > 0)
            {
                message = $"낙서 {result.ImportedFolders.Count}개를 불러오고, 기존 낙서 {result.ExistingFolders.Count}개를 다시 동기화했습니다.";
            }
            else
            {
                message = $"낙서장 폴더에 있던 낙서 {result.ExistingFolders.Count}개를 불러왔습니다.";
            }

            StatusMessage = message;
            return message;
        }
        catch (Exception ex)
        {
            var error = $"낙서를 불러오지 못했습니다: {ex.Message}";
            StatusMessage = error;
            return error;
        }
    }

    public async Task<string> ExportAllScratchAsync(string zipPath)
    {
        try
        {
            var root = ScratchRootDisplay;
            var result = await Task.Run(() => ScratchArchive.ExportAll(root, zipPath));
            if (result.ExportedCount == 0)
            {
                const string emptyMessage = "백업할 낙서가 없습니다.";
                StatusMessage = emptyMessage;
                return emptyMessage;
            }

            var message = $"낙서 {result.ExportedCount}개를 백업했습니다: {Path.GetFileName(result.ZipPath)}";
            StatusMessage = message;
            return message;
        }
        catch (Exception ex)
        {
            var error = $"낙서장을 백업하지 못했습니다: {ex.Message}";
            StatusMessage = error;
            return error;
        }
    }

    public async Task<string> ExportScratchPadAsync(ProjectModel project, string zipPath)
    {
        try
        {
            var result = await Task.Run(() => ScratchArchive.ExportPad(project.RootPath, zipPath));
            var message = $"낙서 '{project.Name}'을(를) 백업했습니다: {Path.GetFileName(result.ZipPath)}";
            StatusMessage = message;
            return message;
        }
        catch (Exception ex)
        {
            var error = $"낙서를 백업하지 못했습니다: {ex.Message}";
            StatusMessage = error;
            return error;
        }
    }

    public void OpenScratchRootFolder()
    {
        try
        {
            var root = ScratchRootDisplay;
            Directory.CreateDirectory(root);
            var startInfo = new ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(root);
            using var _ = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서장 폴더를 열지 못했습니다: {ex.Message}";
        }
    }

    private async Task StartNewScratchAsync()
    {
        try
        {
            var agent = _defaultAgent;
            if (!string.IsNullOrWhiteSpace(agent)
                && !IsCliInstalled(agent)
                && PickAgentForScratch is not null)
            {
                agent = null;
            }

            if (string.IsNullOrWhiteSpace(agent))
            {
                var choices = ListScratchAgentChoices();
                if (choices.Count == 1)
                {
                    agent = choices[0].Key;
                }
                else if (PickAgentForScratch is not null && choices.Count > 1)
                {
                    (string Agent, bool RememberAsDefault)? picked = null;
                    _dispatcher.Invoke(() => picked = PickAgentForScratch());
                    if (picked is null)
                    {
                        return;
                    }

                    agent = NormalizeDefaultAgent(picked.Value.Agent)
                        ?? choices.FirstOrDefault()?.Key
                        ?? "claude";
                    if (picked.Value.RememberAsDefault)
                    {
                        SetDefaultAgent(agent);
                    }
                }
                else
                {
                    agent = choices.FirstOrDefault(o => IsCliInstalled(o.Key))?.Key ?? "claude";
                }
            }

            var folder = ScratchFolder.Create(ScratchRootDisplay, agent: agent);
            RefreshScratchHarness(folder);
            var project = await ScratchWorkspace.RegisterAsync(_workspaceState, folder);
            Sidebar.SelectedBotId = null;
            Sidebar.SelectedProjectId = project.Id;
            Sidebar.SelectedWorktreeId = null;
            Workspace.SwitchProjectScope(project.Id);
            LastViewStore.Write(project.Id, null, "app");
            _ = Inspector.LoadProjectAsync(project);
            OpenCurrentWorkspaceTerminal();
            StatusMessage = $"새 낙서: {project.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서를 만들지 못했습니다: {ex.Message}";
        }
    }

    private void ChangeScratchPin(ProjectModel project, string? name, bool dailyMemoryCleanup = false, string? dailyMemoryCleanupAt = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                ScratchFolder.Unpin(project.RootPath);
                DailyCleanupStore().Remove(project.RootPath);
            }
            else
            {
                ScratchFolder.Pin(project.RootPath, name, dailyMemoryCleanup, dailyMemoryCleanupAt);
                if (dailyMemoryCleanup)
                {
                    DailyCleanupStore().NoteEnabled(project.RootPath, DateTimeOffset.Now);
                }
            }

            var updated = _workspaceState.RenameProject(project.Id, ScratchFolder.DisplayName(project.RootPath));
            if (updated is not null)
            {
                Workspace.SyncProjectName(updated);
            }

            RefreshAllScratchHarnesses();
            Sidebar.RefreshScratchAutomations();
            Inspector.RefreshDailyMemoryCleanupStatus();
            SyncOpenChatCleanupReply(project.RootPath);
            StatusMessage = string.IsNullOrWhiteSpace(name) ? $"낙서 고정 해제: {project.Name}" : $"낙서 고정: {name.Trim()}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서 고정을 바꾸지 못했습니다: {ex.Message}";
        }
    }

    private void ChangeScratchDailyMemoryCleanup(ProjectModel project, bool enabled, string at)
    {
        try
        {
            if (!ScratchFolder.IsPinned(project.RootPath))
            {
                StatusMessage = $"고정된 비서봇만 매일 기억 정리를 설정할 수 있습니다: {project.Name}";
                return;
            }

            if (ScratchFolder.SetDailyMemoryCleanup(project.RootPath, enabled, at) && enabled)
            {
                DailyCleanupStore().NoteEnabled(project.RootPath, DateTimeOffset.Now);
            }

            Inspector.RefreshDailyMemoryCleanupStatus();
            StatusMessage = enabled
                ? $"매일 기억 정리: {ScratchFolder.DisplayName(project.RootPath)} · {DailyMemoryCleanup.NormalizeTime(at)}"
                : $"매일 기억 정리 꺼짐: {ScratchFolder.DisplayName(project.RootPath)}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"매일 기억 정리를 바꾸지 못했습니다: {ex.Message}";
        }
    }

    private DailyMemoryCleanupStore DailyCleanupStore() =>
        _automationService?.DailyMemoryCleanup.Store ?? DailyMemoryCleanup.OpenStore();

    /// <summary>
    /// Opens the pinned bot's chat session and attaches the selected cleanup note(s) as pending reply context.
    /// Never sends any prompt automatically; waits for the user's explicit reply.
    /// </summary>
    public async Task<bool> OpenCleanupNoteReplyAsync(string folderPath, IReadOnlyList<CleanupNoteItem> notes)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || notes is null || notes.Count == 0)
        {
            return false;
        }

        if (!ScratchFolder.IsScratch(folderPath) || !ScratchFolder.IsPinned(folderPath))
        {
            Inspector.RefreshDailyMemoryCleanupStatus();
            return false;
        }

        var project = _workspaceState.GetAllProjects()
            .FirstOrDefault(p => WorkspacePath.IsSame(p.RootPath, folderPath));
        if (project is null)
        {
            return false;
        }

        Sidebar.SelectedBotId = null;
        Sidebar.SelectedProjectId = project.Id;
        Sidebar.SelectedWorktreeId = null;

        await OpenWorkspaceChatAsync(project.RootPath, project.Name, project.Id, worktreeId: null);

        if (Workspace.FindAgentChatForDirectory(project.RootPath)?.Document is AgentChatTabViewModel chat)
        {
            chat.SetPendingCleanupReply(new CleanupNoteReplyContext(project.RootPath, notes.ToList()));
            StatusMessage = $"기억 정리 메모 답장 준비: {project.Name} (한 줄로 답해 주세요)";
            return true;
        }

        StatusMessage = FormatTerminalCleanupReplyNotice(project.Name, notes);
        return false;
    }

    private static string FormatTerminalCleanupReplyNotice(string botName, IReadOnlyList<CleanupNoteItem> notes)
    {
        var first = notes[0];
        var preview = first.Text.Length > 72 ? first.Text[..72].TrimEnd() + "…" : first.Text;
        return notes.Count == 1
            ? $"열려 있는 터미널에서 답장해 주세요 ({botName}) · [{first.TagLabel}] {preview}"
            : $"열려 있는 터미널에서 메모 {notes.Count}건을 확인해 답장해 주세요 ({botName}) · [{first.TagLabel}] {preview} 외 {notes.Count - 1}건";
    }

    /// <summary>Renames an already-pinned scratch pad, preserving its pinned state and automations.</summary>
    public bool RenameScratchPad(ProjectModel project, string name)
    {
        if (project is null ||
            !string.Equals(project.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmed = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (!ScratchFolder.IsPinned(project.RootPath))
        {
            StatusMessage = $"고정된 낙서만 이름을 변경할 수 있습니다: {project.Name}";
            return false;
        }

        try
        {
            var currentDiskName = ScratchFolder.DisplayName(project.RootPath);
            if (!ScratchFolder.Rename(project.RootPath, trimmed)
                && string.Equals(project.Name, currentDiskName, StringComparison.Ordinal))
            {
                return false;
            }

            var updated = _workspaceState.RenameProject(project.Id, ScratchFolder.DisplayName(project.RootPath));
            if (updated is not null)
            {
                Workspace.SyncProjectName(updated);
            }

            RefreshAllScratchHarnesses();
            Sidebar.RefreshScratchAutomations();
            StatusMessage = $"낙서 이름 변경: {trimmed}";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"낙서 이름을 바꾸지 못했습니다: {ex.Message}";
            return false;
        }
    }

    /// <summary>Deletes an unpinned scratch pad on explicit user request (closing any open cards for it first).</summary>
    public async Task<bool> DeleteScratchPadAsync(ProjectModel project)
    {
        if (project is null ||
            !string.Equals(project.GroupId, DefaultProjectGroupIds.Scratch, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ScratchFolder.IsPinned(project.RootPath))
        {
            StatusMessage = $"고정된 낙서는 먼저 고정을 해제한 뒤 삭제할 수 있습니다: {project.Name}";
            return false;
        }

        var isUnderScratchRoot = ScratchFolder.IsDirectlyUnder(project.RootPath, ScratchRootDisplay);
        if (ConfirmWorkspaceCleanup is not null)
        {
            var message = isUnderScratchRoot
                ? $"'{project.Name}' 낙서를 폴더째 지웁니다.\n{project.RootPath}\n\n이 작업은 되돌릴 수 없습니다."
                : $"'{project.Name}' 낙서를 목록에서 제거합니다.";
            var confirmed = false;
            _dispatcher.Invoke(() => confirmed = ConfirmWorkspaceCleanup("낙서 지우기", message));
            if (!confirmed)
            {
                return false;
            }
        }

        // Close any open cards (terminal, chat, history, files) for this scratch pad so no process locks the folder.
        _dispatcher.Invoke(() =>
        {
            var projectTabs = Workspace.Tabs
                .Where(t => string.Equals(t.ProjectId, project.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var tab in projectTabs)
            {
                Workspace.CloseTab(tab);
            }
        });

        // Also terminate any detached daemon terminal still running inside this scratch pad folder.
        if (Workspace.UsesTerminalDaemon)
        {
            try
            {
                var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
                foreach (var session in sessions.Where(s => s.IsRunning && WorkspacePath.IsSameOrUnder(s.WorkingDirectory, project.RootPath)))
                {
                    await PylonTerminalDaemonClient.KillSessionAsync(session.SessionKey, timeoutMs: 800);
                }
            }
            catch
            {
                // Best-effort cleanup before deleting the folder.
            }
        }

        if (isUnderScratchRoot)
        {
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
                    _dispatcher.Invoke(() => StatusMessage = $"낙서 폴더를 지우지 못했습니다: {ex.Message}");
                    return false;
                }
                catch
                {
                    await Task.Delay(300);
                }
            }
        }

        _workspaceState.DeleteProject(project.Id);
        RefreshAllScratchHarnesses();
        _dispatcher.Invoke(() =>
        {
            Sidebar.RefreshScratchAutomations();
            StatusMessage = $"낙서를 지웠습니다: {project.Name}";
        });
        return true;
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
        RefreshAllScratchHarnesses();
        _dispatcher.Invoke(() => StatusMessage = $"낙서를 지웠습니다: {project.Name}");
    }
}
