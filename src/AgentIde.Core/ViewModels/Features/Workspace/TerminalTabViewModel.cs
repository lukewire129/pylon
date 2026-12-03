using System.Text;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class TerminalTabViewModel : WorkspaceTabViewModel
{
    private static readonly TimeSpan SessionSaveThrottle = TimeSpan.FromSeconds(3);

    private readonly IPowerShellSession _session;
    private readonly IUiDispatcher _dispatcher;
    private readonly IBotSessionStore? _botSessionStore;
    private readonly BotModel? _bot;
    private readonly string? _agentBadgeOverride;
    private readonly bool _persistGlobalSession;
    private readonly TerminalTranscriptBuffer _transcript = new();
    private readonly object _streamSync = new();
    private readonly StringBuilder _pendingBeforeAttach = new();

    private string? _restoredTranscript;
    private DateTimeOffset? _restoredActiveAt;
    private bool _isRendererAttached;
    private DateTimeOffset _lastSavedAt = DateTimeOffset.MinValue;
    private bool _hasUnsavedTranscript;
    private bool _closed;

    public bool IsAgentTerminal => _bot is not null || !string.IsNullOrWhiteSpace(_agentBadgeOverride);
    public string? BotId => _bot?.Id;
    public string? BotName => _bot?.Name;
    public string? BotRole => _bot?.Role;
    public string? AgentBadge => _bot?.AgentBadge ?? _agentBadgeOverride;
    public string? WorktreeId { get; }
    public string? AgentLaunchCommand { get; }
    public string Label { get; }
    public string? LastAgentSessionId { get; private set; }
    public bool ResumeOnReopen { get; private set; }

    [ObservableProperty]
    private string _workingDirectory;

    [ObservableProperty]
    private bool _isSessionRunning;

    [ObservableProperty]
    private string _shellName = "PowerShell";

    public event EventHandler<string>? OutputChunkReceived;
    public event EventHandler<string>? WorkingDirectoryChanged;

    public TerminalTabViewModel(
        string tabKey,
        string title,
        string workingDirectory,
        IPowerShellSessionFactory sessionFactory,
        IUiDispatcher dispatcher,
        IReadOnlyDictionary<string, string> environmentVariables,
        BotModel? bot = null,
        string? label = null,
        IBotSessionStore? botSessionStore = null,
        BotSessionState? restoredSession = null,
        string? worktreeId = null,
        bool persistGlobalSession = true,
        string? overrideLaunchCommand = null,
        string? overrideAgentBadge = null,
        string? initialSessionId = null)
        : base(
            tabKey,
            bot is not null || !string.IsNullOrWhiteSpace(overrideAgentBadge)
                ? WorkspaceTabKind.AgentTerminal
                : WorkspaceTabKind.PowerShellTerminal,
            title,
            bot is not null
                ? $"{bot.Role} · {bot.AgentBadge}"
                : (!string.IsNullOrWhiteSpace(overrideAgentBadge)
                    ? $"{overrideAgentBadge} · {workingDirectory}"
                    : workingDirectory))
    {
        _dispatcher = dispatcher;
        _bot = bot;
        _agentBadgeOverride = string.IsNullOrWhiteSpace(overrideAgentBadge) ? null : overrideAgentBadge.Trim();
        _botSessionStore = botSessionStore;
        _persistGlobalSession = persistGlobalSession;
        _workingDirectory = workingDirectory;
        WorktreeId = string.IsNullOrWhiteSpace(worktreeId) ? null : worktreeId.Trim();
        Label = label ?? title;

        if (!string.IsNullOrWhiteSpace(initialSessionId))
        {
            LastAgentSessionId = initialSessionId.Trim();
            ResumeOnReopen = true;
        }

        if (restoredSession is not null)
        {
            LastAgentSessionId = restoredSession.LastAgentSessionId;
            ResumeOnReopen = restoredSession.ResumeOnReopen;
            _restoredActiveAt = restoredSession.LastActiveAt;
            if (!string.IsNullOrWhiteSpace(restoredSession.LastTranscript))
            {
                _restoredTranscript = TerminalTranscriptBuffer.SanitizeForReplay(restoredSession.LastTranscript);
                _transcript.Seed(_restoredTranscript);
            }
        }

        AgentLaunchCommand = !string.IsNullOrWhiteSpace(overrideLaunchCommand)
            ? overrideLaunchCommand.Trim()
            : (bot is not null
                ? AgentTypeMetadata.GetDefaultLaunchCommand(
                    bot.AgentType,
                    bot.Name,
                    LastAgentSessionId,
                    ResumeOnReopen)
                : null);

        _session = sessionFactory.Create(new PowerShellSessionOptions(
            workingDirectory,
            environmentVariables,
            StartupCommand: AgentLaunchCommand));

        _session.OutputReceived += OnSessionOutput;
        _session.Exited += OnSessionExited;

        StartSession();
    }

    public string AttachRendererAndTakeInitialOutput()
    {
        lock (_streamSync)
        {
            _isRendererAttached = true;

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(_restoredTranscript))
            {
                sb.Append(_restoredTranscript);
                var ts = (_restoredActiveAt ?? DateTimeOffset.Now).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                sb.Append($"\r\n\x1B[90m─── 이전 세션 기록 복원 ({ts}) ───\x1B[0m\r\n");
                _restoredTranscript = null;
            }

            if (_pendingBeforeAttach.Length > 0)
            {
                sb.Append(_pendingBeforeAttach);
                _pendingBeforeAttach.Clear();
            }

            return sb.ToString();
        }
    }

    public void DetachRenderer()
    {
        lock (_streamSync)
        {
            _isRendererAttached = false;
        }
    }

    public Task SendRawInputAsync(string data)
    {
        if (_closed || string.IsNullOrEmpty(data))
        {
            return Task.CompletedTask;
        }

        return _session.SendInputAsync(data);
    }

    public Task SendCommandAsync(string command)
    {
        if (_closed || string.IsNullOrWhiteSpace(command))
        {
            return Task.CompletedTask;
        }

        return _session.SendCommandAsync(command);
    }

    public void ResizeTerminal(int cols, int rows)
    {
        if (_closed)
        {
            return;
        }

        _session.Resize(cols, rows);
    }

    public void UpdateAgentSession(string? sessionId, bool resumeOnReopen = true)
    {
        LastAgentSessionId = sessionId;
        ResumeOnReopen = resumeOnReopen;
        PersistBotSession(force: true);
    }

    public string GetTranscriptSnapshot()
    {
        return _transcript.GetSnapshot();
    }

    public void PersistBotSession(bool force = false)
    {
        if (!_persistGlobalSession || _bot is null || _botSessionStore is null)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (!force && (!_hasUnsavedTranscript || (now - _lastSavedAt) < SessionSaveThrottle))
        {
            return;
        }

        var snapshot = _transcript.GetSnapshot();
        var state = new BotSessionState(
            _bot.Id,
            WorkingDirectory,
            snapshot,
            LastAgentSessionId,
            ResumeOnReopen || !string.IsNullOrWhiteSpace(LastAgentSessionId),
            now);

        try
        {
            _botSessionStore.Save(_bot, state);
            _lastSavedAt = now;
            _hasUnsavedTranscript = false;
        }
        catch
        {
            // Keep terminal responsive even if disk write fails transiently.
        }
    }

    public override void OnClosed()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        PersistBotSession(force: true);

        _session.OutputReceived -= OnSessionOutput;
        _session.Exited -= OnSessionExited;
        _session.Dispose();
    }

    private void StartSession()
    {
        try
        {
            _session.Start();
            IsSessionRunning = _session.IsRunning;
            ShellName = _session.ShellDisplayName;
            PersistBotSession(force: true);
        }
        catch (Exception ex)
        {
            IsSessionRunning = false;
            EmitOutput($"\x1B[31mPowerShell ConPTY 시작 실패: {ex.Message}\x1B[0m\r\n");
        }
    }

    private void OnSessionOutput(object? sender, string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var detectedCwd = _transcript.Append(chunk);
        _hasUnsavedTranscript = true;

        if (!string.IsNullOrWhiteSpace(detectedCwd) &&
            !string.Equals(detectedCwd, WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(detectedCwd))
        {
            _dispatcher.Invoke(() =>
            {
                WorkingDirectory = detectedCwd;
                if (_persistGlobalSession)
                {
                    WorkingDirectoryChanged?.Invoke(this, detectedCwd);
                }
            });
        }

        PersistBotSession(force: false);
        EmitOutput(chunk);
    }

    private void OnSessionExited(object? sender, int exitCode)
    {
        PersistBotSession(force: true);
        _dispatcher.Invoke(() =>
        {
            IsSessionRunning = false;
        });

        EmitOutput($"\r\n\x1B[90m[프로세스 종료: 코드 {exitCode}]\x1B[0m\r\n");
    }

    private void EmitOutput(string chunk)
    {
        bool shouldEmitLive;
        lock (_streamSync)
        {
            shouldEmitLive = _isRendererAttached;
            if (!shouldEmitLive)
            {
                _pendingBeforeAttach.Append(chunk);
                if (_pendingBeforeAttach.Length > TerminalTranscriptBuffer.DefaultMaxChars)
                {
                    _pendingBeforeAttach.Remove(0, _pendingBeforeAttach.Length - TerminalTranscriptBuffer.DefaultMaxChars);
                }
            }
        }

        if (shouldEmitLive)
        {
            OutputChunkReceived?.Invoke(this, chunk);
        }
    }
}
