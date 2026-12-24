using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Terminal;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Core.ViewModels.Shell;

public sealed record DaemonOrphanIdleOption(int? Minutes, string Label)
{
    public override string ToString() => Label;
}

public sealed record TerminalScrollSpeedOption(int Speed, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class MainShellViewModel
{
    private int? _daemonOrphanIdleMinutes;
    private int _terminalScrollSpeed = TerminalWheel.DefaultSpeed;

    public static IReadOnlyList<DaemonOrphanIdleOption> DaemonOrphanIdleOptions { get; } =
    [
        new(null, "사용 안 함 (권장)"),
        new(30, "30분"),
        new(60, "1시간"),
        new(360, "6시간"),
        new(1440, "24시간"),
        new(4320, "72시간")
    ];

    public static IReadOnlyList<TerminalScrollSpeedOption> TerminalScrollSpeedOptions { get; } =
    [
        new(1, "1배 (느림 · 3줄)"),
        new(2, "2배 (보통 · 6줄)"),
        new(3, "3배 (빠름 · 9줄, 기본)"),
        new(4, "4배 (매우 빠름 · 12줄)"),
        new(6, "6배 (초고속 · 18줄)")
    ];

    public int TerminalScrollSpeed => _terminalScrollSpeed;

    public TerminalScrollSpeedOption SelectedTerminalScrollSpeedOption
    {
        get => TerminalScrollSpeedOptions.FirstOrDefault(o => o.Speed == _terminalScrollSpeed)
            ?? TerminalScrollSpeedOptions.First(o => o.Speed == TerminalWheel.DefaultSpeed);
        set
        {
            if (value is null)
            {
                return;
            }

            SetTerminalScrollSpeed(value.Speed);
        }
    }

    public int? DaemonOrphanIdleMinutes => _daemonOrphanIdleMinutes;

    public DaemonOrphanIdleOption SelectedDaemonOrphanIdleOption
    {
        get => DaemonOrphanIdleOptions.FirstOrDefault(o => o.Minutes == _daemonOrphanIdleMinutes)
            ?? DaemonOrphanIdleOptions[0];
        set
        {
            if (value is null)
            {
                return;
            }

            SetDaemonOrphanIdleMinutes(value.Minutes);
        }
    }

    public string DaemonAutoShutdownPolicyText => _daemonOrphanIdleMinutes is > 0
        ? $"자동 종료 정책: 빈 데몬 30초 · 미연결 유휴 세션 {FormatOrphanIdleDuration(_daemonOrphanIdleMinutes.Value)} 뒤 종료"
        : "자동 종료 정책: 빈 데몬만 30초 뒤 종료 (열린 세션은 유지)";

    private void InitDaemonSettings()
    {
        _daemonOrphanIdleMinutes = NormalizeDaemonOrphanIdleMinutes(_workspaceState.InitialUiState?.DaemonOrphanIdleMinutes);
        _terminalScrollSpeed = TerminalWheel.NormalizeSpeed(_workspaceState.InitialUiState?.TerminalScrollSpeed);
        TerminalWheel.SetCurrentSpeed(_terminalScrollSpeed);
    }

    public void SetTerminalScrollSpeed(int speed)
    {
        var normalized = TerminalWheel.NormalizeSpeed(speed);
        if (_terminalScrollSpeed == normalized)
        {
            return;
        }

        _terminalScrollSpeed = normalized;
        TerminalWheel.SetCurrentSpeed(normalized);
        OnPropertyChanged(nameof(TerminalScrollSpeed));
        OnPropertyChanged(nameof(SelectedTerminalScrollSpeedOption));
        PersistAppState(force: true);
    }

    public void SetDaemonOrphanIdleMinutes(int? minutes)
    {
        var normalized = NormalizeDaemonOrphanIdleMinutes(minutes);
        if (_daemonOrphanIdleMinutes == normalized)
        {
            return;
        }

        _daemonOrphanIdleMinutes = normalized;
        OnPropertyChanged(nameof(DaemonOrphanIdleMinutes));
        OnPropertyChanged(nameof(SelectedDaemonOrphanIdleOption));
        OnPropertyChanged(nameof(DaemonAutoShutdownPolicyText));
        PersistAppState(force: true);
    }

    private static int? NormalizeDaemonOrphanIdleMinutes(int? raw) => raw is > 0 ? raw.Value : null;

    private static string FormatOrphanIdleDuration(int minutes)
    {
        if (minutes % 60 == 0)
        {
            return $"{minutes / 60}시간";
        }

        return $"{minutes}분";
    }

    public async Task<IReadOnlyList<DaemonSessionInfo>> GetDetachedDaemonSessionsAsync()
    {
        if (!Workspace.UsesTerminalDaemon)
        {
            return Array.Empty<DaemonSessionInfo>();
        }

        var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600).ConfigureAwait(false);
        if (sessions.Count == 0)
        {
            return Array.Empty<DaemonSessionInfo>();
        }

        HashSet<string> openKeys = new(StringComparer.OrdinalIgnoreCase);
        _dispatcher.Invoke(() =>
        {
            foreach (var tab in Workspace.Tabs.OfType<TerminalTabViewModel>())
            {
                CollectOpenSessionKeys(tab, openKeys);
            }
        });

        return sessions
            .Where(s => s.IsRunning && s.ClientCount == 0 && !openKeys.Contains(s.SessionKey))
            .OrderBy(s => s.CreatedAt)
            .ToList();
    }

    private static void CollectOpenSessionKeys(TerminalTabViewModel tab, HashSet<string> keys)
    {
        if (!keys.Add(tab.TabKey))
        {
            return;
        }

        foreach (var pane in tab.AllPanes)
        {
            keys.Add(pane.TabKey);
        }
    }

    public void AttachDetachedDaemonSession(DaemonSessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var (worktree, project) = AgentRunRules.ResolveTarget(
            null,
            null,
            session.WorkingDirectory,
            _workspaceState.GetAllWorktrees(),
            _workspaceState.GetAllProjects());

        var projectId = worktree?.ProjectId ?? project?.Id;
        var label = worktree?.Name
            ?? project?.Name
            ?? Path.GetFileName(session.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(label))
        {
            label = session.SessionKey;
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            Workspace.SwitchProjectScope(projectId, worktree?.Id);
        }

        Workspace.AttachToDaemonSession(session.SessionKey, session.WorkingDirectory, label, projectId, worktree?.Id);
        StatusMessage = $"세션에 다시 연결했습니다: {label}";
        _ = RefreshDaemonStatusAsync();
    }

    public async Task<bool> KillDetachedDaemonSessionAsync(string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return false;
        }

        var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
        var killed = await PylonTerminalDaemonClient.KillSessionAsync(sessionKey, pipeName: pipeName, timeoutMs: 1000).ConfigureAwait(false);
        await RefreshDaemonStatusAsync().ConfigureAwait(false);
        return killed;
    }

    public async Task<bool> KillDaemonSessionAsync(string sessionKey)
    {
        var killed = await KillDetachedDaemonSessionAsync(sessionKey).ConfigureAwait(false);
        if (killed)
        {
            _dispatcher.Invoke(() => StatusMessage = $"데몬 세션을 종료했습니다: {sessionKey}");
        }

        return killed;
    }

    [RelayCommand]
    public async Task StopDaemonAsync()
    {
        var pipeName = Workspace.TerminalDaemonPipeName ?? PylonTerminalDaemonProtocol.DefaultPipeName;
        var stopped = await PylonTerminalDaemonClient.StopDaemonAsync(pipeName: pipeName, timeoutMs: 1000).ConfigureAwait(false);
        await RefreshDaemonStatusAsync().ConfigureAwait(false);
        _dispatcher.Invoke(() =>
        {
            Sidebar.SyncDaemonAgents(new Dictionary<string, AgentType>());
            StatusMessage = stopped ? "터미널 데몬을 종료했습니다." : "실행 중인 터미널 데몬이 없습니다.";
        });
    }
}
